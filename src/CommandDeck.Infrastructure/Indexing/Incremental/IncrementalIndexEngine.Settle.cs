namespace CommandDeck;

internal sealed partial class IncrementalIndexEngine
{
    // Makes every catalog commit durable before the journal window closes.
    private readonly Func<CancellationToken, ValueTask>? _syncCatalog;
    private long _syncedCheckpointVersion = -1;
    private long _settleRetryAt;

    // The journal window stays open while indexing is busy and settles with a
    // handful of disk flushes once it has been quiet this long. An
    // operating-system crash inside an open window costs one reconcile.
    internal long SettleIdleMilliseconds { get; init; } = 60_000;
    internal long SettleMaximumOpenMilliseconds { get; init; } = 600_000;
    private const long SettleRetryMilliseconds = 5_000;

    // Waits for the next event. While the journal window is open, wakes up
    // to settle it once indexing has been quiet for the settle interval.
    private async ValueTask WaitForWorkAsync( CancellationToken cancellationToken )
    {
        while ( true )
        {
            var due = _journal.MillisecondsUntilSettle( SettleIdleMilliseconds, SettleMaximumOpenMilliseconds );
            if ( due >= 0 )
            {
                due = Math.Max( due, _settleRetryAt - Environment.TickCount64 );
            }

            if ( due < 0 )
            {
                await _signal
                    .WaitAsync( cancellationToken )
                    .ConfigureAwait( false );

                return;
            }

            if ( due > 0 && await _signal
                    .WaitAsync( TimeSpan.FromMilliseconds( due ), cancellationToken )
                    .ConfigureAwait( false ) )
            {
                return;
            }

            await SettleJournalAsync( cancellationToken )
                .ConfigureAwait( false );
        }
    }

    // A handful of disk flushes cover every batch applied in the window.
    // A checkpoint written on another thread after the version is read can
    // cover a catalog commit the sync missed; the journal then refuses to close.
    private async ValueTask SettleJournalAsync( CancellationToken cancellationToken )
    {
        var version = _journal.CheckpointVersion;
        if ( !await TrySyncCatalogAsync( version, cancellationToken ).ConfigureAwait( false ) )
        {
            _settleRetryAt = Environment.TickCount64 + SettleRetryMilliseconds;

            return;
        }

        try
        {
            _journal.Settle( version );
            _settleRetryAt = 0;
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            _settleRetryAt = Environment.TickCount64 + SettleRetryMilliseconds;
            SetError( exception.Message );
        }
    }

    // Every checkpoint is written after the catalog commit it records, so a
    // sync that starts after reading the version covers each checkpoint up to it.
    // The first settle after a start always syncs: the window may cover commits
    // of the process before.
    private async ValueTask<bool> TrySyncCatalogAsync( long version, CancellationToken cancellationToken )
    {
        if ( _syncCatalog is null || version == _syncedCheckpointVersion )
        {
            return true;
        }

        try
        {
            await _syncCatalog( cancellationToken ).ConfigureAwait( false );
            _syncedCheckpointVersion = version;

            return true;
        }
        catch ( Exception exception ) when ( exception is not OperationCanceledException )
        {
            SetError( exception.Message );

            return false;
        }
    }

    private void AdvanceJournal( long sequence ) => _journal.AdvanceCheckpoint( sequence, ContentExtractor.ExtractorVersion );

    // A window closed over catalog commits that never reached the disk would
    // hide them after an operating-system crash; it stays open instead.
    private async ValueTask DisposeJournalAsync( )
    {
        var version = _journal.CheckpointVersion;
        var synced = await TrySyncCatalogAsync( version, CancellationToken.None ).ConfigureAwait( false );

        _journal.Dispose( synced ? version : -1 );
    }
}
