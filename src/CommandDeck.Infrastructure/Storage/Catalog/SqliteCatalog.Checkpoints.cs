using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    private readonly object _retryLock = new( );
    private CancellationTokenSource? _retryStop;
    private Task? _checkpointRetry;
    private bool _retryRequested;
    private bool _retryStopped;
    private int _publishing;

    private readonly CatalogWriteVfs.Window _writeWindow = new( );
    private const int CheckpointThreshold = 1000;

    // A long reader can release many moves at once. Foreground connections
    // must not inherit that copy. Even a handle opened before the move asks
    // the background worker to check the WAL instead of copying it inline.
    private void ConfigureCheckpointOwner( SqliteConnection connection )
    {
        if ( SQLitePCL.raw.sqlite3_wal_autocheckpoint( connection.Handle, 0 ) != 0 )
        {
            throw new InvalidOperationException( "Could not coordinate SQLite checkpoints." );
        }

        SQLitePCL.raw.sqlite3_commit_hook( connection.Handle, static target =>
        {
            if ( target is WeakReference<SqliteCatalog> weak && weak.TryGetTarget( out var owner ) )
            {
                owner.ScheduleCheckpointRetry( force: false );
            }

            return 0;
        }, new WeakReference<SqliteCatalog>( this ) );
    }

    // With synchronous=NORMAL a WAL commit reaches the disk only at the next
    // checkpoint. One small commit with FULL synchronisation flushes the log,
    // and every earlier commit with it, without copying pages into the database.
    internal async ValueTask SyncAsync( CancellationToken cancellationToken )
    {
        await InitializeAsync( cancellationToken ).ConfigureAwait( false );
        await using var connection = await OpenAsync( cancellationToken ).ConfigureAwait( false );
        await using var command = connection.CreateCommand( );
        command.CommandText = """
                              PRAGMA synchronous = FULL;
                              INSERT INTO catalog_state(key, value) VALUES('durability_barrier', $value)
                              ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                              """;
        command.Parameters.AddWithValue( "$value", Environment.TickCount64.ToString( System.Globalization.CultureInfo.InvariantCulture ) );

        try
        {
            await command.ExecuteNonQueryAsync( cancellationToken ).ConfigureAwait( false );
        }
        finally
        {
            RestoreNormalSynchronous( connection );
        }
    }

    private static void RestoreNormalSynchronous( SqliteConnection connection )
    {
        try
        {
            using var restore = connection.CreateCommand( );
            restore.CommandText = "PRAGMA synchronous = NORMAL;";
            restore.ExecuteNonQuery( );
        }
        catch ( SqliteException )
        {
            SqliteConnection.ClearPool( connection );
        }
    }

    private PublicationCost Checkpoint( SqliteConnection connection, long duration = 0, long pages = 0, long spills = 0 )
    {
        using var limit = _writeWindow.Enter( );
        var result = CheckpointState( connection, copy: true );
        lock ( _metricsLock )
        {
            _publication = _publication with
            {
                CheckpointMilliseconds = _publication.CheckpointMilliseconds + result.CheckpointTime,
                CheckpointFrames = _publication.CheckpointFrames + result.Frames,
                CheckpointedFrames = _publication.CheckpointedFrames + result.Copied
            };
        }

        return result with { Duration = duration, Pages = pages, Spills = spills };
    }

    private PublicationCost CheckpointState( SqliteConnection connection, bool copy = false )
    {
        using var command = connection.CreateCommand( );
        command.CommandText = copy ? "PRAGMA main.wal_checkpoint(PASSIVE);" : "PRAGMA main.wal_checkpoint(NOOP);";
        var started = Environment.TickCount64;
        using var reader = command.ExecuteReader( );
        reader.Read( );

        var result = new PublicationCost( 0, 0, 0, Environment.TickCount64 - started,
            Math.Max( 0, reader.GetInt32( 1 ) ), Math.Max( 0, reader.GetInt32( 2 ) ), reader.GetInt32( 0 ) != 0 );

        if ( !result.Busy )
        {
            lock ( _metricsLock )
            {
                _publication = _publication with { RemainingCheckpointFrames = result.Remaining };
            }
        }

        return result;
    }

    // Never wait on an old snapshot while holding a writer transaction.
    // Backpressure applies to subsequent moves even when the previous event
    // is already acknowledged. Allow a single large publication to progress.
    private async ValueTask AdmitPublicationAsync( SqliteConnection connection, long estimate, long pageSize, CancellationToken token )
    {
        const long maximum = 64_000_000;
        while ( true )
        {
            token.ThrowIfCancellationRequested( );
            var state = CheckpointState( connection );
            if ( !state.Busy && (state.Remaining == 0 || state.Remaining * pageSize + estimate <= maximum) )
            {
                return;
            }

            if ( !state.Busy && Checkpoint( connection ) is { Busy: false, Remaining: 0 } )
            {
                return;
            }

            ScheduleCheckpointRetry( );
            await Task.Delay( 250, token ).ConfigureAwait( false );
        }
    }

    // A long reader or post-commit cancellation can leave work on an otherwise
    // idle catalog. Coalesce retries and back off while the reader stays open.
    private bool _forceRetry;
    private void ScheduleCheckpointRetry( bool force = true )
    {
        lock ( _retryLock )
        {
            if ( _retryStopped )
            {
                return;
            }

            _retryRequested = true;
            _forceRetry |= force;
            _retryStop ??= new CancellationTokenSource( );
            _checkpointRetry ??= RetryCheckpointAsync( _retryStop.Token );
        }
    }

    private async Task RetryCheckpointAsync( CancellationToken token )
    {
        try
        {
            var delay = 1000;
            while ( true )
            {
                await Task.Delay( delay, token ).ConfigureAwait( false );
                delay = Math.Min( 4000, delay * 2 );
                // The publisher owns the copy until its reservation expires.
                // Repeated PASSIVE calls while its fence is active would
                // count the same pinned frames and race the final checkpoint.
                if ( Volatile.Read( ref _publishing ) != 0 )
                {
                    delay = 1000;
                    continue;
                }

                bool force;
                lock ( _retryLock )
                {
                    force = _forceRetry;
                    _retryRequested = false;
                }

                try
                {
                    await using var connection = await OpenAsync( token ).ConfigureAwait( false );
                    var result = CheckpointState( connection );
                    if ( !result.Busy && (force || result.Remaining >= CheckpointThreshold) )
                    {
                        result = Checkpoint( connection );
                    }

                    lock ( _retryLock )
                    {
                        if ( !result.Busy && (result.Remaining == 0 || (!force && result.Remaining < CheckpointThreshold)) && !_retryRequested )
                        {
                            _forceRetry = false;
                            _checkpointRetry = null;
                            return;
                        }
                    }
                }
                catch ( SqliteException )
                {
                    // A concurrent checkpoint or writer may still be busy.
                }
            }
        }
        catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
        {
        }
    }

    private async ValueTask StopCheckpointRetryAsync( )
    {
        Task? pending;
        lock ( _retryLock )
        {
            if ( _retryStopped )
            {
                return;
            }

            _retryStopped = true;
            pending = _checkpointRetry;
        }

        if ( _retryStop is not null )
        {
            await _retryStop.CancelAsync( ).ConfigureAwait( false );
            if ( pending is not null )
            {
                await pending.ConfigureAwait( false );
            }

            _retryStop.Dispose( );
        }
    }
}
