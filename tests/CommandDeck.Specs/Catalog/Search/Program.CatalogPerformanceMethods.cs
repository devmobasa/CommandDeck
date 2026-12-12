using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task CatalogCountsFollowPublicationAsync( )
    {
        var database = SpecTemporaryFiles.PathFor( $"commanddeck-counts-{Guid.NewGuid( ):N}.db" );
        try
        {
            await using SqliteCatalog catalog = new( new StorageOptions { DatabasePath = database } );
            await catalog.InitializeAsync( default );
            await using var connection = await catalog.OpenAsync( default );
            await using var change = connection.CreateCommand( );
            change.CommandText = """
                                 DROP TRIGGER catalog_counts_insert;
                                 DROP TRIGGER catalog_counts_delete;
                                 DROP TRIGGER catalog_counts_update;
                                 DROP TABLE catalog_counts;
                                 DELETE FROM schema_migrations WHERE version=26;
                                 INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id)
                                 VALUES ('a','file','A','catalog','files'), ('b','file','B','catalog','files');
                                 """;
            await change.ExecuteNonQueryAsync( );

            await using SqliteCatalog upgraded = new( new StorageOptions { DatabasePath = database } );
            Equal( 2L, (await upgraded.GetStatsAsync( default )).FileCount );
            change.CommandText = "SELECT total_changes();";
            var previous = ( long ) (await change.ExecuteScalarAsync( ))!;
            change.CommandText = "UPDATE catalog_items SET title='New', kind='file' WHERE stable_id='a'; SELECT total_changes();";
            Equal( previous + 1, ( long ) (await change.ExecuteScalarAsync( ))! );

            change.CommandText = $"""
                                  UPDATE catalog_items SET kind='application', source_id='applications' WHERE stable_id='b';
                                  BEGIN;
                                  {SqliteCatalog.ClearCatalogItemsSql}
                                  ROLLBACK;
                                  DELETE FROM catalog_items WHERE stable_id='a';
                                  """;
            await change.ExecuteNonQueryAsync( );

            var inspection = await upgraded.InspectAsync( default );
            Equal( 1L, inspection.Stats.ItemCount );
            Equal( 1L, inspection.Stats.ApplicationCount );
            Equal( 0L, inspection.Stats.FileCount );
            Equal( "applications", inspection.SourceCounts.Single( ).Id );
            Equal( "application", inspection.KindCounts.Single( ).Id );

            // SQLite counts an entire table clear once per item. A per-row
            // trigger would add another change for every catalog item.
            change.CommandText = $"""
                                  INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id)
                                  VALUES ('x','application','X','catalog','applications'), ('y','application','Y','catalog','applications');
                                  SELECT total_changes();
                                  """;
            previous = ( long ) (await change.ExecuteScalarAsync( ))!;
            change.CommandText = $"{SqliteCatalog.ClearCatalogItemsSql} SELECT total_changes();";
            Equal( previous + 4, ( long ) (await change.ExecuteScalarAsync( ))! );
            change.CommandText = """
                                 INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id)
                                 VALUES ('new','file','A','catalog','files');
                                 DELETE FROM catalog_items;
                                 """;
            await change.ExecuteNonQueryAsync( );
            Equal( 0L, (await upgraded.InspectAsync( default )).Stats.ItemCount );
        }
        finally
        {
            SqliteConnection.ClearAllPools( );
            DeleteDatabase( database );
        }
    }

    private static async Task LargeCatalogPrefixRespectsVisibilityAsync( )
    {
        var database = SpecTemporaryFiles.PathFor( $"commanddeck-fast-prefix-{Guid.NewGuid( ):N}.db" );
        try
        {
            await using SqliteCatalog catalog = new( new StorageOptions { DatabasePath = database } );
            await catalog.InitializeAsync( default );
            await using var connection = await catalog.OpenAsync( default );
            await using var seed = connection.CreateCommand( );
            seed.CommandText = """
                               WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<$size)
                               INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id, path)
                               SELECT 'file:'||i, 'file', 'Code '||i, 'files', 'files', '/srv/outside' FROM n;
                               INSERT INTO catalog_items(stable_id, kind, title, provider_id, source_id, path, title_in_search)
                               VALUES ('visible','file','Coffee','files','files',$home,1),
                                      ('excluded','file','Coal','files','files',$home,0),
                                      ('hidden','file','Co','files','files',$home,1),
                                      ('editor','application','Visual Code','applications','applications',NULL,1);
                               INSERT INTO hidden_items(stable_id,title_snapshot,source_id,hidden_unix_ms) VALUES('hidden','Co','files',1);
                               INSERT INTO launcher_preferences VALUES('search_home_only','true',1);
                               """;
            seed.Parameters.AddWithValue( "$size", SqliteCatalog.ShortPrefixCatalogSize );
            seed.Parameters.AddWithValue( "$home", PathExpansion.Expand( "~/Coffee" ) );
            await seed.ExecuteNonQueryAsync( );

            await using var plan = SqliteCatalog.CreatePrefixCommand( connection, SourceIds.Files, "co", false, 10 );
            var steps = await ExplainQueryPlanAsync( plan );
            True( steps.Any( static s => s.Contains( "ix_catalog_items_source_title_nocase (source_id=? AND title>?" ) ),
                string.Join( " | ", steps ) );

            foreach ( var query in new[] { "c", "CO" } )
            {
                var files = await catalog.SearchSourcesAsync( QueryParser.Parse( query ), [SourceIds.Files], 1, default );
                Equal( "visible", files.Single( ).Id );
                Equal( new MatchedRange( 0, query.Length ), files.Single( ).Ranking.Matches.Single( ).Ranges.Single( ) );
                var apps = await catalog.SearchSourcesAsync( QueryParser.Parse( query ), [SourceIds.Applications], 1, default );
                Equal( "editor", apps.Single( ).Id );
            }

            await using var ranked = catalog.CreateRankedMatchCommand( connection, QueryParser.Parse( "coffee" ), [SourceIds.Files], 10 );
            True( !(( string ) ranked.Parameters["$fts_query"].Value!).Contains( "source_id" ) );
        }
        finally
        {
            SqliteConnection.ClearAllPools( );
            DeleteDatabase( database );
        }
    }
}
