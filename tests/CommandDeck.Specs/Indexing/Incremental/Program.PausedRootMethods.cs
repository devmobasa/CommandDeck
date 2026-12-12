namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task PausedDirectoryMoveRestoresDeepWatchesAsync( )
    {
        if ( !OperatingSystem.IsLinux( ) )
        {
            return;
        }

        foreach ( var all in new[] { false, true } )
        {
            var sandbox = CreateIncrementalSpecRoot( );
            try
            {
                var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
                var incoming = Path.Combine( sandbox, "incoming" );
                var tree = Path.Combine( root, "tree" );
                var deep = Path.Combine( tree, "deep" );
                Directory.CreateDirectory( Path.Combine( incoming, "deep" ) );
                await File.WriteAllTextAsync( Path.Combine( incoming, "deep", "before.txt" ), "premovemarker" );
                var options = CreateIndexOperationsOptions( sandbox, [root] );
                await using SqliteCatalog catalog = new( options.Storage );
                await using IndexCoordinator indexer = new( catalog, catalog, options );
                await indexer.StartAsync( default );
                await indexer.ReindexAsync( null, default );
                var id = all ? null : (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).Id;
                await indexer.PauseAsync( id, default );
                Directory.Move( incoming, tree );
                True( await WaitUntilAsync( async ( ) => (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).PendingEventCount > 0,
                    TimeSpan.FromSeconds( 5 ) ) );
                await indexer.ResumeAsync( id, default );
                Equal( 1, (await SearchAsync( catalog, "premovemarker" )).Count );
                True( indexer.SnapshotWatchedDirectories( ).Contains( deep ), "resumed tree is missing the deep watch" );
                var path = Path.Combine( deep, "after.txt" );
                await File.WriteAllTextAsync( path, "postmovemarker" );
                await ExpectAsync( "postmovemarker", 1 );
                await File.WriteAllTextAsync( path, "updateddeepmarker" );
                await ExpectAsync( "updateddeepmarker", 1 );
                var renamed = Path.Combine( deep, "renameddeepmarker.txt" );
                File.Move( path, renamed );
                await ExpectAsync( "renameddeepmarker", 1 );
                File.Delete( renamed );
                await ExpectAsync( "updateddeepmarker", 0 );
                Equal( 0L, (await indexer.GetIncrementalStatusAsync( default )).Activity.LostSignals );

                async Task ExpectAsync( string term, int count ) =>
                    True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, term )).Count == count, TimeSpan.FromSeconds( 5 ) ), term );
            }
            finally
            {
                DeleteIncrementalSpecRoot( sandbox );
            }
        }
    }

    private static async Task PausedStormBoundsDurableStateWritesAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            var options = CreateIndexOperationsOptions( sandbox, [root] );
            var database = options.Storage.DatabasePath;
            var path = Path.Combine( root, "changed.txt" );
            await File.WriteAllTextAsync( path, "sample" );

            IncrementalIndexEngine Create( ) => new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                ( _, _ ) => ValueTask.FromResult( true ), ( _, _, _ ) => ValueTask.FromResult( true ) );

            await using var engine = Create( );
            engine.Pause( null );
            var store = engine.RootStateStore;
            var initial = store.Replacements;
            IDirectoryWatchSink sink = engine;
            sink.OnChange( IncrementalEventKind.Upsert, path, null );
            // Reopen just the persisted state, without a clean shutdown.
            await using ( var restarted = Create( ) )
            {
                var restored = restarted.GetStatus( ).Roots.Single( );
                True( restored.Paused && restored.PendingEventCount > 0 );
            }

            for ( var i = 1; i < 50_000; i++ )
            {
                sink.OnChange( IncrementalEventKind.Upsert, path, null );
            }

            Equal( 50_000L, engine.GetStatus( ).Roots.Single( ).PendingEventCount );
            Equal( initial + 1, store.FileFlushes );
            Equal( initial + 1, store.Replacements );
            Equal( initial + 1, store.DirectoryFlushes );
            sink.OnOverflow( root );
            engine.BeginResume( null );
            engine.FinishResume( null, [] );
            var state = store.Read( ).Values.Single( );
            True( state.Paused && state.PendingEventCount >= 50_000 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task InterruptedResumePreservesDirtyRootAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            var incoming = Path.Combine( sandbox, "incoming" );
            Directory.CreateDirectory( Path.Combine( incoming, "deep" ) );
            var database = Path.Combine( sandbox, "catalog.db" );
            var options = CreateIncrementalIndexOptions( database, root );
            RestoreInotifySystem system = new( );
            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                static ( _, _ ) => ValueTask.FromResult( true ), static ( _, _, _ ) => ValueTask.FromResult( true ), inotify: system );
            await engine.StartAsync( default );
            True( await WaitUntilAsync( ( ) => Task.FromResult( !engine.GetStatus( ).ReconciliationRequired ), TimeSpan.FromSeconds( 5 ) ) );
            engine.Pause( null );
            var moved = Path.Combine( root, "moved" );
            Directory.Move( incoming, moved );
            True( await WaitUntilAsync( ( ) => Task.FromResult( engine.GetStatus( ).Roots.Single( ).PendingEventCount > 0 ), TimeSpan.FromSeconds( 5 ) ) );
            engine.ReportWatcherOverflow( root );
            using CancellationTokenSource cancellation = new( );
            system.AfterAdd = path =>
            {
                if ( path == moved )
                {
                    cancellation.Cancel( );
                }
            };
            engine.BeginResume( null );
            await ThrowsAsync<OperationCanceledException>( ( ) => Task.Run( ( ) => engine.RefreshResumeCoverage( root, cancellation.Token ) ) );
            engine.FinishResume( null, [] );
            var state = engine.RootStateStore.Read( ).Values.Single( );
            True( state.Paused && state.PendingEventCount > 0 );
            system.AfterAdd = null;
            engine.BeginResume( null );
            engine.RefreshResumeCoverage( root, default );
            engine.FinishResume( null, [root] );
            True( engine.SnapshotWatchedDirectories( ).Contains( Path.Combine( moved, "deep" ) ) );
            True( !engine.GetStatus( ).Roots.Single( ).Paused );
            Equal( 1L, engine.GetStatus( ).Activity.LostSignals );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task PausedRuleChangeRestoresCoverageAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            Directory.CreateDirectory( Path.Combine( root, ".git", "info" ) );
            var ignore = Path.Combine( root, ".gitignore" );
            await File.WriteAllTextAsync( ignore, "excluded/\n" );
            var deep = Directory.CreateDirectory( Path.Combine( root, "excluded", "deep" ) ).FullName;
            var nested = Directory.CreateDirectory( Path.Combine( root, "nested" ) ).FullName;
            var options = CreateIndexOperationsOptions( sandbox, [root, nested] );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            var id = (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( entry => entry.Path == root ).Id;
            True( !indexer.SnapshotWatchedDirectories( ).Contains( deep ) );
            await indexer.PauseAsync( id, default );
            await File.WriteAllTextAsync( ignore, "# include everything\n" );
            await File.WriteAllTextAsync( Path.Combine( nested, "nested.txt" ), "activechildmarker" );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "activechildmarker" )).Count == 1, TimeSpan.FromSeconds( 5 ) ) );
            await indexer.ResumeAsync( id, default );
            True( indexer.SnapshotWatchedDirectories( ).Contains( deep ) );
            Equal( 1, indexer.SnapshotWatchedDirectories( ).Count( path => path == nested ) );
            await File.WriteAllTextAsync( Path.Combine( deep, "new.txt" ), "admitteddeepmarker" );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "admitteddeepmarker" )).Count == 1, TimeSpan.FromSeconds( 5 ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
