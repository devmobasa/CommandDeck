namespace CommandDeck.Specs;

public static partial class Program
{
    // Keep the real admission, journal and publisher. Drive the watch sink by hand so a
    // second notification or an offline scan cannot repair a missed deletion.
    private static CommandDeckOptions BatchOptions( string database, string root, bool hidden = true, bool watch = false )
    {
        var options = CreateIncrementalIndexOptions( database, root );
        options.Indexing.Roots[0] = options.Indexing.Roots[0] with { IncludeHidden = hidden, RespectGitIgnore = true };

        return new CommandDeckOptions
        {
            Storage = options.Storage,
            Indexing = options.Indexing with { EnableIncrementalIndexing = watch, EnableScheduledMaintenance = false }
        };
    }

    private static async Task ApplyCapturedAsync( IncrementalIndexEngine engine, int? expectedCount = null )
    {
        var batch = engine.CapturePendingBatch( ) ?? throw new InvalidOperationException( "No batch captured." );
        True( !batch.MustReconcile && batch.Events.Count > 0 );
        Equal( expectedCount ?? batch.Events.Count, batch.Events.Count );
        var applied = engine.GetStatus( ).Activity.Applied;
        await engine.ProcessPendingAsync( batch, default );
        var status = engine.GetStatus( );
        True( status.LastError is null, status.LastError ?? "" );
        Equal( applied + batch.Events.Count, status.Activity.Applied );
        Equal( 0, status.PendingEventCount );
        True( !status.ReconciliationRequired && status.Activity.LastRecoveryRootIds.Length == 0 );
    }

    private static async Task NestedRepositoryMoveAsync( bool watch )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Path.Combine( sandbox, "root" );
            var outer = Path.Combine( root, "outer" );
            var inner = Path.Combine( outer, "inner" );
            var peer = Path.Combine( root, "outer-peer" );
            foreach ( var folder in new[] { inner, peer } )
            {
                Directory.CreateDirectory( Path.Combine( folder, ".git" ) );
                File.WriteAllText( Path.Combine( folder, ".gitignore" ), "*.ignored\n" );
            }

            File.WriteAllText( Path.Combine( outer, "sibling.txt" ), "siblingmarker" );
            File.WriteAllText( Path.Combine( inner, "file.txt" ), "innermarker" );
            var options = BatchOptions( Path.Combine( sandbox, "catalog.db" ), root, watch: watch );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            var engine = indexer.Incremental;
            var inputs = engine.Exclusions.Inputs;
            bool Registered( string scope ) => inputs.ControlScopes( Path.Combine( scope, ".gitignore" ) ).Contains( scope );
            True( Registered( inner ) && Registered( peer ) );
            Equal( 1, (await SearchAsync( catalog, "siblingmarker" )).Count );
            Equal( 1, (await SearchAsync( catalog, "innermarker" )).Count );

            var before = engine.GetStatus( );
            True( !watch || before.Roots.Single( ).Watched );
            var recoveries = catalog.Publication.RecoveryBatches;
            Directory.Move( outer, Path.Combine( sandbox, "outside" ) );
            if ( watch )
            {
                True( await WaitUntilAsync( ( ) =>
                {
                    var current = engine.GetStatus( );

                    return Task.FromResult( current.Activity.Applied > before.Activity.Applied && current.PendingEventCount == 0 );
                }, TimeSpan.FromSeconds( 5 ) ) );
            }
            else
            {
                (( IDirectoryWatchSink ) engine).OnChange( IncrementalEventKind.Delete, outer, null );
                await ApplyCapturedAsync( engine );
            }

            Equal( recoveries, catalog.Publication.RecoveryBatches );
            True( !engine.GetStatus( ).ReconciliationRequired );
            Equal( 0, (await SearchAsync( catalog, "innermarker" )).Count );
            Equal( 0, (await SearchAsync( catalog, "siblingmarker" )).Count );
            True( !Registered( inner ) && Registered( peer ) );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private enum RemovedTree { UnobservedParent, ReplacementFile, Hidden }

    private static async Task RemovedTreeInputsAsync( RemovedTree scenario )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "root" ) ).FullName;
            var database = Path.Combine( sandbox, "catalog.db" );
            var rejected = scenario == RemovedTree.Hidden;
            var options = BatchOptions( database, root, hidden: !rejected );
            var parent = Path.Combine( root, rejected ? ".hidden" : "parent.txt" );
            var child = Path.Combine( parent, "child" );
            if ( scenario != RemovedTree.UnobservedParent )
            {
                Directory.CreateDirectory( child );
                File.WriteAllText( Path.Combine( child, "old.txt" ), "oldsubtreemarker" );
            }

            await using SqliteCatalog catalog = new( options.Storage );
            IndexExclusionPolicy policy;
            var shared = Path.Combine( sandbox, "shared" );
            await using ( IndexCoordinator indexer = new( catalog, catalog, options ) )
            {
                await indexer.ReindexAsync( null, default );
                var engine = indexer.Incremental;
                policy = engine.Exclusions;
                IDirectoryWatchSink sink = engine;
                if ( scenario == RemovedTree.UnobservedParent )
                {
                    Directory.CreateDirectory( child );
                    policy.Inputs.Markers( child );
                    File.WriteAllText( shared, "rules" );
                    policy.Inputs.RegisterControlFile( shared, child );
                    policy.Inputs.RegisterControlFile( shared, root );
                    policy.Inputs.ReadText( shared );
                    engine.CompleteFullScan( engine.CaptureCheckpoint( ) );
                    True( policy.Inputs.ControlScopes( shared ).Contains( child ) );
                    True( !policy.Inputs.ObservedDirectory( parent ) && policy.Inputs.ObservedDirectory( child ) );
                }
                else
                {
                    True( policy.Inputs.ObservedDirectory( parent ), "Expected cache tag observation." );
                    Equal( rejected ? 0 : 1, (await SearchAsync( catalog, "oldsubtreemarker" )).Count );
                }

                Directory.Delete( parent, recursive: true );
                sink.OnChange( IncrementalEventKind.Delete, parent, null );
                if ( rejected )
                {
                    Equal( 0, engine.SnapshotPendingEvents( ).Count );
                    var visible = Path.Combine( root, "allowed.txt" );
                    File.WriteAllText( visible, "allowed" );
                    sink.OnChange( IncrementalEventKind.Upsert, visible, null );
                }
                else if ( scenario == RemovedTree.ReplacementFile )
                {
                    File.WriteAllText( parent, "replacementmarker" );
                    sink.OnChange( IncrementalEventKind.Upsert, parent, null );
                }

                await ApplyCapturedAsync( engine, scenario == RemovedTree.ReplacementFile ? 2 : 1 );
                await CheckSearchAsync( );
                CheckInputs( policy );
            }

            // Shutdown flushes throttled deltas. Replay before startup can repair missing trees.
            CheckReplay( );
            new IndexPolicyStateStore( database ).Write( policy, force: true );
            CheckReplay( );

            await using IndexCoordinator restarted = new( catalog, catalog, options );
            await restarted.StartAsync( default );
            var restored = restarted.Incremental;
            True( !restored.PolicyReconciliationRequired, restored.PolicyRestoreFailure ?? "" );
            CheckInputs( restored.Exclusions );
            await CheckSearchAsync( );

            void CheckInputs( IndexExclusionPolicy policy )
            {
                var stamps = policy.SnapshotInputs( out _ );
                True( stamps.Any( input => input.Path == root ) );
                if ( scenario == RemovedTree.UnobservedParent )
                {
                    Equal( root, policy.Inputs.ControlScopes( shared ).Single( ) );
                }
                True( !stamps.Any( input => IndexExclusionPolicy.IsWithin( input.Path, parent ) ), "Stale subtree observation." );
            }

            void CheckReplay( )
            {
                HashSet<string> inputs = new( StringComparer.Ordinal );
                foreach ( var line in File.ReadLines( database + ".index-policy" ).Skip( 1 ) )
                {
                    var fields = line.Split( '|' );
                    var path = System.Text.Encoding.UTF8.GetString( Convert.FromBase64String( fields[1] ) );
                    if ( fields[0] == "x" )
                    {
                        inputs.Remove( path );
                    }
                    else
                    {
                        inputs.Add( path );
                    }
                }

                True( inputs.Contains( root ) && !inputs.Any( path => IndexExclusionPolicy.IsWithin( path, parent ) ) );
            }

            async Task CheckSearchAsync( )
            {
                Equal( 0, (await SearchAsync( catalog, "oldsubtreemarker" )).Count );
                Equal( scenario == RemovedTree.ReplacementFile ? 1 : 0, (await SearchAsync( catalog, "replacementmarker" )).Count );
                Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
