namespace CommandDeck.Specs;

public static partial class Program
{
    private static void PolicySnapshotPrunesWorktrees( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "root" ) ).FullName;
        var options = CreateIncrementalIndexOptions( database, root );
        IndexExclusionPolicy Fresh( ) => new( options.Indexing, options.Privacy, database );

        try
        {
            var policy = Fresh( );
            for ( var i = 0; i < 1000; i++ )
            {
                policy.Inputs.Markers( Directory.CreateDirectory( Path.Combine( root, $"stable{i}" ) ).FullName );
            }

            var shared = Path.Combine( sandbox, "shared" );
            File.WriteAllText( shared, "rules" );
            policy.Inputs.RegisterControlFile( shared, root );
            policy.Inputs.ReadText( shared );
            var baseline = policy.InputCount;
            IndexPolicyStateStore store = new( database );
            store.Write( policy );
            var initial = store.BytesWritten;
            var tree = Path.Combine( root, "worktree" );
            for ( var i = 0; i < 5; i++ )
            {
                Directory.CreateDirectory( tree );
                File.WriteAllText( Path.Combine( tree, "package.json" ), "{}" );
                policy.Inputs.Markers( tree );
                policy.Inputs.RegisterControlFile( shared, tree );
                store.Write( policy, force: true );
                Directory.Delete( tree, recursive: true );
                if ( i == 4 )
                {
                    break;
                }

                policy.PruneInputs( [tree], [], CancellationToken.None );
                Equal( baseline, policy.InputCount );
                Equal( root, policy.Inputs.ControlScopes( shared ).Single( ) );
                store.Write( policy );
                store.Flush( policy );
            }

            True( store.BytesWritten - initial < initial / 10 );
            var repaired = Fresh( );
            True( new IndexPolicyStateStore( database ).TryRestoreCurrent( repaired ) );
            Equal( baseline, repaired.InputCount );
            Equal( root, repaired.Inputs.ControlScopes( shared ).Single( ) );
            True( new IndexPolicyStateStore( database ).TryRestoreCurrent( Fresh( ) ) );
            File.WriteAllText( Path.Combine( root, "stable2", "package.json" ), "{}" );
            True( !new IndexPolicyStateStore( database ).TryRestoreCurrent( Fresh( ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task ScratchTeardownAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "root" ) ).FullName;
        var options = CreateIncrementalIndexOptions( database, root );
        options.Indexing.Roots[0] = options.Indexing.Roots[0] with { IncludeHidden = true, RespectGitIgnore = true };
        try
        {
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, CancellationToken.None );
            var baseline = (await indexer.GetIncrementalStatusAsync( CancellationToken.None )).Activity.PolicyInputs;

            foreach ( var markerFirst in new[] { true, false } )
            {
                var repo = Path.Combine( root, "project" );
                Directory.CreateDirectory( Path.Combine( repo, ".git" ) );
                var rules = Path.Combine( repo, ".gitignore" );
                File.WriteAllText( rules, ".local/\n" );
                var scratch = Directory.CreateDirectory( Path.Combine( repo, ".local", "tmp", "build" ) ).FullName;
                File.WriteAllText( Path.Combine( scratch, "note.txt" ), "scratchmarker" );
                File.WriteAllText( Path.Combine( repo, "main.txt" ), "sourcemarker" );
                True( await WaitForCatalogResultAsync( catalog, "sourcemarker", static _ => true, TimeSpan.FromSeconds( 5 ) ) );
                Equal( 0, (await SearchAsync( catalog, "scratchmarker" )).Count );

                if ( markerFirst )
                {
                    File.Delete( rules );
                    True( await WaitForCatalogResultAsync( catalog, "scratchmarker", static _ => true, TimeSpan.FromSeconds( 5 ) ) );
                    Directory.Delete( Path.Combine( repo, ".git" ) );
                }
                else
                {
                    Directory.Delete( scratch, recursive: true );
                    File.Delete( rules );
                }

                Directory.Delete( repo, recursive: true );
                True( await WaitUntilAsync( async ( ) =>
                {
                    var status = await indexer.GetIncrementalStatusAsync( CancellationToken.None );

                    return status.PendingEventCount == 0 && status.Activity.PolicyInputs <= baseline + 1 &&
                           (await SearchAsync( catalog, "sourcemarker" )).Count == 0;
                }, TimeSpan.FromSeconds( 5 ) ) );
                Equal( 0, (await SearchAsync( catalog, "scratchmarker" )).Count );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
