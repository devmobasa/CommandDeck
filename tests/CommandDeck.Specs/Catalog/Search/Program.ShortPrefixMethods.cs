using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task ShortPrefixIncludesFrequentMatchesAsync( )
    {
        var database = SpecTemporaryFiles.PathFor( $"commanddeck-prefix-recall-{Guid.NewGuid( ):N}.db" );
        try
        {
            StorageOptions storage = new( ) { DatabasePath = database };
            await using SqliteCatalog catalog = new( storage );
            await catalog.InitializeAsync( default );
            await using var connection = await catalog.OpenAsync( default );
            await using var seed = connection.CreateCommand( );
            seed.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<49999)
                INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id, path)
                SELECT 'item:'||i, 'file',
                    CASE WHEN i<=600 THEN 'CoDuplicate' WHEN i<2000 THEN 'CoName'||i
                         WHEN i=2000 THEN 'CoZFavorite' WHEN i=2001 THEN 'CoZUsed'
                         WHEN i=2002 THEN 'CoZHidden' WHEN i=2003 THEN 'CoZExcluded'
                         WHEN i=2004 THEN 'Co' ELSE 'Other'||i END,
                    'files', CASE WHEN i>49487 THEN 'small' ELSE 'files' END, '/docs/'||i FROM n;
                UPDATE catalog_items SET title_in_search=0 WHERE stable_id='item:2003';
                UPDATE catalog_items SET title='Coffee' WHERE stable_id='item:49999';
                INSERT INTO catalog_fts(stable_id,kind,source_id,title) SELECT stable_id,kind,source_id,title FROM catalog_items;
                INSERT INTO favorites VALUES('item:2000',1,'CoZFavorite','files',NULL,1,1);
                INSERT INTO hidden_items(stable_id,title_snapshot,source_id,hidden_unix_ms) VALUES('item:2002','CoZHidden','files',1);
                INSERT INTO usage VALUES('item:2001',200,$now),('item:2002',300,$now),('item:2003',400,$now);
                """;
            seed.Parameters.AddWithValue( "$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds( ) );
            await seed.ExecuteNonQueryAsync( );

            var query = QueryParser.Parse( "co" );
            await ProbeAsync( "49999/512" );
            seed.CommandText = """
                INSERT INTO catalog_items(stable_id,kind,title,provider_id,source_id) VALUES('extra','file','Other','files','files');
                INSERT INTO catalog_fts(stable_id,kind,source_id,title) VALUES('extra','file','files','Other');
                """;
            await seed.ExecuteNonQueryAsync( );
            await ProbeAsync( "50000/512" );
            seed.CommandText = """
                UPDATE catalog_items SET source_id='small' WHERE stable_id='extra';
                UPDATE catalog_fts SET source_id='small' WHERE stable_id='extra';
                """;
            await seed.ExecuteNonQueryAsync( );
            var ids = await ProbeAsync( "50000/513" );
            True( ids.Contains( "item:2000" ), "favorite missed the candidate cutoff" );
            True( ids.Contains( "item:2001" ), "recently used file missed the candidate cutoff" );
            True( ids.Contains( "item:2004" ), "exact title missing" );
            True( !ids.Contains( "item:2002" ) && !ids.Contains( "item:2003" ) );
            Equal( 10, ids.Count );
            var duplicates = await catalog.SearchSourcesAsync( QueryParser.Parse( "coduplicate" ), [SourceIds.Files], 10, default );
            Equal( 10, duplicates.DistinctBy( static item => item.Id ).Count( ) );

            await using SqliteCatalog privateCatalog = new( storage, privacy: new PrivacyOptions { StoreUsageHistory = false } );
            var results = await privateCatalog.SearchSourcesAsync( query, [SourceIds.Files], 10, default );
            True( !results.Any( static item => item.Id == "item:2001" ) );
            True( results.Any( static item => item.Id == "item:2000" ) );
            True( results.Select( static item => item.Title ).Distinct( StringComparer.OrdinalIgnoreCase ).Count( ) >= 9 );

            async Task<HashSet<string>> ProbeAsync( string sizes )
            {
                var started = Stopwatch.GetTimestamp( );
                var matches = await catalog.SearchSourcesAsync( query, [SourceIds.Files], 10, default );
                var elapsed = Stopwatch.GetElapsedTime( started );
                started = Stopwatch.GetTimestamp( );
                var small = await catalog.SearchSourcesAsync( query, ["small"], 1, default );
                var smallTime = Stopwatch.GetElapsedTime( started );
                Equal( "item:49999", small.Single( ).Id );
                var found = matches.Select( static item => item.Id ).ToHashSet( StringComparer.Ordinal );
                var recall = found.Count( static id => id is "item:2000" or "item:2001" or "item:2004" );
                Console.WriteLine( $"prefix {sizes} recall@10={recall}/3 files={elapsed.TotalMilliseconds:F2}ms small={smallTime.TotalMilliseconds:F2}ms" );

                return found;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools( );
            DeleteDatabase( database );
        }
    }
}
