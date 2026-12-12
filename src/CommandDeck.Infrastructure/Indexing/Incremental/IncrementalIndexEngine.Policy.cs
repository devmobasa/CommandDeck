namespace CommandDeck;

internal sealed partial class IncrementalIndexEngine
{
    private const string PolicyWatcherOverflowReason = "policy-watcher-overflow";

    private readonly object _policyWatcherLock = new( );
    private sealed record PolicyWatch( FileSystemWatcher Watcher, LinuxDirectoryIdentity Identity );

    private readonly Dictionary<string, PolicyWatch> _policyWatchers = new( StringComparer.Ordinal );
    private bool _policyWatchersDisposed;

    private readonly IndexWriteBudget? _budget;

    public async ValueTask SavePolicyStateAsync( CancellationToken token, bool resuming = false )
    {
        RefreshPolicyWatchers( resuming, token );
        if ( !PolicyReconciliationRequired )
        {
            var estimate = _policyState.EstimateWriteBytes( _exclusions );
            if ( _budget is not null && estimate > 0 )
            {
                await _budget.PaceAsync( estimate, recovery: false, token ).ConfigureAwait( false );
            }

            _policyState.Write( _exclusions );
        }
    }

    private void RefreshPolicyWatchers( bool requireCoverage = false, CancellationToken token = default )
    {
        if ( CannotReconcilePolicy( ) )
        {
            return;
        }

        var directories = _exclusions.ExternalControlDirectories( ).ToHashSet( StringComparer.Ordinal );
        List<FileSystemWatcher> retired = [];
        var recheck = requireCoverage;
        try
        {
            lock ( _policyWatcherLock )
            {
                if ( _policyWatchersDisposed )
                {
                    return;
                }

                foreach ( var (path, registration) in _policyWatchers )
                {
                    if ( directories.Contains( path ) && LinuxMountIdentity.TryGetDirectory( path, true, out var identity )
                         && identity == registration.Identity )
                    {
                        continue;
                    }

                    _policyWatchers.Remove( path );
                    retired.Add( registration.Watcher );
                }

                foreach ( var directory in directories )
                {
                    if ( !_policyWatchers.ContainsKey( directory ) )
                    {
                        RegisterPolicyWatcher( directory, retired, requireCoverage );
                        recheck = true;
                    }
                }
            }
        }
        finally
        {
            foreach ( var watcher in retired )
            {
                watcher.Dispose( );
            }
        }

        // Re-read after arming a new instance, including after a directory
        // replacement. Events arriving after this point are already covered.
        if ( recheck )
        {
            foreach ( var path in _exclusions.ExternalControlFiles( ) )
            {
                token.ThrowIfCancellationRequested( );
                if ( _exclusions.Inputs.ControlChangedSinceObservation( path ) )
                {
                    Record( IncrementalEventKind.Upsert, path, null );
                }
            }
        }
    }

    private void RegisterPolicyWatcher( string directory, List<FileSystemWatcher> retired, bool requireCoverage )
    {
        FileSystemWatcher? watcher = null;
        try
        {
            if ( !LinuxMountIdentity.TryGetDirectory( directory, true, out var identity ) )
            {
                throw new DirectoryNotFoundException( directory );
            }

            watcher = CreatePolicyWatcher( directory );
            watcher.Created += OnUpsert;
            watcher.Changed += OnUpsert;
            watcher.Deleted += OnDelete;
            watcher.Renamed += OnRename;
            watcher.Error += OnPolicyWatcherError;
            _policyWatchers.Add( directory, new PolicyWatch( watcher, identity ) );
            watcher.EnableRaisingEvents = true;
        }
        catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException or ArgumentException )
        {
            if ( watcher is not null )
            {
                _policyWatchers.Remove( directory );
                retired.Add( watcher );
            }

            SetError( $"Could not watch repository ignore rules: {error.Message}" );
            if ( requireCoverage )
            {
                throw;
            }
        }
    }

    private void OnPolicyWatcherError( object sender, ErrorEventArgs args )
    {
        var failed = ( FileSystemWatcher ) sender;
        var directory = failed.Path;
        lock ( _policyWatcherLock )
        {
            if ( !_policyWatchers.TryGetValue( directory, out var current ) || !ReferenceEquals( current.Watcher, failed ) )
            {
                return;
            }

            _policyWatchers.Remove( directory );
        }

        // A callback from a retired instance must never evict its replacement.
        // Disposal can wait for callbacks, so do it on a separate worker.
        ThreadPool.QueueUserWorkItem( static watcher => watcher.Dispose( ), failed, preferLocal: false );
        if ( _exclusions.Inputs.ControlScopes( directory ).Any( ) )
        {
            Record( IncrementalEventKind.Upsert, directory, null );
        }
        else
        {
            RequireReconciliation( PolicyWatcherOverflowReason );
        }
    }

    private void DisposePolicyWatchers( )
    {
        PolicyWatch[] retired;
        lock ( _policyWatcherLock )
        {
            _policyWatchersDisposed = true;
            retired = [.. _policyWatchers.Values];
            _policyWatchers.Clear( );
        }

        foreach ( var registration in retired )
        {
            registration.Watcher.Dispose( );
        }
    }

    private async ValueTask ReconcilePendingAsync( CancellationToken cancellationToken )
    {
        string? reason;
        long version;

        lock ( _statusLock )
        {
            _reconciling = true;
            reason = _reconciliationReason;
            version = _recoveryVersion;
        }

        // Capture every affected root and the sequence before scanning. Events
        // arriving during reconciliation must survive that scan's checkpoint.
        var limit = reason == IndexingConstants.ExtractorChangedReason ? 0 : MaximumBatchLimit;
        var snapshot = _journal.CaptureRecovery( limit, out var checkpoint );

        string[] affectedRoots = [];

        try
        {
            var recoveryRoots = GetRecoveryRoots( snapshot );

            // Lost directory events can leave both missing and stale watches.
            // Replace affected instances before scanning; retained roots keep
            // buffering events while their shared reader restarts.
            if ( recoveryRoots.Count > 0 )
            {
                var targetsChanged = RestoreWatchers( rootId: null, recoveryRoots, cancellationToken );
                if ( !targetsChanged && reason == WatcherOverflowReason )
                {
                    affectedRoots = [.. recoveryRoots];
                }
            }

            // Keep both sides of moves in the same publication, including
            // changes outside the interrupted roots.
            var outside = affectedRoots.Length == 0 ? [] : PlanChanges( snapshot, cancellationToken, affectedRoots );
            lock ( _statusLock )
            {
                _lastReconciledRootCount = affectedRoots.Length;
                _lastRecoveryReason = reason;
                _lastRecoveryIds = _roots.Values.Where( root => affectedRoots.Length == 0 || affectedRoots.Contains( root.Path, StringComparer.Ordinal ) )
                    .Select( static root => root.Id ).ToArray( );
            }

            var reconciled = await _reconcile( affectedRoots, outside, cancellationToken )
                .ConfigureAwait( false );

            if ( !reconciled )
            {
                lock ( _statusLock )
                {
                    _reconciling = false;
                }

                ScheduleRetry( cancellationToken );

                return;
            }

            await SavePolicyStateAsync( cancellationToken ).ConfigureAwait( false );
            _journal.AdvanceCheckpoint( checkpoint, ContentExtractor.ExtractorVersion );

            lock ( _statusLock )
            {
                _reconciling = false;

                RecordApplied( snapshot.Length, affectedRoots.Length + outside.Length );
                if ( _pausedUntilFullScan || version != _recoveryVersion )
                {
                    return;
                }

                _reconciliationRequired = false;
                _reconciliationReason = null;
                _lastSuccessAt = DateTimeOffset.UtcNow;
                _lastError = null;
            }

            if ( _journal.PendingCount > 0 )
            {
                Signal( );
            }
        }
        catch ( Exception exception ) when ( exception is not OperationCanceledException )
        {
            SetError( exception.Message );

            lock ( _statusLock )
            {
                _reconciling = false;
            }

            ScheduleRetry( cancellationToken );
        }
    }

    private bool CannotReconcilePolicy( )
    {
        return !_options.EnableIncrementalIndexing || !_journal.IsOwner;
    }

    private static FileSystemWatcher CreatePolicyWatcher( string directory )
    {
        return new( directory )
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
    }

    private HashSet<string> GetRecoveryRoots( IReadOnlyList<IncrementalJournalEvent> snapshot )
    {
        return snapshot
            .Where( static entry => entry.Kind == IncrementalEventKind.Overflow )
            .Select( entry => FindRoot( entry.Path )
                ?.Path )
            .OfType<string>( )
            .ToHashSet( StringComparer.Ordinal );
    }
}
