namespace CommandDeck.Specs;

public static partial class Program
{
    // Rules that changed while stopped restore the rest of the snapshot and name
    // only the folders they govern. A change at the root, or a caller that
    // cannot rescan, still asks for a full scan.
    private static void PartialPolicyRestoreNamesOnlyChangedFolders( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "root" );
        var alpha = Path.Combine( root, "alpha" );
        var beta = Path.Combine( root, "beta" );
        foreach ( var repository in new[] { alpha, beta } )
        {
            Directory.CreateDirectory( Path.Combine( repository, IndexingConstants.GitDirectoryName ) );
            Directory.CreateDirectory( Path.Combine( repository, "build" ) );
            File.WriteAllText( Path.Combine( repository, RepositoryFileNames.GitIgnoreFileName ), "dist/\n" );
        }

        var gamma = Path.Combine( root, "gamma" );
        var deep = Directory.CreateDirectory( Path.Combine( gamma, "deep", "deeper" ) ).Parent!.FullName;
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        var database = options.Storage.DatabasePath;

        try
        {
            var policy = Fresh( );
            True( policy.ShouldObserve( Path.Combine( alpha, "build" ) ) );
            True( policy.ShouldObserve( Path.Combine( beta, "build" ) ) );
            True( policy.ShouldObserve( Path.Combine( deep, "deeper" ) ) );
            new IndexPolicyStateStore( database ).Write( policy, force: true );

            File.WriteAllText( Path.Combine( alpha, RepositoryFileNames.GitIgnoreFileName ), "build/\n" );

            IndexPolicyStateStore full = new( database );
            True( !full.TryRestoreCurrent( Fresh( ) ) );
            Equal( "input-changed", full.RestoreFailure );

            IndexPolicyStateStore partial = new( database );
            var restored = Fresh( );
            True( partial.TryRestoreCurrent( restored, allowRescans: true ) );
            True( partial.RestoreFailure is null );
            Equal( alpha, string.Join( ", ", partial.ChangedScopes ) );
            True( !restored.ShouldObserve( Path.Combine( alpha, "build" ) ) );
            True( restored.ShouldObserve( Path.Combine( beta, "build" ) ) );

            // The next save records the changed rule, so the following start is current.
            partial.Write( restored, force: true );
            IndexPolicyStateStore converged = new( database );
            True( converged.TryRestoreCurrent( Fresh( ), allowRescans: true ) );
            Equal( 0, converged.ChangedScopes.Length );

            // A project marker governs only what lies below its folder, even
            // directly inside the root.
            File.WriteAllText( Path.Combine( gamma, ProjectMarkerNames.PackageJson ), "{}" );
            IndexPolicyStateStore marker = new( database );
            var marked = Fresh( );
            True( marker.TryRestoreCurrent( marked, allowRescans: true ) );
            Equal( gamma, string.Join( ", ", marker.ChangedScopes ) );
            marker.Write( marked, force: true );

            // A cache tag hides the tagged folder itself, so its parent rescans.
            File.WriteAllText( Path.Combine( deep, IndexingConstants.CacheDirectoryTag ), "Signature: 8a477f597d28d172789f06886806bc55\n" );
            IndexPolicyStateStore tagged = new( database );
            var tag = Fresh( );
            True( tagged.TryRestoreCurrent( tag, allowRescans: true ) );
            Equal( gamma, string.Join( ", ", tagged.ChangedScopes ) );
            tagged.Write( tag, force: true );

            // A repository created at the root changes what the whole root indexes.
            Directory.CreateDirectory( Path.Combine( root, IndexingConstants.GitDirectoryName ) );
            IndexPolicyStateStore atRoot = new( database );
            True( !atRoot.TryRestoreCurrent( Fresh( ), allowRescans: true ) );
            Equal( "input-changed", atRoot.RestoreFailure );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        IndexExclusionPolicy Fresh( ) => new( options.Indexing, options.Privacy, database );
    }

    // A rule edited while CommandDeck was stopped rescans only its repository at
    // the next start: newly ignored files leave search without a full scan.
    private static async Task OfflineRuleChangeRescansOnlyItsFolderAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "home" );
        var alpha = Path.Combine( root, "alpha" );
        var beta = Path.Combine( root, "beta" );
        Directory.CreateDirectory( Path.Combine( alpha, "build" ) );
        Directory.CreateDirectory( beta );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        var ignore = Path.Combine( alpha, RepositoryFileNames.GitIgnoreFileName );

        try
        {
            Equal( 0, (await RunIgnoreGitAsync( alpha, ["init", "--quiet"], null )).ExitCode );
            Equal( 0, (await RunIgnoreGitAsync( beta, ["init", "--quiet"], null )).ExitCode );
            await File.WriteAllTextAsync( ignore, "dist/\n" );
            await File.WriteAllTextAsync( Path.Combine( alpha, "build", "output.txt" ), "offlinebuilt marker" );
            await File.WriteAllTextAsync( Path.Combine( beta, "notes.txt" ), "offlinenotes marker" );
            await using SqliteCatalog catalog = new( options.Storage );

            await using ( IndexCoordinator indexer = new( catalog, catalog, options ) )
            {
                await indexer.ReindexAsync( null, CancellationToken.None );
                await WaitForPolicyBatchAsync( indexer );
                Equal( 1, (await SearchAsync( catalog, "offlinebuilt marker" )).Count );
            }

            await File.WriteAllTextAsync( ignore, "build/\n" );

            await using ( IndexCoordinator restarted = new( catalog, catalog, options ) )
            {
                await restarted.StartAsync( CancellationToken.None );
                True( restarted.Incremental.PolicyRestoreFailure is null );
                Equal( 1, restarted.Incremental.PolicyRestoreRescans );

                True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "offlinebuilt marker" )).Count == 0, TimeSpan.FromSeconds( 5 ) ) );
                await WaitForPolicyBatchAsync( restarted );
                Equal( 1, (await SearchAsync( catalog, "offlinenotes marker" )).Count );
            }

            // The rescan recorded the new rule: the next start is current.
            await using ( IndexCoordinator again = new( catalog, catalog, options ) )
            {
                await again.StartAsync( CancellationToken.None );
                True( again.Incremental.PolicyRestoreFailure is null );
                Equal( 0, again.Incremental.PolicyRestoreRescans );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
