namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // One small aggregate per (source, kind), maintained in the publishing
    // transaction. Metadata and search projection updates leave it alone.
    private static DatabaseMigration CatalogCountsMigration => new( 26, "Incremental catalog inspection counts", $"""
        CREATE TABLE IF NOT EXISTS catalog_counts (
            source_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            item_count INTEGER NOT NULL CHECK(item_count >= 0),
            PRIMARY KEY(source_id, kind)
        ) WITHOUT ROWID;

        DELETE FROM catalog_counts;
        INSERT INTO catalog_counts
            -- A sequential scan avoids a primary-key seek per source index entry.
            SELECT source_id, kind, COUNT(*) FROM catalog_items GROUP BY +source_id, kind;

        {InsertCountTrigger}

        {DeleteCountTrigger}

        {UpdateCountTrigger}
        """ );

    private const string UpdateCountTrigger = """
        CREATE TRIGGER IF NOT EXISTS catalog_counts_update AFTER UPDATE OF source_id, kind ON catalog_items
        WHEN OLD.source_id <> NEW.source_id OR OLD.kind <> NEW.kind
        BEGIN
            UPDATE catalog_counts SET item_count = item_count - 1
            WHERE source_id = OLD.source_id AND kind = OLD.kind;
            DELETE FROM catalog_counts WHERE source_id = OLD.source_id AND kind = OLD.kind AND item_count = 0;
            INSERT INTO catalog_counts VALUES(NEW.source_id, NEW.kind, 1)
            ON CONFLICT(source_id, kind) DO UPDATE SET item_count = item_count + 1;
        END;
        """;

    private const string InsertCountTrigger = """
        CREATE TRIGGER IF NOT EXISTS catalog_counts_insert AFTER INSERT ON catalog_items
        BEGIN
            INSERT INTO catalog_counts VALUES(NEW.source_id, NEW.kind, 1)
            ON CONFLICT(source_id, kind) DO UPDATE SET item_count = item_count + 1;
        END;
        """;

    private const string DeleteCountTrigger = """
        CREATE TRIGGER IF NOT EXISTS catalog_counts_delete AFTER DELETE ON catalog_items
        BEGIN
            UPDATE catalog_counts SET item_count = item_count - 1
            WHERE source_id = OLD.source_id AND kind = OLD.kind;
            DELETE FROM catalog_counts WHERE source_id = OLD.source_id AND kind = OLD.kind AND item_count = 0;
        END;
        """;

    // A row-level DELETE trigger disables SQLite's bulk Clear operation on
    // every index. Suspend just this trigger under the generation writer lock.
    // Rollback restores both the previous generation and its trigger.
    internal const string ClearCatalogItemsSql = $"""
        DROP TRIGGER catalog_counts_delete;
        DELETE FROM catalog_items;
        DELETE FROM catalog_counts;
        {DeleteCountTrigger}
        """;
}
