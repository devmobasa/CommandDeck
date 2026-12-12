using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static void CatalogDefaultPoliciesRoundTrip( )
    {
        for ( var mask = 0; mask < 8; mask++ )
        {
            var root = new IndexRootOptions
            {
                Path = "/library",
                IncludeFileNameInSearch = (mask & 1) != 0,
                IncludeMetadataInSearch = (mask & 2) != 0,
                IncludeContentInSearch = (mask & 4) != 0
            };
            var policies = FileIndexPolicyResolver.Resolve( root, "entry.txt" ).Provenance.ToList( );
            var json = JsonSerializer.Serialize( policies, CommandDeckJsonContext.Default.ListIndexFieldPolicy );
            var code = CatalogPolicyStorage.Encode( policies );
            Equal( 1, code.Length );
            Equal( json, CatalogPolicyStorage.Expand( code ) );
            Equal( json, CatalogPolicyStorage.Expand( json ) );

            root.FileTypePolicies.Add( new FileTypeIndexPolicyOptions { Pattern = "*.txt", IncludeMetadataInSearch = false } );
            var custom = FileIndexPolicyResolver.Resolve( root, "entry.txt" ).Provenance.ToList( );
            Equal( JsonSerializer.Serialize( custom, CommandDeckJsonContext.Default.ListIndexFieldPolicy ), CatalogPolicyStorage.Encode( custom ) );
        }
    }

    private static async Task CatalogRowIdUpgradeAsync( )
    {
        var database = SpecTemporaryFiles.PathFor( $"commanddeck-rowid-{Guid.NewGuid( ):N}.db" );
        try
        {
            var storage = new StorageOptions { DatabasePath = database };
            var privacy = new PrivacyOptions { StoreUsageHistory = true };
            await using SqliteCatalog seed = new( storage, privacy: privacy );
            await seed.ReplaceAllAsync( PolicyItems( ), null, default );
            var favorite = (await SearchAsync( seed, "publictitletoken" )).Single( );
            await seed.SetFavoriteAsync( favorite, true, default );
            await seed.SetAliasAsync( favorite, "keptalias", default );
            await seed.UsageHistory.RecordInvocationAsync( favorite.Id, "open", null, default );

            await using var connection = await seed.OpenAsync( default );
            using var sql = connection.CreateCommand( );
            // Restore the old clustered table and full JSON representation.
            sql.CommandText = "SELECT sql FROM sqlite_master WHERE name='catalog_items';";
            var definition = ( string ) sql.ExecuteScalar( )!;
            var root = new IndexRootOptions { Path = "/spec", IncludeContentInSearch = true };
            var defaults = FileIndexPolicyResolver.Resolve( root, "publictitletoken.md" ).Provenance.ToList( );
            sql.CommandText = $"""
                DROP VIEW customizable_items;
                ALTER TABLE catalog_items RENAME TO previous_items;
                {definition} WITHOUT ROWID;
                INSERT INTO catalog_items SELECT * FROM previous_items;
                DROP TABLE previous_items;
                CREATE VIEW customizable_items AS SELECT * FROM catalog_items;
                UPDATE catalog_items SET index_policy_json=$policy WHERE stable_id=$id;
                DELETE FROM schema_migrations WHERE version=27;
                VACUUM;
                """;
            sql.Parameters.AddWithValue( "$policy", JsonSerializer.Serialize( defaults, CommandDeckJsonContext.Default.ListIndexFieldPolicy ) );
            sql.Parameters.AddWithValue( "$id", favorite.Id );
            sql.ExecuteNonQuery( );
            sql.Parameters.Clear( );
            sql.CommandText = "PRAGMA page_count;";
            sql.CommandText = FormattableString.Invariant( $"PRAGMA max_page_count={sql.ExecuteScalar( )};" );
            sql.ExecuteNonQuery( );
            try
            {
                await SqliteCatalog.ApplyMigrationsAsync( connection, default );
                throw new InvalidOperationException( "The migration unexpectedly succeeded on a full database." );
            }
            catch ( SqliteException error )
            {
                Equal( SQLitePCL.raw.SQLITE_FULL, error.SqliteErrorCode );
            }

            sql.CommandText = "SELECT max(version) FROM schema_migrations;";
            Equal( 26L, ( long ) sql.ExecuteScalar( )! );
            sql.CommandText = "SELECT count(*) FROM catalog_items;";
            Equal( 2L, ( long ) sql.ExecuteScalar( )! );
            sql.CommandText = "PRAGMA max_page_count=1000000;";
            sql.ExecuteNonQuery( );

            await using SqliteCatalog upgraded = new( storage, privacy: privacy );
            await upgraded.InitializeAsync( default );
            sql.CommandText = "SELECT length(index_policy_json) FROM catalog_items WHERE rowid > 0 AND stable_id=$id;";
            sql.Parameters.AddWithValue( "$id", favorite.Id );
            Equal( 1L, ( long ) sql.ExecuteScalar( )! );
            var result = (await SearchAsync( upgraded, "publictitletoken" )).Single( );
            Equal( favorite.Id, result.Id );
            True( result.IsFavorite && result.Aliases.Contains( "keptalias" ) );
            True( (await upgraded.UsageHistory.GetUsageSignalsAsync( [favorite.Id], default )).ContainsKey( favorite.Id ) );
            Equal( 5, result.Ranking.Policies.Count );
            Equal( 0, (await SearchAsync( upgraded, "privatenametoken" )).Count );
            Equal( "*.txt", (await SearchAsync( upgraded, "privatebodytoken" )).Single( ).Ranking.Policies[0].Rule );
            Equal( 2L, (await upgraded.GetStatsAsync( default )).FileCount );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
        }
        finally
        {
            DeleteDatabase( database );
        }
    }
}
