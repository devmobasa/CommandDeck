namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task MixedVersionReplayAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var options = new StorageOptions { DatabasePath = Path.Combine( sandbox, "catalog.db" ) };
        try
        {
            await using var catalog = new SqliteCatalog( options, privacy: new PrivacyOptions { StoreUsageHistory = true } );
            IStagedPathChangeStore store = catalog;
            await store.ReplacePathsAsync( [new StagedPathChange( "/moving", true, Items( false ) )], default );
            var saved = (await SearchAsync( catalog, "originalmarker" ))[0];
            await catalog.SetFavoriteAsync( saved, true, default );
            await catalog.SetAliasAsync( saved, "retained", default );
            await catalog.UsageHistory.RecordInvocationAsync( saved.Id, "open", null, default );

            using var interrupted = new CancellationTokenSource( );
            await ThrowsAsync<OperationCanceledException>( async ( ) => await ApplyAsync( interrupted ) );
            Equal( 1, (await SearchAsync( catalog, "originalmarker" )).Count );
            Equal( 1, (await SearchAsync( catalog, "removedmarker" )).Count );
            Equal( 0, (await SearchAsync( catalog, "replacementmarker" )).Count );
            Equal( 1, (await SearchAsync( catalog, "unrelatedmarker" )).Count );
            await ApplyAsync( null );

            await using var reopened = new SqliteCatalog( options );
            var updated = (await SearchAsync( reopened, "replacementmarker" )).Single( );
            Equal( saved.Id, updated.Id );
            True( updated.IsFavorite && updated.Aliases.Contains( "retained" ) );
            Equal( 1, (await SearchAsync( reopened, "unrelatedmarker" )).Count );
            Equal( 1, (await SearchAsync( reopened, "nestedmarker" )).Count );
            Equal( 0, (await SearchAsync( reopened, "removedmarker" )).Count );
            Equal( 0, (await SearchAsync( reopened, "originalmarker" )).Count );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.DatabasePath ) );
            await using var connection = await reopened.OpenAsync( default );
            using var query = connection.CreateCommand( );
            query.CommandText = "SELECT use_count FROM usage WHERE stable_id=$id;";
            query.Parameters.AddWithValue( "$id", saved.Id );
            Equal( 1L, ( long ) query.ExecuteScalar( )! );

            ValueTask<long> ApplyAsync( CancellationTokenSource? cancel ) => store.ReplacePathsAsync( [
                new StagedPathChange( "/moving", true, Items( true, cancel ), ScanDirectory: true, Background: true, Recovery: true ),
                new StagedPathChange( "/moving/nested", true, One( "/moving/nested/new.txt", "nestedmarker" ) )
            ], cancel?.Token ?? default );

            async IAsyncEnumerable<IndexedItem> Items( bool replacement, CancellationTokenSource? cancel = null )
            {
                yield return FileItem( "/moving/same.txt", replacement ? "replacementmarker" : "originalmarker" );
                yield return FileItem( "/moving/nested/old.txt", "removedmarker" );
                if ( !replacement )
                {
                    yield return FileItem( "/moving/obsolete.txt", "obsolete" );
                    yield break;
                }

                var payload = new string( 'z', 65000 );
                for ( var i = 0; i < 80; i++ )
                {
                    yield return FileItem( $"/moving/added{i}.txt", payload );
                    if ( i == 70 )
                    {
                        // Cross a private batch boundary first. This insert
                        // must survive both cancellation and path replacement.
                        await store.ReplacePathsAsync( [new StagedPathChange( "/elsewhere", true, One( "/elsewhere/side.txt", "unrelatedmarker" ) )], default );
                        cancel?.Cancel( );
                    }
                }
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        static async IAsyncEnumerable<IndexedItem> One( string path, string body )
        {
            yield return FileItem( path, body );
            await Task.CompletedTask;
        }

        static IndexedItem FileItem( string path, string body ) => new( )
        {
            StableId = StableId.Create( ResultKinds.File, path ),
            Title = Path.GetFileName( path ),
            Kind = ResultKinds.File,
            ProviderId = ProviderIds.Files,
            SourceId = SourceIds.Files,
            Path = path,
            Body = body
        };
    }
}
