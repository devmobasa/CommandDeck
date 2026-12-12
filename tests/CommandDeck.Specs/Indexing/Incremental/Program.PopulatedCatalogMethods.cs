namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task ForegroundCheckpointAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            var storage = new StorageOptions { DatabasePath = database };
            await using SqliteCatalog catalog = new( storage );
            await catalog.InitializeAsync( default );
            await using SqliteCatalog foreground = new( storage, privacy: new PrivacyOptions { StoreUsageHistory = true } );
            await foreground.InitializeAsync( default );
            await using var earlier = await foreground.OpenAsync( default );
            TaskCompletionSource committed = new( TaskCreationOptions.RunContinuationsAsynchronously );
            TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase == "commit-end" )
                {
                    committed.TrySetResult( );
                    release.Task.Wait( TimeSpan.FromSeconds( 15 ) );
                }
            };
            var publishing = Task.Run( async ( ) => await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                [new StagedPathChange( "/library", true, Items( ), ScanDirectory: true, Background: true, Recovery: true )], default ) );
            try
            {
                await committed.Task.WaitAsync( TimeSpan.FromSeconds( 10 ) );
                var before = new FileInfo( database ).Length;
                True( new FileInfo( database + "-wal" ).Length > 4_200_000 );
                var result = (await foreground.SearchAsync( QueryParser.Parse( "checkpointneedle" ), 1, default )).Single( );
                Equal( 2048L, (await foreground.GetStatsAsync( default )).FileCount );
                Equal( before, new FileInfo( database ).Length );
                await foreground.SetFavoriteAsync( result, true, default );
                Equal( before, new FileInfo( database ).Length );
                await foreground.UsageHistory.RecordInvocationAsync( result.Id, "open", null, default );
                Equal( before, new FileInfo( database ).Length );
                using var change = earlier.CreateCommand( );
                change.CommandText = "UPDATE usage SET use_count=use_count+1 WHERE stable_id=$id;";
                change.Parameters.AddWithValue( "$id", result.Id );
                Equal( 1, change.ExecuteNonQuery( ) );
                Equal( before, new FileInfo( database ).Length );
            }
            finally
            {
                release.TrySetResult( );
                await publishing;
            }

            True( catalog.Publication.CheckpointedFrames > 1000 );
            Equal( catalog.Publication.CheckpointFrames, catalog.Publication.CheckpointedFrames );
            await using SqliteCatalog restarted = new( storage );
            var saved = (await restarted.SearchAsync( QueryParser.Parse( "checkpointneedle" ), 1, default )).Single( );
            True( saved.IsFavorite );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        static async IAsyncEnumerable<IndexedItem> Items( )
        {
            var body = new string( 'a', 2500 );
            for ( var i = 0; i < 2048; i++ )
            {
                var file = $"/library/item{i}.txt";
                yield return new IndexedItem
                {
                    StableId = StableId.Create( ResultKinds.File, file ),
                    Kind = ResultKinds.File,
                    Title = Path.GetFileName( file ),
                    Path = file,
                    ProviderId = ProviderIds.Files,
                    SourceId = SourceIds.Files,
                    Body = i == 0 ? "checkpointneedle" : body
                };
            }

            await Task.CompletedTask;
        }
    }

    private static async Task PolicyDirectoryReplacementAsync( bool pause )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            string Make( string name ) => Directory.CreateDirectory( Path.Combine( sandbox, name ) ).FullName;
            var root = Make( "root" );
            var sibling = Make( "sibling" );
            var incoming = Make( "incoming" );
            var metadata = Make( "metadata" );
            var info = Make( "metadata/info" );
            var rules = Path.Combine( info, "exclude" );
            await File.WriteAllTextAsync( rules, "first.txt\n" );
            await File.WriteAllTextAsync( Path.Combine( incoming, ".git" ), $"gitdir: {metadata}\n" );
            await File.WriteAllTextAsync( Path.Combine( incoming, "first.txt" ), "firstexternalmarker" );
            await File.WriteAllTextAsync( Path.Combine( incoming, "second.txt" ), "secondexternalmarker" );
            await File.WriteAllTextAsync( Path.Combine( sibling, "untouched.txt" ), "otherscopemarker" );
            var options = CreateIndexOperationsOptions( sandbox, [root, sibling] );
            await using SqliteCatalog catalog = new( options.Storage );
            await using ( IndexCoordinator indexer = new( catalog, catalog, options ) )
            {
                await indexer.ReindexAsync( null, default );
                if ( pause )
                {
                    await indexer.PauseAsync( null, default );
                }

                Directory.Move( incoming, Path.Combine( root, "tree" ) );
                if ( pause )
                {
                    await indexer.ResumeAsync( null, default );
                }

                await ExpectAsync( false, true );
                for ( var i = 0; i < 2; i++ )
                {
                    var next = Make( "replacement" );
                    await File.WriteAllTextAsync( Path.Combine( next, "exclude" ), "second.txt\n" );
                    Directory.Move( info, Path.Combine( metadata, $"old{i}" ) );
                    Directory.Move( next, info );
                    await ExpectAsync( true, false );
                    await File.WriteAllTextAsync( rules, "first.txt\nsecond.txt\n" );
                    await ExpectAsync( false, false );
                    await File.WriteAllTextAsync( rules, "first.txt\n" );
                    await ExpectAsync( false, true );
                }

                Directory.Delete( info, true );
                await ExpectAsync( true, true );
                Make( "metadata/info" );
                await File.WriteAllTextAsync( rules, "second.txt\n" );
                await ExpectAsync( true, false );
            }

            await using IndexCoordinator restarted = new( catalog, catalog, options );
            await restarted.StartAsync( default );
            await File.WriteAllTextAsync( rules, "first.txt\n" );
            await ExpectAsync( false, true );

            async Task ExpectAsync( bool first, bool second )
            {
                True( await WaitUntilAsync( async ( ) =>
                    (await SearchAsync( catalog, "firstexternalmarker" )).Count == (first ? 1 : 0) &&
                    (await SearchAsync( catalog, "secondexternalmarker" )).Count == (second ? 1 : 0), TimeSpan.FromSeconds( 5 ) ),
                    $"external rule coverage first={first} second={second}" );
                Equal( 1, (await SearchAsync( catalog, "otherscopemarker" )).Count );
                Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
