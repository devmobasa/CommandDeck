using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class ClipboardHistoryStore
{
    private const long SecondsPerHour = 3600L;

    // Scheduled pruning rechecks at least this often, bounding lateness after an unpin, a shorter
    // retention setting, a wall-clock change or a suspend.
    private static readonly TimeSpan MaximumPruneInterval = TimeSpan.FromMinutes( 5 );
    private TaskCompletionSource _captureChange = new( TaskCreationOptions.RunContinuationsAsynchronously );

    // Completes at the next write that can change capture currency: consent, pause, migration review or
    // capture epoch (including Clear). Take it before checking currency so a change in between is not missed.
    internal Task NextCaptureChange
    {
        get
        {
            lock ( _gate )
            {
                return _captureChange.Task;
            }
        }
    }

    public ClipboardHistoryPolicy Policy
    {
        get
        {
            lock ( _gate )
            {
                return ReadPolicy( );
            }
        }
    }

    public ClipboardMigrationReview MigrationReview
    {
        get
        {
            lock ( _gate )
            {
                var policy = ReadPolicy( );
                using var command = _connection.CreateCommand( );

                command.CommandText = "SELECT count(*),coalesce(sum(pinned),0),coalesce(sum(pinned=0 AND copied<$cutoff),0) FROM entries";

                command.Parameters.AddWithValue( "$cutoff", _time
                    .GetUtcNow( )
                    .AddHours( -policy.RetentionHours )
                    .ToUnixTimeSeconds( ) );

                using var reader = command.ExecuteReader( );
                _ = reader.Read( );
                var count = reader.GetInt32( 0 );
                var pins = reader.GetInt32( 1 );
                var expired = reader.GetInt32( 2 );
                reader.Close( );

                return new( MigrationRequired( ), Scalar( "SELECT revision FROM clipboard_state" ), count, pins, expired,
                    checked(( int ) Scalar( "SELECT original_capacity FROM clipboard_state" )), policy.MaximumEntries,
                    !_startupClearCompleted && policy.ClearOnStartup );
            }
        }
    }

    public void AcknowledgeMigration( long expectedPolicyRevision, long expectedStoreRevision, bool confirmExpiredDeletion )
    {
        lock ( _gate )
        {
            var acknowledged = false;
            var clearedAtStartup = false;

            Transaction( ( ) =>
            {
                var policy = ReadPolicy( );
                var review = MigrationReview;
                if ( HasMigrationRevisionChanged( policy, expectedPolicyRevision, review, expectedStoreRevision ) )
                {
                    throw new InvalidOperationException( "Clipboard migration review changed; refresh it before confirming." );
                }

                if ( !review.Required )
                {
                    return 0;
                }

                if ( NeedsExpiredDeletionConfirmation( review, confirmExpiredDeletion ) )
                {
                    throw new InvalidOperationException( "Confirm removal of expired clipboard entries before applying retention." );
                }

                Execute( "UPDATE clipboard_state SET migration_review=0,revision=revision+1" );
                acknowledged = true;

                if ( review.PendingStartupClear )
                {
                    Execute( "DELETE FROM entries" );
                    clearedAtStartup = true;
                }
                else
                {
                    PrunePolicy( policy );
                }

                return 0;
            } );

            if ( clearedAtStartup )
            {
                _startupClearCompleted = true;
                AdvanceCaptureEpoch( );
                Interlocked.Increment( ref _clearEpoch );
            }
            else if ( acknowledged )
            {
                // Leaving migration review can make capture current again.
                SignalCaptureChange( );
            }

            CompleteStartupClear( );
            _payloadLedger!.Cleanup( );
        }
    }

    private static bool HasMigrationRevisionChanged( ClipboardHistoryPolicy policy, long expectedPolicyRevision, ClipboardMigrationReview review,
        long expectedStoreRevision )
    {
        return policy.Revision != expectedPolicyRevision || review.StoreRevision != expectedStoreRevision;
    }

    private static bool NeedsExpiredDeletionConfirmation( ClipboardMigrationReview review, bool confirmExpiredDeletion )
    {
        return (review.ExpiredCount > 0 || review is { PendingStartupClear: true, EntryCount: > 0 }) && !confirmExpiredDeletion;
    }

    public ClipboardHistoryPolicy SetCapturePolicy( long expectedRevision, ClipboardConsent consent, bool paused )
    {
        if ( IsInvalidCapturePolicy( consent, paused ) )
        {
            throw new ArgumentException( "Invalid clipboard capture policy." );
        }

        lock ( _gate )
        {
            var updated = Transaction( ( ) =>
            {
                var policy = ReadPolicy( );
                if ( policy.Revision != expectedRevision )
                {
                    throw new InvalidOperationException( "Clipboard settings changed; refresh them before saving." );
                }

                Execute( "UPDATE clipboard_policy SET consent=$consent,paused=$paused,revision=revision+1", ("$consent", ( int ) consent),
                    ("$paused", paused ? 1 : 0) );

                return ReadPolicy( );
            } );

            AdvanceCaptureEpoch( );

            return updated;
        }
    }

    private static bool IsInvalidCapturePolicy( ClipboardConsent consent, bool paused )
    {
        return !Enum.IsDefined( consent ) || consent == ClipboardConsent.None && paused;
    }

    private ClipboardHistoryPolicy ReadPolicy( )
    {
        using var command = _connection.CreateCommand( );

        command.CommandText = "SELECT revision,consent,paused,maximum_entries,retention_hours,quota_mib,clear_on_startup FROM clipboard_policy";

        using var reader = command.ExecuteReader( );

        if ( !reader.Read( ) )
        {
            throw new IOException( "Clipboard policy is missing." );
        }

        if ( HasInvalidPolicyFlags( reader ) )
        {
            throw new IOException( "Clipboard policy contains an invalid Boolean value." );
        }

        ClipboardHistoryPolicy policy = ReadPolicyRow( reader );
        if ( reader.Read( ) || HasInvalidStoredPolicy( policy ) )
        {
            throw new IOException( "Clipboard policy is invalid." );
        }

        return policy;
    }

    private static bool HasInvalidPolicyFlags( SqliteDataReader reader )
    {
        return reader.GetInt64( 2 ) is not (0 or 1) || reader.GetInt64( 6 ) is not (0 or 1);
    }

    private static ClipboardHistoryPolicy ReadPolicyRow( SqliteDataReader reader )
    {
        return new ClipboardHistoryPolicy( reader.GetInt64( 0 ), ( ClipboardConsent ) reader.GetInt32( 1 ), reader.GetBoolean( 2 ), reader.GetInt32( 3 ),
            reader.GetInt32( 4 ), reader.GetInt32( 5 ), reader.GetBoolean( 6 ) );
    }

    private static bool HasInvalidStoredPolicy( ClipboardHistoryPolicy policy )
    {
        return policy.Revision < 1 ||
               !Enum.IsDefined( policy.Consent ) ||
               policy.MaximumEntries is < OptionLimits.ClipboardHistory.MaximumEntries.Minimum or > OptionLimits.ClipboardHistory.MaximumEntries.Maximum ||
               policy.RetentionHours is < OptionLimits.ClipboardHistory.RetentionHours.Minimum or > OptionLimits.ClipboardHistory.RetentionHours.Maximum ||
               policy.QuotaMiB is < OptionLimits.ClipboardHistory.QuotaMiB.Minimum or > OptionLimits.ClipboardHistory.QuotaMiB.Maximum ||
               policy is { Consent: ClipboardConsent.None, Paused: true };
    }

    // Callers hold _gate.
    private void AdvanceCaptureEpoch( )
    {
        Interlocked.Increment( ref _captureEpoch );
        EndSequenceWithoutConsent( );
        SignalCaptureChange( );
    }

    private void SignalCaptureChange( )
    {
        var change = _captureChange;
        _captureChange = new( TaskCreationOptions.RunContinuationsAsynchronously );
        change.SetResult( );
    }

    private bool MigrationRequired( ) => Scalar( "SELECT migration_review FROM clipboard_state" ) != 0;
    private void AdvanceRevision( ) => Execute( "UPDATE clipboard_state SET revision=revision+1" );

    private void PrunePolicy( ClipboardHistoryPolicy policy )
    {
        var changed = Execute( "DELETE FROM entries WHERE pinned=0 AND copied<$cutoff", ("$cutoff", _time
            .GetUtcNow( )
            .AddHours( -policy.RetentionHours )
            .ToUnixTimeSeconds( )) );

        changed += Execute(
            ("DELETE FROM entries WHERE id IN (SELECT id FROM entries WHERE pinned=0 ORDER BY copied DESC,rowid " +
                "DESC LIMIT -1 OFFSET max(0,$maximum-(SELECT count(*) FROM entries WHERE pinned=1)))"),
            ("$maximum", policy.MaximumEntries) );

        if ( changed > 0 )
        {
            AdvanceRevision( );
        }
    }

    // Prunes now, then waits until the oldest unpinned entry can expire. Inserts already enforce the
    // entry bound, so only expiry needs a timer.
    internal async Task PruneThenWaitForExpiryAsync( CancellationToken cancellationToken )
    {
        TimeSpan? delay;
        Task? changeSignal = null;

        lock ( _gate )
        {
            Prune( );
            delay = MigrationRequired( ) ? MaximumPruneInterval : NextExpiryDelay( );
            if ( delay is null )
            {
                changeSignal = _captureChange.Task;
            }
        }

        if ( changeSignal is not null )
        {
            await changeSignal
                .WaitAsync( cancellationToken )
                .ConfigureAwait( false );

            return;
        }

        await Task
            .Delay( delay!.Value, _time, cancellationToken )
            .ConfigureAwait( false );
    }

    private TimeSpan? NextExpiryDelay( )
    {
        using var command = _connection.CreateCommand( );
        command.CommandText = "SELECT min(copied) FROM entries WHERE pinned=0";

        if ( command.ExecuteScalar( ) is not long oldest )
        {
            return null;
        }

        // Pruning deletes an entry once the cutoff has passed its copy second. Offsets from the Unix
        // epoch stay in range for every stored timestamp.
        var expiry = TimeSpan.FromSeconds( oldest +
                                           1 +
                                           ReadPolicy( )
                                               .RetentionHours *
                                           SecondsPerHour );

        var delay = expiry - (_time.GetUtcNow( ) - DateTimeOffset.UnixEpoch);

        return TimeSpan.FromTicks( Math.Clamp( delay.Ticks, TimeSpan.TicksPerSecond, MaximumPruneInterval.Ticks ) );
    }
}
