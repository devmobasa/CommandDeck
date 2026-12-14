using System.Collections.Concurrent;

namespace CommandDeck.Specs;

public static partial class Program
{
    // The running policy's inputs are read into the new one before the commit.
    // Those inside the newly excluded folder are dropped, and a rule file that
    // changed since the running policy read it rescans the folder it governs.
    private static async Task ExcludedFolderChangeIsPreparedBeforeItsCommitAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );

        try
        {
            var layout = await CreatePreparationLayoutAsync( sandbox );
            var options = CreateIncrementalIndexOptions( layout.Database, layout.Root );
            using FileIndexSource files = new( options.Indexing, options.Privacy, layout.Database, ExcludedFolderRules.Empty );
            await foreach ( var _ in files.ScanAsync( null, default ) )
            {
            }

            True( files.Exclusions.SnapshotInputs( out _ ).Any( input => ExcludedFolderPaths.IsSameOrDescendant( layout.Bulky, input.Path ) ) );
            await File.WriteAllTextAsync( layout.Rules, "first.txt\nsecond.txt\n" );

            await using IncrementalIndexEngine engine = new( options, files.Exclusions, static ( _, _ ) => ValueTask.FromResult( true ),
                static ( _, _, _ ) => ValueTask.FromResult( true ) );
            var after = ExcludedFolderRules.Create( null, [new ExcludedFolder { Id = "bulky", Path = layout.Bulky }] );
            using FileIndexSource next = new( options.Indexing, options.Privacy, layout.Database, after );
            var change = engine.PrepareExcludedFolders( next.Exclusions, ExcludedFolderRules.ChangedFolders( ExcludedFolderRules.Empty, after ), default );

            True( change is not null );
            True( change!.Excluded.Contains( layout.Bulky ) );
            Equal( 0, change.Admitted.Length );
            True( change.InputScopes.Contains( layout.Repository ) );

            var inputs = next.Exclusions.SnapshotInputs( out _ );
            True( !inputs.Any( input => ExcludedFolderPaths.IsSameOrDescendant( layout.Bulky, input.Path ) ) );
            True( inputs.Any( input => input.Path == Path.Combine( layout.Root, "other" ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    // A newly excluded folder drops its watches without walking its parent,
    // which for a folder directly in a home root would walk the whole home.
    private static async Task ExcludedFolderDropsItsWatchesWithoutAWalkAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );

        try
        {
            var layout = await CreatePreparationLayoutAsync( sandbox );
            var options = CreateIncrementalIndexOptions( layout.Database, layout.Root );
            RestoreInotifySystem system = new( );
            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, layout.Database ),
                static ( _, _ ) => ValueTask.FromResult( true ), static ( _, _, _ ) => ValueTask.FromResult( true ), inotify: system );
            await engine.StartAsync( default );
            True( await WaitUntilAsync( ( ) => Task.FromResult( !engine.GetStatus( ).ReconciliationRequired &&
                                                                engine.SnapshotWatchedDirectories( ).Contains( Path.Combine( layout.Bulky, "part-3" ) ) ),
                TimeSpan.FromSeconds( 5 ) ) );

            ConcurrentQueue<string> added = new( );
            system.AfterAdd = added.Enqueue;
            var after = ExcludedFolderRules.Create( null, [new ExcludedFolder { Id = "bulky", Path = layout.Bulky }] );
            var change = engine.PrepareExcludedFolders( new IndexExclusionPolicy( options.Indexing, options.Privacy, layout.Database, folders: after ),
                ExcludedFolderRules.ChangedFolders( ExcludedFolderRules.Empty, after ), default );
            True( change is not null );
            engine.ApplyExcludedFolders( change!, default );

            var watched = engine.SnapshotWatchedDirectories( );
            True( !watched.Any( path => ExcludedFolderPaths.IsSameOrDescendant( layout.Bulky, path ) ) );
            True( watched.Contains( Path.Combine( layout.Root, "other", "sibling-3" ) ) );
            True( !added.Any( path => ExcludedFolderPaths.IsSameOrDescendant( layout.Root, path ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    // A user folder at or above a root changes what the root's own watch may
    // see, so the change takes a full scan.
    private static async Task ExcludingAFolderAboveARootTakesAFullScanAsync( )
    {
        var root = CreateCliSpecRoot( );

        try
        {
            var outer = Directory.CreateDirectory( Path.Combine( root, "outer" ) ).FullName;
            var files = Directory.CreateDirectory( Path.Combine( outer, "files" ) ).FullName;
            await File.WriteAllTextAsync( Path.Combine( files, "coveredrow.txt" ), "coveredsignal" );
            var options = CreateIncrementalIndexOptions( Path.Combine( root, "catalog.db" ), files );

            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options, rootPreferences: catalog.LauncherPreferences );
            await catalog.InitializeAsync( default );
            await indexer.ReindexAsync( null, default );
            Equal( 1, (await SearchAsync( catalog, "coveredrow" )).Count );

            var added = await indexer.ManageExclusionsAsync( ProtocolOperations.IndexExclusionAdd, outer, null, default );
            await indexer.BackgroundReindex.WaitAsync( TimeSpan.FromSeconds( 10 ) );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "coveredrow" )).Count == 0, TimeSpan.FromSeconds( 10 ) ) );

            var id = added.Exclusions.Single( value => value.Source == "user" ).Id;
            await indexer.ManageExclusionsAsync( ProtocolOperations.IndexExclusionRemove, null, id, default );
            await indexer.BackgroundReindex.WaitAsync( TimeSpan.FromSeconds( 10 ) );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "coveredrow" )).Count == 1, TimeSpan.FromSeconds( 10 ) ) );
        }
        finally
        {
            Directory.Delete( root, true );
        }
    }

    // A change committed without a full scan request that then fails to apply
    // records the request, so a stop before the scan finishes still runs one.
    private static async Task FailedExcludedFolderChangeRecordsTheFullScanAsync( )
    {
        var root = CreateCliSpecRoot( );

        try
        {
            var files = Directory.CreateDirectory( Path.Combine( root, "files" ) ).FullName;
            var bulky = Directory.CreateDirectory( Path.Combine( files, "bulky" ) ).FullName;
            await File.WriteAllTextAsync( Path.Combine( bulky, "failedrow.txt" ), "failedsignal" );
            await File.WriteAllTextAsync( Path.Combine( files, "keptrow.txt" ), "keptsignal" );
            var database = Path.Combine( root, "catalog.db" );
            var options = CreateIncrementalIndexOptions( database, files );

            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options, rootPreferences: catalog.LauncherPreferences );
            await catalog.InitializeAsync( default );
            await indexer.ReindexAsync( null, default );
            True( !await catalog.RequiresReindexAsync( default ) );

            // The policy snapshot cannot be written, so the change fails after its commit.
            var snapshot = database + ".index-policy";
            File.Delete( snapshot );
            Directory.CreateDirectory( snapshot );

            await indexer.ManageExclusionsAsync( ProtocolOperations.IndexExclusionAdd, bulky, null, default );
            True( await catalog.RequiresReindexAsync( default ) );

            Directory.Delete( snapshot );
            True( await WaitUntilAsync( async ( ) => !await catalog.RequiresReindexAsync( default ), TimeSpan.FromSeconds( 15 ) ) );
            Equal( 0, (await SearchAsync( catalog, "failedsignal" )).Count );
            Equal( 1, (await SearchAsync( catalog, "keptsignal" )).Count );
        }
        finally
        {
            Directory.Delete( root, true );
        }
    }

    private static async Task<PreparationLayout> CreatePreparationLayoutAsync( string sandbox )
    {
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
        var bulky = Path.Combine( root, "bulky" );
        for ( var index = 0; index < 6; index++ )
        {
            Directory.CreateDirectory( Path.Combine( bulky, $"part-{index}", ".git" ) );
            await File.WriteAllTextAsync( Path.Combine( bulky, $"part-{index}", ".gitignore" ), "hidden.txt\n" );
        }

        var repository = Directory.CreateDirectory( Path.Combine( root, "repo" ) ).FullName;
        Directory.CreateDirectory( Path.Combine( repository, ".git" ) );
        var rules = Path.Combine( repository, ".gitignore" );
        await File.WriteAllTextAsync( rules, "first.txt\n" );

        for ( var index = 0; index < 8; index++ )
        {
            Directory.CreateDirectory( Path.Combine( root, "other", $"sibling-{index}" ) );
        }

        return new PreparationLayout( root, bulky, repository, rules, Path.Combine( sandbox, "catalog.db" ) );
    }

    private sealed record PreparationLayout( string Root, string Bulky, string Repository, string Rules, string Database );
}
