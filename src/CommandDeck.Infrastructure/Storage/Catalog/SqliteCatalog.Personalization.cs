using System.Collections.Concurrent;
using System.Data;
using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // One publisher per catalog. Serialize the handoff with foreground writers,
    // never with the slow index transaction. Reads only take the gate to open
    // their snapshot. Separate SqliteCatalog handles share the same route.
    private static readonly SemaphoreSlim[] PersonalizationGates = Enumerable.Range( 0, 64 ).Select( static _ => new SemaphoreSlim( 1, 1 ) ).ToArray( );
    private sealed class PublicationRoute( string path )
    {
        internal string Path { get; } = path;
        internal bool RetryMerge { get; set; }
        internal FileStream? Lease { get; set; }
        internal TaskCompletionSource Finished { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );
    }

    private static readonly ConcurrentDictionary<string, PublicationRoute> Publishing = new( StringComparer.Ordinal );
    private SemaphoreSlim PersonalizationGate =>
        PersonalizationGates[( uint ) _databasePath.GetHashCode( StringComparison.Ordinal ) % PersonalizationGates.Length];

    private const string ReadToken = "SELECT value FROM catalog_state WHERE key='personalization_token';";
    private const string RotateToken = """
        INSERT OR REPLACE INTO catalog_state(key,value) VALUES('personalization_token',hex(randomblob(16)));
        """;
    private static readonly (string Name, string Key)[] PersonalTables =
    [
        ("favorites", "stable_id"), ("aliases", "alias"), ("hidden_items", "stable_id"),
        ("usage", "stable_id"), ("invocation_events", "id"), ("query_history", "id")
    ];

    private string PendingPath( string id ) => Guid.TryParseExact( id, "N", out _ )
        ? _databasePath + ".index-personalization-" + id
        : throw new InvalidDataException( "Invalid personalization snapshot identity." );

    private static string ReadOnlyUri( string path ) => new Uri( Path.GetFullPath( path ) ).AbsoluteUri + "?mode=ro";

    private async ValueTask BeginPublicationAsync( SqliteConnection connection, CancellationToken token )
    {
        await PersonalizationGate.WaitAsync( token ).ConfigureAwait( false );
        try
        {
            if ( Publishing.TryGetValue( _databasePath, out var previous ) && previous.RetryMerge )
            {
                MergePending( recover: false );
                RetirePublication( );
            }

            using var command = connection.CreateCommand( );
            command.CommandText = ReadToken;
            if ( command.ExecuteScalar( ) is not string id )
            {
                // Persist the recovery identity before any edit can be acknowledged.
                command.CommandText = "PRAGMA synchronous=FULL;" + RotateToken + ReadToken;
                try
                {
                    id = ( string ) command.ExecuteScalar( )!;
                }
                finally
                {
                    try
                    {
                        command.CommandText = "PRAGMA synchronous=NORMAL;";
                        command.ExecuteNonQuery( );
                    }
                    catch ( SqliteException )
                    {
                        SqliteConnection.ClearPool( connection );
                    }
                }
            }

            if ( !Publishing.TryAdd( _databasePath, new PublicationRoute( PendingPath( id ) ) ) )
            {
                throw new InvalidOperationException( "A catalog publication is already running." );
            }
        }
        finally
        {
            PersonalizationGate.Release( );
        }
    }

    private ValueTask<SqliteConnection> OpenPersonalWriteAsync( CancellationToken token ) => OpenCoordinatedAsync( write: true, settings: false, token );
    private ValueTask<SqliteConnection> OpenPersonalReadAsync( CancellationToken token ) =>
        Publishing.ContainsKey( _databasePath ) ? OpenCoordinatedAsync( write: false, settings: false, token ) : OpenAsync( token );
    private ValueTask<SqliteConnection> OpenSettingsWriteAsync( CancellationToken token ) => OpenCoordinatedAsync( write: true, settings: true, token );

    private async ValueTask<SqliteConnection> OpenCoordinatedAsync( bool write, bool settings, CancellationToken token )
    {
        var gate = PersonalizationGate;
        await gate.WaitAsync( token ).ConfigureAwait( false );
        // Settings change the main catalog and can depend on pending aliases.
        // Wait outside the gate until the writer and its merge have finished.
        // Keep the gate until close so another publication cannot overtake us.
        while ( settings && Publishing.TryGetValue( _databasePath, out var ongoing ) )
        {
            if ( ongoing.RetryMerge )
            {
                if ( TryCompletePendingMerge( ) )
                {
                    continue;
                }

                gate.Release( );
                throw new IOException( "A pending personalization update must finish before changing settings." );
            }

            gate.Release( );
            await ongoing.Finished.Task.WaitAsync( token ).ConfigureAwait( false );
            await gate.WaitAsync( token ).ConfigureAwait( false );
        }

        try
        {
            var connection = Publishing.TryGetValue( _databasePath, out var route ) && (write || route.Lease is not null)
                ? OpenPending( route, token )
                : await OpenAsync( token ).ConfigureAwait( false );
            if ( write )
            {
                connection.StateChange += ( _, args ) =>
                {
                    if ( args.CurrentState == ConnectionState.Closed )
                    {
                        gate.Release( );
                    }
                };
            }
            else
            {
                gate.Release( );
            }

            return connection;
        }
        catch
        {
            gate.Release( );
            throw;
        }
    }

    // Only a concurrent mutation creates a file. Personal tables resolve in
    // main, catalog and FTS tables in the read-only attachment. Even BEGIN
    // IMMEDIATE on this handle cannot contend for the index writer.
    private FileStream OpenHandoffLease( ) =>
        new( _databasePath + ".index-handoff", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None );

    private bool TryCompletePendingMerge( )
    {
        try
        {
            MergePending( recover: false );
            RetirePublication( );

            return true;
        }
        catch ( Exception error ) when ( error is SqliteException or IOException or UnauthorizedAccessException )
        {
            return false;
        }
    }

    private SqliteConnection OpenPending( PublicationRoute route, CancellationToken token )
    {
        token.ThrowIfCancellationRequested( );
        FileStream? ownedLease = route.Lease is null ? OpenHandoffLease( ) : null;
        var path = route.Path;
        if ( !File.Exists( path ) )
        {
            FileStreamOptions options = new( ) { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if ( !OperatingSystem.IsWindows( ) )
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var file = new FileStream( path, options );
        }

        SqliteConnection connection = new( new SqliteConnectionStringBuilder( _connectionString )
        {
            DataSource = new Uri( Path.GetFullPath( path ) ).AbsoluteUri,
            Pooling = false
        }.ToString( ) );
        try
        {
            connection.Open( );
            using var command = connection.CreateCommand( );
            command.CommandText = $"PRAGMA busy_timeout={_busyTimeoutMilliseconds}; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; " +
                                  "ATTACH DATABASE $catalog AS published;";
            command.Parameters.AddWithValue( "$catalog", ReadOnlyUri( _databasePath ) );
            command.ExecuteNonQuery( );
            command.CommandText = "SELECT count(*) FROM main.sqlite_schema WHERE name='favorites';";
            if ( ( long ) command.ExecuteScalar( )! == 0 )
            {
                CreatePersonalSnapshot( connection, token );
            }

            if ( ownedLease is not null )
            {
                route.Lease = ownedLease;
                ownedLease = null;
            }

            return ConfigureRanking( connection );
        }
        catch
        {
            ownedLease?.Dispose( );
            connection.Dispose( );
            throw;
        }
    }

    private static void CreatePersonalSnapshot( SqliteConnection connection, CancellationToken token )
    {
        using var transaction = connection.BeginTransaction( deferred: true );
        using var command = connection.CreateCommand( );
        command.Transaction = transaction;
        // Use the same definitions as migration, including collations and
        // uniqueness constraints. A rolled-back copy has no committed tables.
        command.CommandText = HistorySchema + FavoriteSchema + QuerySchema + HiddenSchema +
            "CREATE INDEX ix_usage_last_used ON usage(last_used_unix_ms DESC);";
        command.ExecuteNonQuery( );
        foreach ( var (name, key) in PersonalTables )
        {
            token.ThrowIfCancellationRequested( );
            // Track exactly the keys touched by committed foreground edits.
            // Replaying the final row once also handles reorders and toggles.
            command.CommandText = $"""
                INSERT INTO main.{name} SELECT * FROM published.{name};
                CREATE TABLE changed_{name}(id PRIMARY KEY) WITHOUT ROWID;
                CREATE TRIGGER add_{name} AFTER INSERT ON {name} BEGIN
                    INSERT INTO changed_{name} VALUES(new.{key}) ON CONFLICT DO NOTHING;
                END;
                CREATE TRIGGER remove_{name} AFTER DELETE ON {name} BEGIN
                    INSERT INTO changed_{name} VALUES(old.{key}) ON CONFLICT DO NOTHING;
                END;
                CREATE TRIGGER update_{name} AFTER UPDATE ON {name} BEGIN
                    INSERT INTO changed_{name} VALUES(old.{key}), (new.{key}) ON CONFLICT DO NOTHING;
                END;
                """;
            command.ExecuteNonQuery( );
        }

        command.CommandText = CopySequences( "published" );
        command.ExecuteNonQuery( );
        transaction.Commit( );
    }

    private static string CopySequences( string source ) => $"""
        DELETE FROM main.sqlite_sequence WHERE name IN ('invocation_events','query_history');
        INSERT INTO main.sqlite_sequence SELECT * FROM {source}.sqlite_sequence WHERE name IN ('invocation_events','query_history');
        """;

    private async ValueTask FinishPublicationAsync( bool recover = false )
    {
        await PersonalizationGate.WaitAsync( ).ConfigureAwait( false );
        try
        {
            Publishing.TryGetValue( _databasePath, out var route );
            if ( recover && route is not null )
            {
                return;
            }

            if ( recover )
            {
                MergePending( recover: true );
                return;
            }

            if ( route?.Lease is not null )
            {
                // On an I/O failure keep routing edits to their durable file.
                // The next publication or restart retries the handoff.
                try
                {
                    MergePending( recover: false );
                }
                catch
                {
                    route.RetryMerge = true;
                    // Wake queued settings writers so they can observe the failure.
                    route.Finished.TrySetResult( );
                    throw;
                }
            }

            RetirePublication( );
        }
        finally
        {
            PersonalizationGate.Release( );
        }
    }

    private void RetirePublication( )
    {
        if ( Publishing.TryRemove( _databasePath, out var finished ) )
        {
            finished.Lease?.Dispose( );
            finished.Finished.TrySetResult( );
        }
    }

    private void MergePending( bool recover )
    {
        using SqliteConnection connection = new( new SqliteConnectionStringBuilder( _connectionString ) { Pooling = false }.ToString( ) );
        connection.Open( );
        using var command = connection.CreateCommand( );
        command.CommandText = $"PRAGMA busy_timeout={_busyTimeoutMilliseconds}; PRAGMA wal_autocheckpoint=0; PRAGMA synchronous=FULL;";
        command.ExecuteNonQuery( );
        command.CommandText = ReadToken;
        if ( command.ExecuteScalar( ) is not string id || !File.Exists( PendingPath( id ) ) )
        {
            return;
        }

        var path = PendingPath( id );
        // A second process inspecting a live daemon must never recover
        // the daemon's still-active foreground file.
        using var lease = recover ? TryRecoverLease( ) : null;
        if ( recover && (lease is null || !File.Exists( path ) || !id.Equals( command.ExecuteScalar( ) )) )
        {
            return;
        }

        command.CommandText = "ATTACH DATABASE $pending AS pending;";
        command.Parameters.AddWithValue( "$pending", path );
        command.ExecuteNonQuery( );
        command.CommandText = "SELECT count(*) FROM pending.sqlite_schema WHERE name='favorites';";
        if ( ( long ) command.ExecuteScalar( )! != 0 )
        {
            using var transaction = connection.BeginTransaction( );
            command.Transaction = transaction;
            foreach ( var (name, key) in PersonalTables )
            {
                command.CommandText = $"""
                    DELETE FROM main.{name} WHERE {key} IN (SELECT id FROM pending.changed_{name});
                    INSERT INTO main.{name} SELECT * FROM pending.{name} WHERE {key} IN (SELECT id FROM pending.changed_{name});
                    """;
                command.ExecuteNonQuery( );
            }

            // Retire the recovery identity atomically with the edits. A
            // crash before unlink cannot replay them over a later change.
            command.CommandText = CopySequences( "pending" ) + RotateToken;
            command.ExecuteNonQuery( );
            transaction.Commit( );
        }

        connection.Close( );
        // The token already rotated. A cleanup error must not send later
        // writes to the retired file or replay an acknowledged edit.
        try
        {
            File.Delete( path );
        }
        catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
        {
            // The orphan is private, excluded from indexing and never reused.
        }
    }

    private FileStream? TryRecoverLease( )
    {
        try
        {
            return OpenHandoffLease( );
        }
        catch ( IOException error ) when ( OperatingSystem.IsLinux( ) && error.HResult == 11 )
        {
            return null;
        }
    }
}
