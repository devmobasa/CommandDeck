namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // These rules decide what an item's title, subtitle and path expose to
    // full-text search. Indexing applies them to each IndexedItem and stores
    // the inclusion flags on its catalog row; the integrity check and repair
    // apply the same rules in SQL directly from those stored flags, so they
    // never expect or restore a field the search policy excluded.
    private const string SearchTitleSql = "CASE WHEN i.title_in_search <> 0 THEN i.title ELSE '' END";
    private const string SearchSubtitleSql = "CASE WHEN i.metadata_in_search <> 0 THEN COALESCE(i.subtitle, '') ELSE '' END";
    private const string SearchPathSql = "CASE WHEN i.metadata_in_search <> 0 THEN COALESCE(i.path, '') ELSE '' END";

    private static string SearchTitle( string title, bool titleInSearch ) => titleInSearch ? title : string.Empty;

    private static string SearchMetadata( string? value, bool metadataInSearch ) => metadataInSearch ? value ?? string.Empty : string.Empty;
}
