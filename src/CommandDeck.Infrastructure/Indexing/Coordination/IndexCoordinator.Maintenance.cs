namespace CommandDeck;

public sealed partial class IndexCoordinator
{
    private readonly IndexMaintenanceStateStore _maintenanceStateStore;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _lifetime = new( );
    private readonly object _maintenanceStateLock = new( );
    private readonly object _startLock = new( );
    private DateTimeOffset? _maintenanceLastStartedAt;
    private DateTimeOffset? _maintenanceLastCompletedAt;
    private DateTimeOffset? _maintenanceNextRunAt;
    private string? _maintenanceLastError;
    private long _maintenanceRemovedStalePathCount;
    private const int MaximumOptimizationRetries = 3;
    private DateTimeOffset? _optimizationRetryAt;
    private int _optimizationRetries;
    private long _optimizedRevision = -1;
    private DateTimeOffset? _lastOptimizedAt;
    private string? _optimizationDeferredReason;
    private long _maintenanceDuration;
    internal Func<bool> MaintenancePressure { get; init; } = IndexWriteBudget.UnderPressure;
    private int _maintenanceRunning;
    private Task? _maintenanceTask;
    private Task? _disabledPolicyTask;

    public async ValueTask<bool> RunMaintenanceIfDueAsync( CancellationToken cancellationToken )
    {
        ObjectDisposedException.ThrowIf( _disposed, this );

        if ( !_options.Indexing.EnableScheduledMaintenance )
        {
            return false;
        }

        EnsureMaintenanceScheduled( );
        var now = _timeProvider.GetUtcNow( );

        lock ( _maintenanceStateLock )
        {
            if ( IsMaintenanceNotDue( now ) )
            {
                return false;
            }
        }

        if ( Interlocked.CompareExchange( ref _maintenanceRunning, 1, 0 ) != 0 )
        {
            return false;
        }

        var started = Environment.TickCount64;
        try
        {
            bool retry;
            lock ( _maintenanceStateLock )
            {
                // A competing caller can finish between the due check and ownership.
                if ( IsMaintenanceNotDue( now ) )
                {
                    return false;
                }

                retry = now < _maintenanceNextRunAt;
                Interlocked.Increment( ref _scheduledMaintenance );
                _maintenanceLastStartedAt = now;
                _maintenanceLastError = null;
                PersistMaintenanceStateUnderLock( lastRunSucceeded: false );
            }

            await StartAsync( cancellationToken )
                .ConfigureAwait( false );

            EnsureCatalogMutationOwnership( );

            await _indexLock
                .WaitAsync( cancellationToken )
                .ConfigureAwait( false );

            long removed = 0;
            string? deferred;
            try
            {
                if ( !retry )
                {
                    CancelFullScan( );
                    removed = await RemoveStaleIndexedPathsAsync( cancellationToken ).ConfigureAwait( false );
                    var integrity = await _catalogOperations.CheckIntegrityAsync( cancellationToken ).ConfigureAwait( false );
                    if ( !integrity.Succeeded )
                    {
                        throw new InvalidOperationException( "Scheduled catalog integrity validation failed." );
                    }
                }

                deferred = await OptimizeWhenQuietAsync( cancellationToken ).ConfigureAwait( false );
            }
            finally
            {
                StartBackgroundReindex( );
                _indexLock.Release( );
            }

            var completed = _timeProvider.GetUtcNow( );

            lock ( _maintenanceStateLock )
            {
                _maintenanceLastCompletedAt = completed;
                if ( !retry )
                {
                    _maintenanceNextRunAt = completed + MaintenanceInterval;
                    _maintenanceRemovedStalePathCount = removed;
                    _optimizationRetries = 0;
                }

                _maintenanceDuration = Environment.TickCount64 - started;
                _maintenanceLastError = null;
                _optimizationDeferredReason = deferred;
                _optimizationRetryAt = null;
                if ( deferred is not null && ++_optimizationRetries <= MaximumOptimizationRetries )
                {
                    _optimizationRetryAt = completed + TimeSpan.FromSeconds( 15 * _optimizationRetries );
                }

                PersistMaintenanceStateUnderLock( lastRunSucceeded: true );
            }

            return true;
        }
        catch ( Exception exception ) when ( exception is not OperationCanceledException )
        {
            lock ( _maintenanceStateLock )
            {
                _optimizationRetryAt = null;
                _maintenanceDuration = Environment.TickCount64 - started;
                _maintenanceLastError = exception.Message;
                _maintenanceNextRunAt = _timeProvider.GetUtcNow( ) + MaintenanceInterval;
                PersistMaintenanceStateUnderLock( lastRunSucceeded: false );
            }

            return true;
        }
        finally
        {
            Interlocked.Exchange( ref _maintenanceRunning, 0 );
        }
    }

    private DateTimeOffset? NextMaintenanceAt =>
        _optimizationRetryAt < _maintenanceNextRunAt ? _optimizationRetryAt : _maintenanceNextRunAt;

    private async ValueTask<string?> OptimizeWhenQuietAsync( CancellationToken token )
    {
        if ( _catalogOperations is SqliteCatalog sqlite )
        {
            var revision = sqlite.SearchRevision;
            if ( revision == _optimizedRevision )
            {
                return null;
            }

            var status = _incremental.GetStatus( );
            if ( status.PendingEventCount > 0 || status.Reconciling || status.ReconciliationRequired )
            {
                return "indexing";
            }

            if ( sqlite.WriteBudget.Searching )
            {
                return "search";
            }

            if ( MaintenancePressure( ) )
            {
                return "pressure";
            }

            await sqlite.MergeSearchSegmentsAsync( token ).ConfigureAwait( false );
            _optimizedRevision = revision;
        }
        else if ( !(await _catalogOperations.OptimizeAsync( token ).ConfigureAwait( false )).Succeeded )
        {
            throw new InvalidOperationException( "Scheduled catalog optimization failed." );
        }

        lock ( _maintenanceStateLock )
        {
            _lastOptimizedAt = _timeProvider.GetUtcNow( );
        }

        return null;
    }

    private TimeSpan MaintenanceInterval =>
        TimeSpan.FromMinutes( _options.Indexing.MaintenanceIntervalMinutes );

    private async Task RunMaintenanceLoopAsync( CancellationToken cancellationToken )
    {
        while ( !cancellationToken.IsCancellationRequested )
        {
            DateTimeOffset next;

            lock ( _maintenanceStateLock )
            {
                next = NextMaintenanceAt ?? _timeProvider.GetUtcNow( ) + MaintenanceInterval;
            }

            var delay = next - _timeProvider.GetUtcNow( );
            if ( delay > TimeSpan.Zero )
            {
                await Task
                    .Delay( delay, _timeProvider, cancellationToken )
                    .ConfigureAwait( false );
            }

            await RunMaintenanceIfDueAsync( cancellationToken )
                .ConfigureAwait( false );
        }
    }

    private async ValueTask<long> RemoveStaleIndexedPathsAsync( CancellationToken cancellationToken )
    {
        const int pathBatchSize = 256;
        long removed = 0;
        string? afterPath = null;

        while ( true )
        {
            var paths = await _catalog
                .GetIndexedPathsAfterAsync( afterPath, pathBatchSize, cancellationToken )
                .ConfigureAwait( false );

            if ( paths.Count == 0 )
            {
                return removed;
            }

            afterPath = paths[^1];
            var stale = FindStalePaths( paths );
            if ( stale.Count > 0 )
            {
                await _catalog
                    .ApplyPathChangesAsync( stale, cancellationToken )
                    .ConfigureAwait( false );

                removed += stale.Count;
            }

            if ( paths.Count < pathBatchSize )
            {
                return removed;
            }
        }
    }

    private void EnsureMaintenanceScheduled( )
    {
        lock ( _maintenanceStateLock )
        {
            if ( _maintenanceNextRunAt is not null )
            {
                return;
            }

            _maintenanceNextRunAt = _timeProvider.GetUtcNow( ) + MaintenanceInterval;
            PersistMaintenanceStateUnderLock( lastRunSucceeded: false );
        }
    }

    private IncrementalIndexStatus WithMaintenanceStatus( IncrementalIndexStatus status ) =>
        new( )
        {
            Started = status.Started,
            Reconciling = status.Reconciling,
            ReconciliationRequired = status.ReconciliationRequired,
            ReconciliationReason = status.ReconciliationReason,
            WatchedRootCount = status.WatchedRootCount,
            UnwatchedRoots = status.UnwatchedRoots,
            PendingEventCount = status.PendingEventCount,
            LastEventAt = status.LastEventAt,
            LastSuccessAt = status.LastSuccessAt,
            LastError = status.LastError,
            ExtractorVersion = status.ExtractorVersion,
            Roots = status.Roots,
            IgnoredEventCount = status.IgnoredEventCount,
            MaximumObservedBatchCount = status.MaximumObservedBatchCount,
            LastReconciledRootCount = status.LastReconciledRootCount,
            Publication = (_catalog as SqliteCatalog)?.Publication ?? status.Publication,
            Activity = status.Activity with
            {
                ManualReindexes = Interlocked.Read( ref _manualReindexes ),
                ScheduledMaintenance = Interlocked.Read( ref _scheduledMaintenance )
            },
            Maintenance = GetMaintenanceStatus( )
        };

    private IndexMaintenanceStatus GetMaintenanceStatus( )
    {
        lock ( _maintenanceStateLock )
        {
            return new IndexMaintenanceStatus
            {
                Enabled = _options.Indexing.EnableScheduledMaintenance,
                Running = Volatile.Read( ref _maintenanceRunning ) != 0,
                LastStartedAt = _maintenanceLastStartedAt,
                LastCompletedAt = _maintenanceLastCompletedAt,
                NextRunAt = NextMaintenanceAt,
                DurationMilliseconds = _maintenanceDuration,
                LastOptimizedAt = _lastOptimizedAt,
                OptimizationDeferredReason = _optimizationDeferredReason,
                LastError = _maintenanceLastError,
                RemovedStalePathCount = _maintenanceRemovedStalePathCount
            };
        }
    }

    private void RestoreMaintenanceState( PersistedIndexMaintenanceState state )
    {
        _maintenanceLastStartedAt = FromUnixMilliseconds( state.LastStartedUnixMilliseconds );
        _maintenanceLastCompletedAt = FromUnixMilliseconds( state.LastCompletedUnixMilliseconds );
        _maintenanceNextRunAt = FromUnixMilliseconds( state.NextRunUnixMilliseconds );
        _maintenanceLastError = state.LastError;
        _maintenanceRemovedStalePathCount = state.RemovedStalePathCount;
    }

    private void PersistMaintenanceStateUnderLock( bool lastRunSucceeded ) =>
        _maintenanceStateStore.Write( new PersistedIndexMaintenanceState
        {
            LastStartedUnixMilliseconds = _maintenanceLastStartedAt?.ToUnixTimeMilliseconds( ),
            LastCompletedUnixMilliseconds = _maintenanceLastCompletedAt?.ToUnixTimeMilliseconds( ),
            NextRunUnixMilliseconds = _maintenanceNextRunAt?.ToUnixTimeMilliseconds( ),
            LastError = _maintenanceLastError,
            RemovedStalePathCount = _maintenanceRemovedStalePathCount,
            LastRunSucceeded = lastRunSucceeded
        } );

    private static DateTimeOffset? FromUnixMilliseconds( long? value ) =>
        value is null ? null : DateTimeOffset.FromUnixTimeMilliseconds( value.Value );

    private bool IsMaintenanceNotDue( DateTimeOffset now )
    {
        return NextMaintenanceAt is null || now < NextMaintenanceAt;
    }

    private static List<IndexedPathChange> FindStalePaths( IReadOnlyList<string> paths )
    {
        return paths
            .Where( static path => IndexPathProbe.Missing( path ) )
            .Select( static path => new IndexedPathChange { Path = path, RemoveDescendants = true } )
            .ToList( );
    }
}
