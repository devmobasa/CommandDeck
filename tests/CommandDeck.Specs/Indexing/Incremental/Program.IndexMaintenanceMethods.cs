namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task WatcherOverflowSurvivesRestartAndReconcilesOnlyItsRootAsync( )
    {
        var temporary = SpecTemporaryFiles.PathFor( $"commanddeck-overflow-restart-{Guid.NewGuid( ):N}" );
        var affectedRoot = Path.Combine( temporary, "affected" );
        var quietRoot = Path.Combine( temporary, "quiet" );
        Directory.CreateDirectory( affectedRoot );
        Directory.CreateDirectory( quietRoot );
        var changed = Path.Combine( affectedRoot, "changed.txt" );
        var deleted = Path.Combine( affectedRoot, "deleted.txt" );
        var quiet = Path.Combine( quietRoot, "quiet.txt" );
        await File.WriteAllTextAsync( changed, "overflow-before" );
        await File.WriteAllTextAsync( deleted, "delete-before" );
        await File.WriteAllTextAsync( quiet, "quiet-before" );

        var options = CreateIndexOperationsOptions( temporary, [affectedRoot, quietRoot], incrementalDebounceMilliseconds: 500 );

        SqliteCatalog catalog = new( options.Storage );
        await catalog.InitializeAsync( CancellationToken.None );

        try
        {
            await using ( IndexCoordinator first = new( catalog, catalog, options ) )
            {
                await first.StartAsync( CancellationToken.None );
                await first.ReindexAsync( progress: null, CancellationToken.None );
                first.ReportWatcherOverflow( affectedRoot );
                await File.WriteAllTextAsync( changed, "overflow-after" );
                File.Delete( deleted );
            }

            await using ( IndexCoordinator restarted = new( catalog, catalog, options ) )
            {
                await restarted.StartAsync( CancellationToken.None );

                await WaitUntilAsync( async ( ) =>
                {
                    var status = await restarted.GetIncrementalStatusAsync( CancellationToken.None );

                    return status is { ReconciliationRequired: false, PendingEventCount: 0 } &&
                           (await catalog.SearchAsync( QueryParser.Parse( "overflow-after" ), 10, CancellationToken.None )).Count == 1;
                }, TimeSpan.FromSeconds( 5 ) );

                Equal( 0, (await catalog.SearchAsync( QueryParser.Parse( "delete-before" ), 10, CancellationToken.None )).Count );
                Equal( 1, (await catalog.SearchAsync( QueryParser.Parse( "quiet-before" ), 10, CancellationToken.None )).Count );
                Equal( 1, (await restarted.GetIncrementalStatusAsync( CancellationToken.None )).LastReconciledRootCount );
            }
        }
        finally
        {
            await catalog.DisposeAsync( );
            Directory.Delete( temporary, recursive: true );
        }
    }

    private static async Task ScheduledMaintenanceIsDueOnceAndPersistsItsResultAsync( )
    {
        var temporary = SpecTemporaryFiles.PathFor( $"commanddeck-scheduled-maintenance-{Guid.NewGuid( ):N}" );
        var root = Path.Combine( temporary, "documents" );
        Directory.CreateDirectory( root );
        var stale = Path.Combine( root, "stale.txt" );
        await File.WriteAllTextAsync( stale, "scheduled-stale-marker" );

        var initialOptions = CreateIndexOperationsOptions( temporary, [root], enableIncrementalIndexing: false, enableScheduledMaintenance: false );

        var options = CreateIndexOperationsOptions( temporary, [root], enableIncrementalIndexing: false, enableScheduledMaintenance: true );

        AdjustableTimeProvider clock = new( new DateTimeOffset( 2035, 1, 2, 3, 4, 5,
            TimeSpan.Zero ) );

        SqliteCatalog catalog = new( options.Storage );
        await catalog.InitializeAsync( CancellationToken.None );

        try
        {
            await using ( IndexCoordinator initial = new( catalog, catalog, initialOptions, clock ) )
            {
                await initial.ReindexAsync( progress: null, CancellationToken.None );
            }

            File.Delete( stale );
            DateTimeOffset completed;

            await using ( IndexCoordinator indexer = new( catalog, catalog, options, clock ) )
            {
                True( !await indexer.RunMaintenanceIfDueAsync( CancellationToken.None ) );
                clock.Advance( TimeSpan.FromMinutes( 1 ) );

                Task<bool>[] attempts =
                [
                    indexer
                        .RunMaintenanceIfDueAsync( CancellationToken.None )
                        .AsTask( ),
                    indexer
                        .RunMaintenanceIfDueAsync( CancellationToken.None )
                        .AsTask( )
                ];

                var ran = await Task.WhenAll( attempts );
                var winnerCount = ran.Count( static value => value );
                if ( winnerCount != 1 )
                {
                    throw new InvalidOperationException( $"Expected one maintenance winner, got {winnerCount}." );
                }

                var staleSearchCount = (await catalog.SearchAsync( QueryParser.Parse( "scheduled-stale-marker" ), 10, CancellationToken.None )).Count;
                if ( staleSearchCount != 0 )
                {
                    throw new InvalidOperationException( $"Expected stale search removal, got {staleSearchCount} result(s)." );
                }

                var status = await indexer.GetIncrementalStatusAsync( CancellationToken.None );
                True( status.Maintenance.Enabled );
                True( !status.Maintenance.Running );

                if ( status.Maintenance.RemovedStalePathCount != 1 )
                {
                    throw new InvalidOperationException( "Expected one stale path removal, got " + $"{status.Maintenance.RemovedStalePathCount}." );
                }

                True( status.Maintenance.LastCompletedAt is not null );
                True( status.Maintenance.NextRunAt > status.Maintenance.LastCompletedAt );
                True( !await indexer.RunMaintenanceIfDueAsync( CancellationToken.None ) );
            }

            clock.Advance( TimeSpan.FromMinutes( 1 ) );

            await using ( IndexCoordinator cancelledIndexer = new( catalog, catalog, options, clock ) )
            {
                using CancellationTokenSource cancelled = new( );
                cancelled.Cancel( );

                await ThrowsAsync<OperationCanceledException>( async ( ) =>
                {
                    await cancelledIndexer.RunMaintenanceIfDueAsync( cancelled.Token );
                } );

                True( !(await cancelledIndexer.GetIncrementalStatusAsync( CancellationToken.None )).Maintenance.Running );
            }

            await using ( IndexCoordinator recovered = new( catalog, catalog, options, clock ) )
            {
                True( await recovered.RunMaintenanceIfDueAsync( CancellationToken.None ) );

                completed = (await recovered.GetIncrementalStatusAsync( CancellationToken.None )).Maintenance.LastCompletedAt!.Value;
            }

            await using IndexCoordinator reopened = new( catalog, catalog, options, clock );
            var persisted = await reopened.GetIncrementalStatusAsync( CancellationToken.None );
            Equal( completed, persisted.Maintenance.LastCompletedAt );
            Equal( 0L, persisted.Maintenance.RemovedStalePathCount );
            True( persisted.Maintenance.NextRunAt > persisted.Maintenance.LastCompletedAt );
        }
        finally
        {
            await catalog.DisposeAsync( );
            Directory.Delete( temporary, recursive: true );
        }
    }

    private static async Task ScheduledIntegrityRunsDailyAsync( )
    {
        var temporary = SpecTemporaryFiles.PathFor( $"commanddeck-daily-integrity-{Guid.NewGuid( ):N}" );
        Directory.CreateDirectory( temporary );
        var options = CreateIndexOperationsOptions( temporary, [temporary], enableIncrementalIndexing: false, enableScheduledMaintenance: true );
        var start = new DateTimeOffset( 2035, 1, 2, 3, 4, 5, TimeSpan.Zero );
        AdjustableTimeProvider clock = new( start );
        try
        {
            await using SqliteCatalog catalog = new( options.Storage );
            await catalog.InitializeAsync( CancellationToken.None );
            // The six-field file predates independent integrity scheduling.
            await File.WriteAllTextAsync( options.Storage.DatabasePath + ".index-maintenance",
                FormattableString.Invariant( $"||{start.ToUnixTimeMilliseconds( )}||0|0" ) );

            for ( var hours = 0; hours <= 24; hours += 6 )
            {
                await using IndexCoordinator indexer = new( catalog, catalog, options, clock );
                True( await indexer.RunMaintenanceIfDueAsync( CancellationToken.None ) );
                var run = (await indexer.GetIncrementalStatusAsync( CancellationToken.None )).Maintenance;
                True( run is { LastError: null, CleanupMilliseconds: >= 0, OptimizationMilliseconds: >= 0 } );
                Equal( hours == 24 ? start.AddDays( 1 ) : start, run.LastIntegrityCompletedAt );
                if ( hours is 0 or 24 )
                {
                    True( run is { IntegrityMilliseconds: >= 0, SqliteIntegrityMilliseconds: >= 0, ProjectionConsistencyMilliseconds: >= 0 } );
                }
                else
                {
                    True( run is { IntegrityMilliseconds: null, SqliteIntegrityMilliseconds: null, ProjectionConsistencyMilliseconds: null } );
                }

                clock.Advance( TimeSpan.FromHours( 6 ) );
            }
        }
        finally
        {
            Directory.Delete( temporary, recursive: true );
        }
    }

    private sealed class AdjustableTimeProvider( DateTimeOffset utcNow ) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow( ) => _utcNow;

        public void Advance( TimeSpan duration ) => _utcNow += duration;
    }

    private static async Task VerifyIndexControlProtocolAsync( UnixProtocolClient client, string rootId, string filePath, CancellationToken cancellationToken )
    {
        var paused = await SendAndReadStatusAsync( client, new ProtocolRequest { RequestId = 391, Operation = ProtocolOperations.IndexPause, RootId = rootId },
            cancellationToken );

        True( paused.RuntimeStatus!.Indexing.Roots.Single( root => root.Id == rootId ).Paused );

        var resumed = await SendAndReadStatusAsync( client,
            new ProtocolRequest { RequestId = 392, Operation = ProtocolOperations.IndexResume, RootId = rootId }, cancellationToken );

        True( !resumed.RuntimeStatus!.Indexing.Roots.Single( root => root.Id == rootId ).Paused );

        await client.SendAsync( new ProtocolRequest
        {
            RequestId = 393,
            Operation = ProtocolOperations.Reindex,
            Scope = IndexReindexScopeKinds.File,
            Path = filePath
        }, cancellationToken );

        ReindexReport? report = null;
        var done = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken );
        timeout.CancelAfter( TimeSpan.FromSeconds( 5 ) );

        await foreach ( var line in client.ReadRawMessagesAsync( timeout.Token ) )
        {
            var message = DeserializeMessage( line );
            if ( message?.RequestId != 393 )
            {
                continue;
            }

            report ??= message.ReindexReport;

            if ( message.Type == ProtocolMessageTypes.Done )
            {
                done = true;

                break;
            }
        }

        True( done );
        Equal( "file", report?.Scope );
    }

    private static async Task MaintenanceDefersUnderPressureAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "documents" ) ).FullName;
            var options = CreateIndexOperationsOptions( sandbox, [root], enableIncrementalIndexing: false, enableScheduledMaintenance: true );
            AdjustableTimeProvider clock = new( DateTimeOffset.UtcNow );
            await using SqliteCatalog catalog = new( options.Storage );
            var busy = true;
            await using IndexCoordinator indexer = new( catalog, catalog, options, clock ) { MaintenancePressure = ( ) => busy };
            await indexer.ReindexAsync( null, default );
            True( !await indexer.RunMaintenanceIfDueAsync( default ) );
            clock.Advance( TimeSpan.FromMinutes( 1 ) );
            True( await indexer.RunMaintenanceIfDueAsync( default ) );
            var deferred = (await indexer.GetIncrementalStatusAsync( default )).Maintenance;
            True( deferred is { CleanupMilliseconds: >= 0, IntegrityMilliseconds: >= 0, OptimizationMilliseconds: >= 0 } );
            Equal( "pressure", deferred.OptimizationDeferredReason );
            True( deferred.LastCompletedAt.HasValue && !deferred.LastOptimizedAt.HasValue );
            busy = false;
            clock.Advance( deferred.NextRunAt!.Value - clock.GetUtcNow( ) );
            catalog.WriteBudget.BeginSearch( );
            True( await indexer.RunMaintenanceIfDueAsync( default ) );
            catalog.WriteBudget.EndSearch( );
            var searching = (await indexer.GetIncrementalStatusAsync( default )).Maintenance;
            Equal( "search", searching.OptimizationDeferredReason );
            clock.Advance( searching.NextRunAt!.Value - clock.GetUtcNow( ) );
            True( await indexer.RunMaintenanceIfDueAsync( default ) );
            var idle = (await indexer.GetIncrementalStatusAsync( default )).Maintenance;
            True( idle.LastError is null, idle.LastError ?? string.Empty );
            True( idle is { CleanupMilliseconds: null, IntegrityMilliseconds: null, OptimizationMilliseconds: >= 0 } );
            Equal( clock.GetUtcNow( ), idle.LastOptimizedAt );
            True( idle.OptimizationDeferredReason is null );
            clock.Advance( TimeSpan.FromMinutes( 1 ) );
            True( await indexer.RunMaintenanceIfDueAsync( default ) );
            Equal( idle.LastOptimizedAt, (await indexer.GetIncrementalStatusAsync( default )).Maintenance.LastOptimizedAt );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
