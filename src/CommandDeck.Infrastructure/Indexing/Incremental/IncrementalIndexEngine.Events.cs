using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

internal sealed partial class IncrementalIndexEngine
{
    private const int MinimumBatchLimit = 32;
    private const int MaximumBatchLimit = 16_384;

    private const string JournalWriteFailedReason = "event-journal-write-failed";

    private const string WatcherOverflowReason = "watcher-overflow";
    private const int MinimumDebounceMilliseconds = 20;
    private const int MaximumDebounceMilliseconds = 500;
    private const int MaximumEventLatencyMilliseconds = 950;

    private void OnUpsert( object sender, FileSystemEventArgs args ) =>
        Record( IncrementalEventKind.Upsert, args.FullPath, oldPath: null );

    private void OnDelete( object sender, FileSystemEventArgs args ) =>
        Record( IncrementalEventKind.Delete, args.FullPath, oldPath: null );

    private void OnRename( object sender, RenamedEventArgs args ) =>
        Record( IncrementalEventKind.Rename, args.FullPath, args.OldFullPath );

    private void RecordOverflow( string root ) =>
        Record( IncrementalEventKind.Overflow, root, oldPath: null );

    private void Record( IncrementalEventKind kind, string path, string? oldPath )
    {
        Interlocked.Increment( ref _received );
        if ( kind == IncrementalEventKind.Overflow )
        {
            Interlocked.Increment( ref _lost );
        }
        else
        {
            // A rule change in a repository names every folder below it; the
            // outermost ones cover the rest, so only they are journaled and watched again.
            var scopes = CollapseNestedScopes( GetRuleChangeScopes( path, oldPath ) );
            if ( scopes.Length > 0 )
            {
                Interlocked.Increment( ref _policyChanges );
                foreach ( var scope in scopes )
                {
                    RecordAccepted( IncrementalEventKind.PolicyChanged, scope, null );
                }

                // Refreshing the old rule scope does not index a rename's new
                // destination. Preserve both sides of the normal rename below.
                if ( kind != IncrementalEventKind.Rename )
                {
                    return;
                }
            }

            var accepted = _exclusions.ShouldObserve( path );
            var oldAccepted = oldPath is not null && _exclusions.ShouldObserve( oldPath );
            if ( IsOutsideAcceptedPaths( accepted, oldAccepted ) )
            {
                Interlocked.Increment( ref _ignoredEventCount );

                return;
            }

            if ( !accepted )
            {
                kind = IncrementalEventKind.Delete;
                path = oldPath!;
                oldPath = null;
            }
            else if ( HasRejectedOldPath( oldPath, oldAccepted ) )
            {
                kind = IncrementalEventKind.Upsert;
                oldPath = null;
            }
        }

        RecordAccepted( kind, path, oldPath );
    }

    // The journaled events not yet applied, oldest first.
    internal IReadOnlyList<IncrementalJournalEvent> SnapshotPendingEvents( ) => _journal.ReadPending( );

    private void RecordAccepted( IncrementalEventKind kind, string path, string? oldPath )
    {
        lock ( _statusLock )
        {
            var root = FindRoot( path );
            if ( root is { Paused: true, Resuming: false } )
            {
                root.PendingEventCount++;
                _lastEventAt = DateTimeOffset.UtcNow;
                // The first dirty indication must survive a crash. A resume
                // always walks the root, so subsequent counts can stay live.
                if ( !root.DirtyPersisted )
                {
                    PersistRootStatesUnderLock( );
                    root.DirtyPersisted = true;
                }

                return;
            }
        }

        try
        {
            _journal.Append( kind, path, oldPath );

            lock ( _statusLock )
            {
                _lastEventAt = DateTimeOffset.UtcNow;
            }
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            RequireReconciliation( JournalWriteFailedReason );
            SetError( exception.Message );
        }

        Interlocked.Increment( ref _eventVersion );
        Signal( );
    }

    private async Task RunAsync( CancellationToken cancellationToken )
    {
        while ( !cancellationToken.IsCancellationRequested )
        {
            await _signal
                .WaitAsync( cancellationToken )
                .ConfigureAwait( false );

            await DebounceAsync( cancellationToken )
                .ConfigureAwait( false );

            var delay = _retryAfter - Environment.TickCount64;
            if ( delay > 0 )
            {
                await Task.Delay( TimeSpan.FromMilliseconds( delay ), cancellationToken ).ConfigureAwait( false );
            }

            CommitJournalWindow( );
            var batch = CapturePendingBatch( );
            if ( batch is not null )
            {
                try
                {
                    await ProcessPendingAsync( batch, cancellationToken ).ConfigureAwait( false );
                }
                catch ( OperationCanceledException ) when ( cancellationToken.IsCancellationRequested )
                {
                    _cancellations++;

                    throw;
                }
            }
        }
    }

    // One disk flush covers every event recorded during the debounce window.
    private void CommitJournalWindow( )
    {
        try
        {
            _journal.Commit( );
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            RequireReconciliation( JournalWriteFailedReason );
            SetError( exception.Message );
        }
    }

    private async ValueTask DebounceAsync( CancellationToken cancellationToken )
    {
        var debounceMilliseconds = GetDebounceMilliseconds( );
        var maximumLatencyMilliseconds = GetMaximumLatencyMilliseconds( debounceMilliseconds );
        var started = Environment.TickCount64;
        var observed = Volatile.Read( ref _eventVersion );

        while ( Environment.TickCount64 - started < maximumLatencyMilliseconds )
        {
            await Task
                .Delay( debounceMilliseconds, cancellationToken )
                .ConfigureAwait( false );

            var current = Volatile.Read( ref _eventVersion );
            if ( current == observed )
            {
                return;
            }

            observed = current;
        }
    }

    // A burst larger than the batch limit is applied in journal order, one
    // bounded batch at a time: the journal holds every event durably, so nothing
    // is lost, and the work stays proportional to the changes. Reconciling the
    // whole root instead made a busy home folder rescan hundreds of thousands of
    // entries, and the events that arrived meanwhile started the next rescan.
    // Only a watcher overflow, which loses events, still needs reconciliation.
    internal PendingIndexBatch? CapturePendingBatch( )
    {
        var batchLimit = Math.Clamp( _options.IncrementalEventBatchLimit, MinimumBatchLimit, MaximumBatchLimit );
        var pending = _journal.ReadPending( Math.Min( batchLimit, _budget?.BatchLimit ?? batchLimit ) );
        bool mustReconcile;

        lock ( _statusLock )
        {
            if ( _pausedUntilFullScan )
            {
                return null;
            }

            mustReconcile = _reconciliationRequired;
        }

        if ( HasWatcherOverflow( pending ) )
        {
            if ( !mustReconcile )
            {
                RequireReconciliation( WatcherOverflowReason );
            }

            mustReconcile = true;
        }

        if ( !mustReconcile && _budget is not null )
        {
            pending = IndexWriteBudget.LimitPayload( pending, _options.MaximumExtractedBytes );
        }

        _maximumObservedBatchCount = Math.Max( _maximumObservedBatchCount, pending.Count );

        return new PendingIndexBatch( pending, mustReconcile );
    }

    internal async ValueTask ProcessPendingAsync( PendingIndexBatch batch, CancellationToken cancellationToken )
    {
        var pending = batch.Events;

        if ( batch.MustReconcile )
        {
            await ReconcilePendingAsync( cancellationToken )
                .ConfigureAwait( false );

            return;
        }

        if ( pending.Count == 0 )
        {
            return;
        }

        try
        {
            var paths = PlanChanges( pending, cancellationToken );
            var applied = await _applyPaths( paths, cancellationToken )
                .ConfigureAwait( false );

            if ( !applied )
            {
                ScheduleRetry( cancellationToken );

                return;
            }

            // The applied batch already saved the policy state under the catalog gate.
            _journal.AdvanceCheckpoint( pending[^1].Sequence, ContentExtractor.ExtractorVersion );

            lock ( _statusLock )
            {
                RecordApplied( pending.Count, paths.Length );
                _lastSuccessAt = DateTimeOffset.UtcNow;
                _lastError = null;
            }
        }
        catch ( Exception exception ) when ( exception is not OperationCanceledException )
        {
            SetError( exception.Message );
            ScheduleRetry( cancellationToken );
        }

        if ( _journal.PendingCount > 0 )
        {
            Signal( );
        }
    }

    private IncrementalPathRequest[] PlanChanges( IReadOnlyList<IncrementalJournalEvent> pending, CancellationToken token, string[]? covered = null )
    {
        Dictionary<string, bool> paths = new( StringComparer.Ordinal );

        foreach ( var change in pending )
        {
            token.ThrowIfCancellationRequested( );
            switch ( change.Kind )
            {
                case IncrementalEventKind.Upsert:
                    paths.TryAdd( change.Path, false );

                    break;
                case IncrementalEventKind.Delete:
                case IncrementalEventKind.PolicyChanged:
                    paths[change.Path] = true;

                    break;
                case IncrementalEventKind.Rename:
                    if ( change.OldPath is not null )
                    {
                        paths[change.OldPath] = true;
                    }

                    paths.TryAdd( change.Path, false );

                    break;
            }
        }

        if ( covered is not null )
        {
            foreach ( var path in paths.Keys.Where( path => covered.Any( root => IndexExclusionPolicy.IsWithin( path, root ) ) ).ToArray( ) )
            {
                paths.Remove( path );
            }
        }

        foreach ( var path in paths.Keys )
        {
            if ( !paths[path] && Directory.Exists( path ) )
            {
                paths[path] = true;
            }
        }

        var requests = CollapseCoveredPaths( paths );
        foreach ( var request in requests )
        {
            if ( request.RemoveDescendants && Directory.Exists( request.Path ) )
            {
                RefreshWatchedScope( request.Path, token );
            }
        }

        return requests;
    }

    internal sealed record PendingIndexBatch( IReadOnlyList<IncrementalJournalEvent> Events, bool MustReconcile );

    private static bool IsOutsideAcceptedPaths( bool accepted, bool oldAccepted )
    {
        return !accepted && !oldAccepted;
    }

    private static bool HasRejectedOldPath( [NotNullWhen( true )] string? oldPath, bool oldAccepted )
    {
        return oldPath is not null && !oldAccepted;
    }

    private static bool HasWatcherOverflow( IReadOnlyList<IncrementalJournalEvent> pending )
    {
        return pending.Any( static value => value.Kind == IncrementalEventKind.Overflow );
    }

    // A path below another path of the batch that removes its descendants needs
    // no request of its own: that change rescans or removes the whole subtree. A
    // rule change registers every directory of a repository as a scope, so one
    // edit otherwise rescans each nested folder once per ancestor scope.
    internal static IncrementalPathRequest[] CollapseCoveredPaths( IReadOnlyDictionary<string, bool> paths )
    {
        HashSet<string> subtrees = paths
            .Where( static value => value.Value )
            .Select( static value => Path.TrimEndingDirectorySeparator( value.Key ) )
            .ToHashSet( StringComparer.Ordinal );

        return paths
            .Where( value => !HasCoveringAncestor( value.Key, subtrees ) )
            .Select( static value => new IncrementalPathRequest( value.Key, value.Value ) )
            .ToArray( );
    }

    internal static string[] CollapseNestedScopes( string[] scopes )
    {
        if ( scopes.Length < 2 )
        {
            return scopes;
        }

        HashSet<string> subtrees = scopes
            .Select( static scope => Path.TrimEndingDirectorySeparator( scope ) )
            .ToHashSet( StringComparer.Ordinal );

        return scopes
            .Where( scope => !HasCoveringAncestor( scope, subtrees ) )
            .ToArray( );
    }

    private static bool HasCoveringAncestor( string path, HashSet<string> subtrees )
    {
        if ( subtrees.Count == 0 )
        {
            return false;
        }

        for ( var parent = Path.GetDirectoryName( Path.TrimEndingDirectorySeparator( path ) );
              !string.IsNullOrEmpty( parent );
              parent = Path.GetDirectoryName( parent ) )
        {
            if ( subtrees.Contains( parent ) )
            {
                return true;
            }
        }

        return false;
    }

    private string[] GetRuleChangeScopes( string path, string? oldPath )
    {
        return _exclusions
            .RuleChangeScopes( path )
            .Concat( oldPath is null ? [] : _exclusions.RuleChangeScopes( oldPath ) )
            .Distinct( StringComparer.Ordinal )
            .ToArray( );
    }

    private int GetDebounceMilliseconds( )
    {
        return Math.Clamp( _options.IncrementalDebounceMilliseconds, MinimumDebounceMilliseconds, MaximumDebounceMilliseconds );
    }

    private int GetMaximumLatencyMilliseconds( int debounceMilliseconds )
    {
        return Math.Clamp( _options.IncrementalMaximumLatencyMilliseconds, debounceMilliseconds, MaximumEventLatencyMilliseconds );
    }
}
