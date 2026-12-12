using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task PublicationVisibilityAsync( bool homeOnly )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var home = PathExpansion.Expand( "~" );
        var scope = Path.Combine( home, "incoming" );
        try
        {
            await using var catalog = Create( "live" );
            await using var reference = Create( "reference" );
            foreach ( var target in new[] { catalog, reference } )
            {
                await target.ReplaceAllAsync( Base( ), null, default );
                var options = await target.GetPreferencesAsync( default );
                await target.ReplacePreferencesAsync( new LauncherPreferences { Sources = options.Sources, SearchHomeOnly = homeOnly }, default );
                var path = Path.Combine( home, "base", "note0.txt" );
                await (( IStagedPathChangeStore ) target).ReplacePathsAsync(
                    [new StagedPathChange( path, false, Single( Item( path, "amber amber amber violet" ) ) )], default );
                await using var connection = await target.OpenAsync( default );
                using var state = connection.CreateCommand( );
                state.CommandText = "SELECT count(*) FROM catalog_items WHERE rowid<>fts_rowid;";
                True( ( long ) state.ExecuteScalar( )! > 0 );
                state.CommandText = """
                    INSERT INTO hidden_items(stable_id,title_snapshot,source_id,hidden_unix_ms)
                    SELECT stable_id,title,source_id,1 FROM catalog_items WHERE title='note5.txt';
                    """;
                state.ExecuteNonQuery( );
                var saved = (await SearchAsync( target, "note0" ))[0];
                await target.SetFavoriteAsync( saved, true, default );
                await target.SetAliasAsync( saved, "marknote", default );
            }

            var before = await ResultsAsync( reference );
            await (( IStagedPathChangeStore ) reference).ReplacePathsAsync(
                [new StagedPathChange( scope, true, Incoming( ) )], default );
            var after = await ResultsAsync( reference );
            True( before != after );
            Equal( before, await ResultsAsync( catalog ) );

            using var observer = await catalog.OpenAsync( default );
            using var old = observer.BeginTransaction( deferred: true );
            using var read = observer.CreateCommand( );
            read.Transaction = old;
            read.CommandText = "SELECT count(*) FROM catalog_fts;";
            Equal( 35L, ( long ) read.ExecuteScalar( )! );
            List<string> observed = [];
            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase is "stage-end" or "insert-items" or "rows-ready" or "commit-end" or "checkpoint-end" )
                {
                    var expected = phase is "commit-end" or "checkpoint-end" ? after : before;
                    Equal( expected, ResultsAsync( catalog ).GetAwaiter( ).GetResult( ) );
                    observed.Add( phase );
                }
            };
            await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                [new StagedPathChange( scope, true, Incoming( ), ScanDirectory: true, Background: true, Recovery: true )], default );
            Equal( 35L, ( long ) read.ExecuteScalar( )! );
            old.Rollback( );
            Equal( 5, observed.Count );
            Equal( after, await ResultsAsync( catalog ) );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( catalog.DatabasePath ) );
            catalog.PublicationObserver = null;
            await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                [new StagedPathChange( scope, true, AsyncEnumerable.Empty<IndexedItem>( ), Background: true, Recovery: true )], default );
            Equal( before, await ResultsAsync( catalog ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        SqliteCatalog Create( string name ) => new( new StorageOptions { DatabasePath = Path.Combine( sandbox, name + ".db" ) } );

        static async Task<string> ResultsAsync( SqliteCatalog target )
        {
            List<string> rows = [];
            foreach ( var q in new[] { "amber violet", "amber", "violet", "no", "not", "note", "title:note", "path:incoming", "-violet amber", "unrelated" } )
            {
                var results = await target.SearchSourcesAsync( QueryParser.Parse( q ), [SourceIds.Files], 8, default );
                rows.Add( q );
                rows.AddRange( results.Select( static result => $"{result.Id}:{result.Score:R}:{result.IsFavorite}:{string.Join( ',', result.Aliases )}" ) );
            }
            return string.Join( '|', rows );
        }

        static IndexedItem Item( string path, string body ) => new( )
        {
            StableId = StableId.Create( ResultKinds.File, path ),
            Title = Path.GetFileName( path ),
            Kind = ResultKinds.File,
            ProviderId = ProviderIds.Files,
            SourceId = SourceIds.Files,
            Path = path,
            Body = body
        };

        static async IAsyncEnumerable<IndexedItem> Single( IndexedItem item )
        {
            yield return item;
            await Task.CompletedTask;
        }

        async IAsyncEnumerable<IndexedItem> Base( )
        {
            for ( var i = 0; i < 35; i++ )
            {
                yield return Item( Path.Combine( i == 34 ? "/outside" : home, "base", $"note{i}.txt" ),
                    i switch { 1 => "amber violet violet violet", 2 => "violet", _ => "unrelated" } );
            }
            await Task.CompletedTask;
        }

        async IAsyncEnumerable<IndexedItem> Incoming( )
        {
            for ( var i = 0; i < 20; i++ )
            {
                yield return Item( Path.Combine( scope, $"entry{i}.txt" ), "amber " + new string( 'z', 220000 ) );
            }
            await Task.CompletedTask;
        }
    }
}
