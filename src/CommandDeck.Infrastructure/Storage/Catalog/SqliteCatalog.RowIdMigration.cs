namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // Keep externally visible IDs and FTS links. SQLite assigns compact local
    // rowids so inserting hash-like file IDs no longer splits full item pages
    // throughout the existing catalog. Only applications need folded ID lookup.
    // The migration transaction covers the copy, swap, indexes and ledger.
    private static DatabaseMigration RowIdMigration => new( 27, "Cluster catalog items by rowid", $"""
        CREATE TABLE catalog_items_next (
            stable_id TEXT NOT NULL PRIMARY KEY,
            kind TEXT NOT NULL,
            title TEXT NOT NULL,
            subtitle TEXT,
            path TEXT,
            icon TEXT,
            payload_json TEXT,
            size_bytes INTEGER,
            modified_unix_ms INTEGER,
            provider_id TEXT NOT NULL,
            startup_wm_class TEXT,
            source_id TEXT NOT NULL DEFAULT 'status',
            extractor_version TEXT,
            index_policy_json TEXT,
            fts_rowid INTEGER,
            title_in_search INTEGER NOT NULL DEFAULT 1,
            metadata_in_search INTEGER NOT NULL DEFAULT 1
        );
        INSERT INTO catalog_items_next({CatalogItemColumns})
            SELECT stable_id, kind, title, subtitle, path, icon, payload_json,
                   size_bytes, modified_unix_ms, provider_id, startup_wm_class, source_id,
                   extractor_version, {CatalogPolicyStorage.MigrationExpression}, title_in_search, metadata_in_search, fts_rowid
            FROM catalog_items ORDER BY stable_id;

        DROP VIEW customizable_items;
        DROP TABLE catalog_items;
        ALTER TABLE catalog_items_next RENAME TO catalog_items;
        CREATE VIEW customizable_items AS
            SELECT stable_id, kind, title, subtitle, path, icon, payload_json,
                   size_bytes, modified_unix_ms, provider_id, startup_wm_class, source_id, extractor_version, index_policy_json
            FROM catalog_items
            UNION ALL
            SELECT stable_id, kind, title, subtitle, path, icon, payload_json,
                   size_bytes, modified_unix_ms, provider_id, startup_wm_class, source_id, extractor_version, index_policy_json
            FROM extension_commands;

        CREATE INDEX ix_catalog_items_stable_id_nocase ON catalog_items(stable_id COLLATE NOCASE) WHERE kind = 'application';
        CREATE INDEX ix_catalog_items_startup_wm_class ON catalog_items(startup_wm_class COLLATE NOCASE) WHERE startup_wm_class IS NOT NULL;
        CREATE INDEX ix_catalog_items_source ON catalog_items(source_id);
        CREATE INDEX ix_catalog_items_extractor_version ON catalog_items(source_id, extractor_version) WHERE path IS NOT NULL;
        CREATE INDEX ix_catalog_items_title_nocase ON catalog_items(title COLLATE NOCASE);
        CREATE INDEX ix_catalog_items_source_title_nocase ON catalog_items(source_id, title COLLATE NOCASE);
        CREATE INDEX ix_catalog_items_path ON catalog_items(path, source_id);
        CREATE INDEX ix_catalog_items_applications ON catalog_items(kind, title COLLATE NOCASE) WHERE kind = 'application';
        {QuicklinkAliasIndex}
        {InsertCountTrigger}
        {DeleteCountTrigger}
        {UpdateCountTrigger}
        """ );
}
