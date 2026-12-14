namespace CommandDeck;

internal sealed partial class IncrementalIndexEngine : IAsyncDisposable
{
    private const int MaximumWorkItems = 256;

    private const string JournalCorruptReason = "event-journal-corrupt";
    private const string JournalUnsyncedReason = "event-journal-unsynced";
    private const string PolicyChangedReason = "index-policy-changed";
    private const string ReconciliationRequiredReason = "reconciliation-required";

    private const string ApplyFailedReason = "incremental-apply-failed";
    private const string PendingEventReason = "filesystem-event-pending";
    private const string MissingRootError = "Folder does not exist.";
    private const string MissingRootGuidance = "Stop indexing this folder, or create it.";

    private readonly IndexingOptions _options;
    private readonly IncrementalEventJournal _journal;
    private readonly IndexRootStateStore _rootStateStore;
    private IndexExclusionPolicy _exclusions;
    private readonly IndexPolicyStateStore _policyState;
    private long _ignoredEventCount;
    internal IndexExclusionPolicy Exclusions => _exclusions;

    public bool PolicyReconciliationRequired { get; private set; }

    public string? PolicyRestoreFailure => _policyState.RestoreFailure;
    private readonly Func<IReadOnlyList<IncrementalPathRequest>, CancellationToken, ValueTask<bool>> _applyPaths;
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<IncrementalPathRequest>, CancellationToken, ValueTask<bool>> _reconcile;
    private readonly List<string> _unwatchedRoots = [];
    private readonly SemaphoreSlim _signal = new( 0, 1 );
    private readonly CancellationTokenSource _lifetime = new( );
    private readonly object _statusLock = new( );
    private readonly Dictionary<string, RootRuntimeState> _roots = new( StringComparer.Ordinal );
    private Task? _worker;
    private bool _started;
    private bool _watchersDisposed;
    private readonly object _watcherLock = new( );
    private bool _reconciling;
    private bool _reconciliationRequired;
    private bool _pausedUntilFullScan;
    private string? _reconciliationReason;
    private DateTimeOffset? _lastEventAt;
    private DateTimeOffset? _lastSuccessAt;
    private string? _lastError;
    private long _eventVersion;
    private int _maximumObservedBatchCount;
    private int _lastReconciledRootCount;

    public IncrementalIndexEngine( CommandDeckOptions options, IndexExclusionPolicy exclusions,
        Func<IReadOnlyList<IncrementalPathRequest>, CancellationToken, ValueTask<bool>> applyPaths,
        Func<IReadOnlyList<string>, IReadOnlyList<IncrementalPathRequest>, CancellationToken, ValueTask<bool>> reconcile,
        IncrementalEventJournal? journal = null, IInotifySystem? inotify = null, IndexWriteBudget? budget = null,
        Func<CancellationToken, ValueTask>? syncCatalog = null )
    {
        _syncCatalog = syncCatalog;
        _options = options.Indexing;
        _journal = journal ?? new IncrementalEventJournal( options.Storage.DatabasePath );
        _inotify = inotify ?? LinuxInotifySystem.Instance;
        _rootStateStore = new IndexRootStateStore( options.Storage.DatabasePath );
        _exclusions = exclusions;
        _policyState = new IndexPolicyStateStore( options.Storage.DatabasePath );
        _budget = budget;
        _applyPaths = applyPaths;
        _reconcile = reconcile;
        InitializeRootStates( );
    }

    public ValueTask StartAsync( CancellationToken cancellationToken )
    {
        cancellationToken.ThrowIfCancellationRequested( );

        if ( _started )
        {
            return ValueTask.CompletedTask;
        }

        if ( !_journal.Initialize( ) )
        {
            _started = true;
            SetError( "Incremental indexing is owned by another CommandDeck runtime." );

            return ValueTask.CompletedTask;
        }

        // Without the watcher nothing would rescan the folders of a partial restore.
        PolicyReconciliationRequired = !_policyState.TryRestoreCurrent( _exclusions, allowRescans: _options.EnableIncrementalIndexing );
        if ( !PolicyReconciliationRequired )
        {
            JournalOfflinePolicyChanges( );
        }

        if ( !_options.EnableIncrementalIndexing )
        {
            _started = true;
            PersistRootStates( );

            return ValueTask.CompletedTask;
        }

        StartRootWatchers( );
        _started = true;
        _worker = Task.Run( ( ) => RunAsync( _lifetime.Token ), CancellationToken.None );

        if ( _journal.IsCorrupted )
        {
            RequireReconciliation( JournalCorruptReason );
        }
        else if ( _journal.UnsyncedWindowLost )
        {
            RequireReconciliation( JournalUnsyncedReason );
        }
        else if ( PolicyReconciliationRequired )
        {
            RequireReconciliation( PolicyChangedReason );
        }
        else if ( !string.Equals( _journal.ExtractorVersion, ContentExtractor.ExtractorVersion, StringComparison.Ordinal ) )
        {
            RequireReconciliation( IndexingConstants.ExtractorChangedReason );
        }
        else if ( _journal.PendingCount > 0 )
        {
            Signal( );
        }

        RefreshPolicyWatchers( token: cancellationToken );
        PersistRootStates( );

        return ValueTask.CompletedTask;
    }

    private void StartRootWatchers( )
    {
        List<(string Path, IndexRootOptions Options)> roots = [];

        foreach ( var rootOptions in _options.Roots )
        {
            string root;

            try
            {
                root = IndexRootPaths.Normalize( rootOptions.Path );
            }
            catch ( ArgumentException )
            {
                _unwatchedRoots.Add( rootOptions.Path );
                MarkUnwatched( rootOptions.Path, "Configured root path is invalid." );

                continue;
            }

            if ( !Directory.Exists( root ) )
            {
                _unwatchedRoots.Add( root );
                MarkUnwatched( root, MissingRootError );

                continue;
            }

            roots.Add( (root, rootOptions) );
        }

        if ( OperatingSystem.IsLinux( ) )
        {
            StartTreeWatchers( roots );
        }
        else
        {
            StartPortableWatchers( roots );
        }
    }

    // Called under the coordinator's catalog gate. Old queued events are checked
    // against the new file policy before they can publish any rows.
    public void ReplaceRoots( IndexExclusionPolicy exclusions )
    {
        PolicyReconciliationRequired = true;

        lock ( _watcherLock )
        {
            DisposeWatchers( );
            _exclusions = exclusions;

            lock ( _statusLock )
            {
                _roots.Clear( );
                _unwatchedRoots.Clear( );
                InitializeRootStates( );
            }
        }

        if ( _started && CanMutateCatalog )
        {
            PersistRootStates( );
        }
    }

    public long CaptureCheckpoint( ) => _journal.LastSequence;

    internal void ReportWatcherOverflow( string rootPath ) => RecordOverflow( rootPath );

    public bool CanMutateCatalog =>
        _journal.IsOwner;

    public bool IsPausedUntilFullScan
    {
        get
        {
            lock ( _statusLock )
            {
                return _pausedUntilFullScan;
            }
        }
    }

    public void CompleteFullScan( long checkpoint ) => CompleteScan( checkpoint );

    private void CompleteScan( long? checkpoint )
    {
        _policyState.Write( _exclusions, force: true );
        PolicyReconciliationRequired = false;
        RefreshPolicyWatchers( );

        if ( checkpoint is { } sequence )
        {
            if ( CanAdvanceCheckpoint( ) )
            {
                AdvanceJournal( sequence );
            }
        }

        lock ( _statusLock )
        {
            _reconciling = false;
            _reconciliationRequired = false;
            _pausedUntilFullScan = false;
            _reconciliationReason = null;
            _lastSuccessAt = DateTimeOffset.UtcNow;
            _lastError = null;
        }

        // A checkpoint opens the window; wake a worker waiting with no settle deadline.
        if ( _journal.PendingCount > 0 || _journal.MillisecondsUntilSettle( SettleIdleMilliseconds, SettleMaximumOpenMilliseconds ) >= 0 )
        {
            Signal( );
        }
    }

    public void PauseUntilFullScan( string reason )
    {
        lock ( _statusLock )
        {
            _pausedUntilFullScan = true;
            _reconciling = false;
            _reconciliationRequired = true;
            _reconciliationReason = reason;
        }
    }

    public IncrementalIndexStatus GetStatus( )
    {
        var coverage = SnapshotWatchCoverage( );

        lock ( _statusLock )
        {
            foreach ( var root in _roots.Values )
            {
                coverage.TryGetValue( root.Path, out var rootCoverage );
                root.WatchedDirectoryCount = rootCoverage.Watched;
                root.UnwatchedDirectoryCount = rootCoverage.Unwatched;
            }

            var watchLimitReached = coverage.Values.Any( static value => value.Unwatched > 0 );

            return CreateIncrementalStatus( watchLimitReached );
        }
    }

    public void Pause( string? rootId )
    {
        lock ( _statusLock )
        {
            foreach ( var root in SelectRoots( rootId ) )
            {
                root.Paused = true;
                root.Resuming = false;
            }

            PersistRootStatesUnderLock( );
        }
    }

    // Keep the durable pause in place until the scan commits. From this
    // boundary the reader journals changes behind the coordinator's gate.
    internal string[] BeginResume( string? rootId )
    {
        lock ( _statusLock )
        {
            var selected = SelectRoots( rootId ).ToArray( );
            foreach ( var root in selected )
            {
                root.Resuming = root.Paused;
            }

            return selected.Select( static root => root.Path ).ToArray( );
        }
    }

    internal void RefreshResumeCoverage( string path, CancellationToken token )
    {
        bool resuming;
        lock ( _statusLock )
        {
            resuming = FindRoot( path )?.Resuming == true;
        }

        // Reuse live descriptors. AddTree releases its gate between directories.
        foreach ( var watcher in _treeWatchers.Where( watcher => watcher.RootPath == path ) )
        {
            if ( watcher.UnwatchedDirectoryCount > 0 )
            {
                watcher.RetryUnwatched( token );
            }
            else if ( resuming )
            {
                watcher.Refresh( path, token );
            }
        }

        token.ThrowIfCancellationRequested( );
    }

    internal void FinishResume( string? rootId, HashSet<string> published )
    {
        var coverage = SnapshotWatchCoverage( );
        lock ( _statusLock )
        {
            var selected = SelectRoots( rootId ).Where( static root => root.Resuming ).ToArray( );
            foreach ( var root in selected )
            {
                root.Resuming = false;
                var scanned = published.Contains( root.Path );
                var covered = root.Watched && coverage.GetValueOrDefault( root.Path ).Unwatched == 0;
                if ( scanned && (!_options.EnableIncrementalIndexing || covered) )
                {
                    root.Paused = false;
                    root.PendingEventCount = 0;
                    root.DirtyPersisted = false;
                }
                else
                {
                    root.PendingEventCount = Math.Max( 1, root.PendingEventCount );
                }
            }

            try
            {
                PersistRootStatesUnderLock( );
            }
            catch
            {
                foreach ( var root in selected )
                {
                    root.Paused = true;
                    root.PendingEventCount = Math.Max( 1, root.PendingEventCount );
                    root.DirtyPersisted = false;
                }

                throw;
            }
        }
    }

    internal IndexRootStateStore RootStateStore => _rootStateStore;

    public void RecordRootScan( string path, long indexedItemCount )
    {
        lock ( _statusLock )
        {
            var root = FindRoot( path );
            if ( root is not null )
            {
                root.IndexedItemCount = Math.Max( 0, indexedItemCount );
                if ( !root.Paused )
                {
                    root.PendingEventCount = 0;
                }

                root.LastSuccessAt = DateTimeOffset.UtcNow;
                root.LastError = null;
                if ( !root.Resuming )
                {
                    PersistRootStatesUnderLock( );
                }
            }
        }
    }

    internal (IReadOnlyList<IncrementalWorkItem> Items, bool Complete) GetWorkItemsSnapshot( )
    {
        bool reconciliationRequired;
        string? reconciliationReason;
        string? lastError;

        lock ( _statusLock )
        {
            reconciliationRequired = _reconciliationRequired;
            reconciliationReason = _reconciliationReason;
            lastError = _lastError;
        }

        var pending = _journal.ReadPending( MaximumWorkItems + 1 );
        var state = GetWorkState( reconciliationRequired, lastError );
        var reason = GetWorkReason( reconciliationReason, lastError );
        List<IncrementalWorkItem> items = [];

        foreach ( var entry in pending )
        {
            items.Add( new IncrementalWorkItem( entry.Path, state, reason ) );

            if ( entry.OldPath is not null )
            {
                items.Add( new IncrementalWorkItem( entry.OldPath, state, reason ) );
            }
        }

        if ( NeedsReconciliationWorkItem( reconciliationRequired, items ) )
        {
            foreach ( var root in _options.Roots )
            {
                items.Add( new IncrementalWorkItem( PathExpansion.Expand( root.Path ), IndexWorkStates.Stale,
                    reconciliationReason ?? ReconciliationRequiredReason ) );
            }
        }

        var distinct = GetDistinctWorkItems( items );

        return (distinct
            .Take( MaximumWorkItems )
            .ToArray( ), pending.Count <= MaximumWorkItems && distinct.Length <= MaximumWorkItems);
    }

    // Shutdown cancels a running batch or reconciliation first, so the
    // coordinator's other waits do not sit behind the catalog writer it holds.
    public void CancelWork( ) => _lifetime.Cancel( );

    public async ValueTask DisposeAsync( )
    {
        lock ( _watcherLock )
        {
            _watchersDisposed = true;
            DisposeWatchers( );
        }

        DisposePolicyWatchers( );

        await _lifetime
            .CancelAsync( )
            .ConfigureAwait( false );

        Signal( );

        if ( _worker is not null )
        {
            try
            {
                await _worker.ConfigureAwait( false );
            }
            catch ( OperationCanceledException )
            {
                // Normal shutdown.
            }
        }

        // The worker has stopped; write what a throttled save left behind, so a
        // clean stop does not cost a reconcile at the next start.
        if ( CanMutateCatalog && !PolicyReconciliationRequired )
        {
            try
            {
                _policyState.Flush( _exclusions );
            }
            catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
            {
                // The stale marker stays, and the next start reconciles.
            }
        }

        _signal.Dispose( );

        await DisposeJournalAsync( ).ConfigureAwait( false );
        _lifetime.Dispose( );
    }

    private void RequireReconciliation( string reason )
    {
        lock ( _statusLock )
        {
            _reconciliationRequired = true;

            _recoveryVersion++;
            if ( reason == JournalWriteFailedReason )
            {
                Interlocked.Increment( ref _journalFailures );
            }

            if ( !_pausedUntilFullScan )
            {
                _reconciliationReason = reason;
            }
        }

        Signal( );
    }

    private void SetError( string message )
    {
        lock ( _statusLock )
        {
            _lastError = message;

            foreach ( var root in _roots.Values.Where( static root => !root.Watched ) )
            {
                root.LastError ??= message;
            }

            PersistRootStatesUnderLock( );
        }
    }

    private static bool NeedsReconciliationWorkItem( bool reconciliationRequired, List<IncrementalWorkItem> items )
    {
        return items.Count == 0 && reconciliationRequired;
    }

    private static string GetWorkState( bool reconciliationRequired, string? lastError )
    {
        if ( lastError is not null )
        {
            return IndexWorkStates.Failed;
        }

        if ( reconciliationRequired )
        {
            return IndexWorkStates.Stale;
        }

        return IndexWorkStates.Pending;
    }

    private static string GetWorkReason( string? reconciliationReason, string? lastError )
    {
        if ( lastError is not null )
        {
            return ApplyFailedReason;
        }

        return reconciliationReason ?? PendingEventReason;
    }

    private static IncrementalWorkItem[] GetDistinctWorkItems( List<IncrementalWorkItem> items )
    {
        return items
            .DistinctBy( static value => (value.Path, value.State) )
            .ToArray( );
    }

    private IncrementalIndexStatus CreateIncrementalStatus( bool watchLimitReached )
    {
        return new IncrementalIndexStatus
        {
            Activity = SnapshotActivity( ),
            Started = _started,
            Reconciling = _reconciling,
            ReconciliationRequired = _reconciliationRequired,
            ReconciliationReason = _reconciliationReason,
            WatchedRootCount = WatchingRootCount( ),
            UnwatchedRoots = [.. _unwatchedRoots],
            PendingEventCount = _journal.PendingCount,
            LastEventAt = _lastEventAt,
            LastSuccessAt = _lastSuccessAt,
            LastError = _lastError ?? (watchLimitReached ? WatchLimitMessage : null),
            ExtractorVersion = ContentExtractor.ExtractorVersion,
            MaximumObservedBatchCount = _maximumObservedBatchCount,
            LastReconciledRootCount = _lastReconciledRootCount,
            IgnoredEventCount = Interlocked.Read( ref _ignoredEventCount ),
            Roots = _roots
                .Values.OrderBy( static root => root.Path, StringComparer.OrdinalIgnoreCase )
                .Select( static root => root.Snapshot( ) )
                .ToList( )
        };
    }

    private bool CanAdvanceCheckpoint( ) => _options.EnableIncrementalIndexing && _journal.IsOwner;
}

internal sealed record IncrementalPathRequest( string Path, bool RemoveDescendants );

internal sealed record IncrementalWorkItem( string Path, string State, string Reason );
