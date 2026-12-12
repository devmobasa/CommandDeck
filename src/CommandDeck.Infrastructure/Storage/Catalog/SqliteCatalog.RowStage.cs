using Microsoft.Data.Sqlite;

namespace CommandDeck;

// Connection-local staging shared by the full rebuild and path rescans. Staged
// rows spill to disk without the database writer lock. Each staged item and
// its search row share one stage-local number: the item's fts_rowid and the
// staged search row's rowid, which publication turns into the published
// search rowid. Items keep their search inclusion flags, and their search rows
// hold only the fields search may see.
public sealed partial class SqliteCatalog
{
    private const string CatalogItemFields = """
                                             stable_id, kind, title, subtitle, path, icon, payload_json,
                                                     size_bytes, modified_unix_ms, provider_id, startup_wm_class, source_id,
                                                     extractor_version, index_policy_json, title_in_search, metadata_in_search
                                             """;

    private const string CatalogItemColumns = CatalogItemFields + ", fts_rowid";

    private const string CatalogSearchColumns = "stable_id, kind, source_id, title, subtitle, path, body, config_keys";

    // Path changes can reuse an existing search row for metadata-only changes.
    private static string CreateRowStageSql( string itemTable, string searchTable, bool byChange ) => $"""
        CREATE TEMP TABLE {itemTable} AS
            SELECT {CatalogItemColumns}{(byChange ? ", NULL AS existing_search" : string.Empty)}
            FROM main.catalog_items WHERE 0;
        {(byChange ? StageIdentityIndex( itemTable ) : string.Empty)}
        CREATE TEMP TABLE {searchTable} AS
            SELECT {CatalogSearchColumns}
            FROM main.catalog_fts WHERE 0;
        """;

    private static string StageIdentityIndex( string table ) =>
        $"CREATE UNIQUE INDEX temp.ix_{table}_stable_id ON {table}(stable_id);";

    private static string CopyStagedRowsSql( string itemTable, string searchTable ) => $"""
        INSERT INTO catalog_items({CatalogItemColumns})
        SELECT {CatalogItemColumns} FROM temp.{itemTable} ORDER BY stable_id;
        INSERT INTO catalog_fts(rowid, {CatalogSearchColumns})
        SELECT rowid, {CatalogSearchColumns} FROM temp.{searchTable} ORDER BY rowid;
        """;

    // A row larger than the private batch is indivisible. The VFS limits
    // actual TEMP writes even in that case, or when metadata was underestimated.
    internal static long StageEstimate( IndexedItem item, bool search )
    {
        static long Bytes( string? text ) => text is null ? 0 : System.Text.Encoding.UTF8.GetByteCount( text );
        var metadata = Bytes( item.StableId ) + Bytes( item.Title ) + Bytes( item.Path ) + Bytes( item.Subtitle );
        return Math.Max( 1024, 192 + Bytes( item.PayloadJson ) + metadata * (search ? 2 : 1) ) +
            (search ? Bytes( item.Body ) + Bytes( item.ConfigKeys ) : 0);
    }

    private sealed class RowStager : IAsyncDisposable
    {
        private readonly SqliteCommand _insertItem;
        private readonly SqliteCommand _insertSearch;
        private readonly bool _byChange;

        private RowStager( SqliteCommand insertItem, SqliteCommand insertSearch, bool byChange )
        {
            _insertItem = insertItem;
            _insertSearch = insertSearch;
            _byChange = byChange;
        }

        public long Count
        {
            get;
            private set;
        }

        public static async ValueTask<RowStager> CreateAsync( SqliteConnection connection, string itemTable, string searchTable, bool byChange,
            CancellationToken cancellationToken )
        {
            var insertItem = connection.CreateCommand( );

            insertItem.CommandText = $"""
                                      INSERT {(byChange ? "OR IGNORE " : string.Empty)}INTO temp.{itemTable}(
                                          {CatalogItemColumns}{(byChange ? ", existing_search" : string.Empty)})
                                      VALUES(
                                          $stable_id, $kind, $title, $subtitle, $path, $icon, $payload_json,
                                          $size_bytes, $modified_unix_ms, $provider_id, $startup_wm_class, $source_id,
                                          $extractor_version, $index_policy_json, $title_in_search, $metadata_in_search,
                                          $fts_rowid{(byChange ? ", $existing_search" : string.Empty)});
                                      """;

            AddParameters( insertItem, "$stable_id", "$kind", "$title", "$subtitle", "$path",
                "$icon", "$payload_json", "$size_bytes", "$modified_unix_ms", "$provider_id", "$startup_wm_class",
                "$source_id", "$extractor_version", "$index_policy_json", "$title_in_search", "$metadata_in_search", "$fts_rowid" );

            if ( byChange )
            {
                AddParameters( insertItem, "$existing_search" );
            }

            await insertItem
                .PrepareAsync( cancellationToken )
                .ConfigureAwait( false );

            var insertSearch = connection.CreateCommand( );

            insertSearch.CommandText = $"""
                                        INSERT INTO temp.{searchTable}(rowid, {CatalogSearchColumns})
                                        VALUES(
                                            $fts_rowid, $stable_id, $kind, $source_id, $title, $subtitle, $path, $body,
                                            $config_keys);
                                        """;

            AddParameters( insertSearch, "$fts_rowid", "$stable_id", "$kind", "$source_id", "$title",
                "$subtitle", "$path", "$body", "$config_keys" );

            await insertSearch
                .PrepareAsync( cancellationToken )
                .ConfigureAwait( false );

            return new RowStager( insertItem, insertSearch, byChange );
        }

        public void SetTransaction( SqliteTransaction? transaction )
        {
            _insertItem.Transaction = transaction;
            _insertSearch.Transaction = transaction;
        }

        // Returns false for a skipped duplicate.
        public bool Stage( IndexedItem item, CatalogWriteVfs.Window? window, long? existingSearch, CancellationToken cancellationToken )
        {
            var number = Count + 1;
            BindItem( _insertItem, item );
            _insertItem.Parameters["$fts_rowid"].Value = number;

            if ( _byChange )
            {
                _insertItem.Parameters["$existing_search"].Value = ( object? ) existingSearch ?? DBNull.Value;
            }

            cancellationToken.ThrowIfCancellationRequested( );
            using var scope = window is null ? default : window.Enter( );
            if ( _insertItem.ExecuteNonQuery( ) == 0 )
            {
                return false;
            }

            if ( existingSearch is not null )
            {
                Count = number;

                return true;
            }

            BindFts( _insertSearch, item );
            _insertSearch.Parameters["$fts_rowid"].Value = number;

            cancellationToken.ThrowIfCancellationRequested( );
            _insertSearch.ExecuteNonQuery( );

            Count = number;

            return true;
        }

        public async ValueTask DisposeAsync( )
        {
            await _insertItem
                .DisposeAsync( )
                .ConfigureAwait( false );

            await _insertSearch
                .DisposeAsync( )
                .ConfigureAwait( false );
        }
    }
}
