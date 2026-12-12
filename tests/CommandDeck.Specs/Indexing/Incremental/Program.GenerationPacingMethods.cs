namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task GenerationPacingAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "documents" ) ).FullName;
        var options = CreateIncrementalIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        using var stop = new CancellationTokenSource( TimeSpan.FromSeconds( 30 ) );
        var token = stop.Token;
        try
        {
            await File.WriteAllTextAsync( Path.Combine( root, "present.txt" ), "generationbeforestartup", token );
            await using ( SqliteCatalog first = new( options.Storage ) )
            await using ( IndexCoordinator indexer = new( first, first, options, rootPreferences: first.LauncherPreferences ) )
            {
                await first.InitializeAsync( token );
                await indexer.StartAsync( token );
                await indexer.WaitForBackgroundReindexAsync( token );
                Equal( 1L, first.Publication.Generations );
                Equal( "automatic", first.Publication.LastGenerationKind );
                Equal( 1, (await SearchAsync( first, "generationbeforestartup" )).Count );
                True( first.Publication.GenerationStageBytes > 0 && first.Publication.GenerationWalPages > 0 );
            }

            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator restarted = new( catalog, catalog, options, rootPreferences: catalog.LauncherPreferences );
            await catalog.InitializeAsync( token );
            await restarted.StartAsync( token );
            await restarted.WaitForBackgroundReindexAsync( token );
            Equal( 0L, catalog.Publication.Generations );
            await restarted.ReindexAsync( null, token );
            Equal( "manual", catalog.Publication.LastGenerationKind );
            Equal( 1L, catalog.Publication.Generations );
            Equal( 1, (await SearchAsync( catalog, "generationbeforestartup" )).Count );
            var extra = Directory.CreateDirectory( Path.Combine( sandbox, "added" ) ).FullName;
            await File.WriteAllTextAsync( Path.Combine( extra, "added.txt" ), "generationrootaddition", token );
            await restarted.ManageRootsAsync( ProtocolOperations.IndexAdd, extra, null, null, token );
            await restarted.WaitForBackgroundReindexAsync( token );
            Equal( "automatic", catalog.Publication.LastGenerationKind );
            Equal( 2L, catalog.Publication.Generations );
            Equal( 1, (await SearchAsync( catalog, "generationrootaddition" )).Count );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );

            var acquired = false;
            catalog.PublicationObserver = ( phase, _, _ ) => acquired |= phase == "generation-writer";
            await ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>( async ( ) =>
                await catalog.ReplaceAllAsync( Duplicates( ), null, token ) );
            True( !acquired );
            Equal( 2L, catalog.Publication.Generations );
            Equal( 1, (await SearchAsync( catalog, "generationrootaddition" )).Count );

            static async IAsyncEnumerable<IndexedItem> Duplicates( )
            {
                yield return Item( "file:duplicate", "First" );
                yield return Item( "file:duplicate", "Last" );
                await Task.CompletedTask;
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task OversizedStageAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        const int boundary = 4_000_000;
        var storage = new StorageOptions { DatabasePath = Path.Combine( sandbox, "catalog.db" ) };
        var body = new string( 'z', boundary + 1 );
        try
        {
            static IndexedItem MakeItem( int index, string content, string? path = null ) => new( )
            {
                StableId = $"file:oversized{index}",
                Kind = ResultKinds.File,
                SourceId = SourceIds.Files,
                ProviderId = ProviderIds.Files,
                Title = "oversized.txt",
                Path = path ?? $"/oversized/test{index}.txt",
                Body = content
            };
            var item = MakeItem( 0, body );
            var threshold = MakeItem( 0, body[..(boundary - 1024)] );
            Equal( ( long ) boundary, SqliteCatalog.StageEstimate( threshold, true ) );
            True( SqliteCatalog.StageEstimate( MakeItem( 0, threshold.Body!, "/oversized/" + new string( '界', 700 ) ), true ) > boundary + 3000 );
            True( SqliteCatalog.StageEstimate( item, true ) > boundary );
            True( SqliteCatalog.StageEstimate( item, false ) < boundary );
            await using SqliteCatalog catalog = new( storage );
            using var timeout = new CancellationTokenSource( TimeSpan.FromSeconds( 40 ) );
            await catalog.ReplaceAllAsync( Items( ), null, timeout.Token );
            var publication = catalog.Publication;
            Equal( 9L, publication.GenerationItems );
            True( publication.GenerationStageBytes > 9L * boundary );
            True( publication.GenerationStageWrittenBytes > 0 );
            True( publication.GenerationPacingMilliseconds > 0 && publication.GenerationCheckpointBytes > 0 );
            Equal( 0L, publication.StagedItems );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( storage.DatabasePath ) );
            await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                [new StagedPathChange( "/oversized", true, Items( 0 ), Background: true, Recovery: true )], timeout.Token );
            Equal( 9L, catalog.Publication.Removed );
            Equal( 0L, catalog.Publication.StagedItems );
            True( catalog.Publication.EstimatedWalBytes > 9L * boundary );
            Equal( 0L, (await catalog.GetStatsAsync( timeout.Token )).FileCount );

            async IAsyncEnumerable<IndexedItem> Items( int count = 9 )
            {
                for ( var i = 0; i < count; i++ )
                {
                    yield return MakeItem( i, body );
                }

                await Task.CompletedTask;
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
