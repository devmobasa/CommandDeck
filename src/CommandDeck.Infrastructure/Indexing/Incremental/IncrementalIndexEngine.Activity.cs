namespace CommandDeck;

internal sealed partial class IncrementalIndexEngine
{
    private long _received;
    private long _lost;
    private long _kernelOverflows;
    private long _handlerFailures;
    private long _watcherRestarts;
    private long _policyChanges;
    private long _journalFailures;
    private long _readerMilliseconds;
    private long _coalesced;
    private long _applied;
    private long _retries;
    private int _consecutiveFailures;
    private long _retryAfter;
    private long _cancellations;
    private long _recoveryVersion;
    private string? _lastRecoveryReason;
    private string[] _lastRecoveryIds = [];

    private IndexActivity SnapshotActivity( ) => new( )
    {
        Received = Interlocked.Read( ref _received ),
        Coalesced = _coalesced,
        Applied = _applied,
        LostSignals = Interlocked.Read( ref _lost ),
        KernelOverflows = Interlocked.Read( ref _kernelOverflows ),
        HandlerFailures = Interlocked.Read( ref _handlerFailures ),
        WatcherRestarts = Interlocked.Read( ref _watcherRestarts ),
        PolicyChanges = Interlocked.Read( ref _policyChanges ),
        JournalFailures = Interlocked.Read( ref _journalFailures ),
        PolicyBytes = _policyState.BytesWritten,
        PolicyInputs = _exclusions.InputCount,
        OldestPendingMilliseconds = _journal.OldestPendingMilliseconds,
        MaximumReaderMilliseconds = Interlocked.Read( ref _readerMilliseconds ),
        Retries = _retries,
        Cancellations = _cancellations,
        LastRecoveryReason = _lastRecoveryReason,
        LastRecoveryRootIds = [.. _lastRecoveryIds]
    };

    private void RecordApplied( int events, int requests )
    {
        _consecutiveFailures = 0;
        _applied += events;
        _coalesced += Math.Max( 0, events - requests );
    }

    void IDirectoryWatchSink.OnHandlerFailure( string rootPath )
    {
        Interlocked.Increment( ref _handlerFailures );
        RecordOverflow( rootPath );
    }

    void IDirectoryWatchSink.OnReaderElapsed( long elapsed )
    {
        // Only one reader runs at a time.
        if ( elapsed > _readerMilliseconds )
        {
            Interlocked.Exchange( ref _readerMilliseconds, elapsed );
        }
    }
}
