using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // Desktop entries are rescanned as a whole, because a user entry shadows a
    // system entry with the same ID. Unchanged scans return after a single read
    // query without taking a write lock; changed scans delete and insert only
    // the rows that differ.
    public async ValueTask ReplaceApplicationsAsync( IReadOnlyList<IndexedItem> items, CancellationToken cancellationToken )
    {
        ArgumentNullException.ThrowIfNull( items );

        if ( items.Any( static item => item.SourceId != SourceIds.Applications ) )
        {
            throw new InvalidOperationException( "Only application rows can replace the application source." );
        }

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        var desired = IndexApplicationsById( items );

        if ( desired is not null && await ApplicationsMatchOutsideWriteLockAsync( connection, desired, cancellationToken ).ConfigureAwait( false ) )
        {
            return;
        }

        await using var transaction = ( SqliteTransaction ) await connection
            .BeginTransactionAsync( cancellationToken )
            .ConfigureAwait( false );

        var existing = await ReadExistingApplicationsAsync( connection, transaction, cancellationToken )
            .ConfigureAwait( false );

        if ( desired is not null && ApplicationsEqual( existing, desired ) )
        {
            return;
        }

        await ApplyApplicationDiffAsync( connection, transaction, existing, items, cancellationToken )
            .ConfigureAwait( false );

        await transaction
            .CommitAsync( cancellationToken )
            .ConfigureAwait( false );

        Interlocked.Increment( ref _searchRevision );
        await InvalidateFileHandlersAsync( )
            .ConfigureAwait( false );
    }

    private sealed record ExistingApplicationRow(
        string StableId,
        long? FtsRowId,
        string Kind,
        string Title,
        string? Subtitle,
        string? Path,
        string? Icon,
        string? PayloadJson,
        long? SizeBytes,
        long? ModifiedUnixMilliseconds,
        string ProviderId,
        string? StartupWmClass,
        string SourceId,
        string? ExtractorVersion,
        string? IndexPolicyJson,
        bool IncludeTitleInSearch,
        bool IncludeMetadataInSearch,
        string? SearchStableId,
        string? SearchKind,
        string? SearchSourceId,
        string? SearchTitle,
        string? SearchSubtitle,
        string? SearchPath,
        string? SearchBody,
        string? SearchConfigKeys );

    private static Dictionary<string, IndexedItem>? IndexApplicationsById( IReadOnlyList<IndexedItem> items )
    {
        Dictionary<string, IndexedItem> byId = new( items.Count, StringComparer.Ordinal );

        foreach ( var item in items )
        {
            if ( !byId.TryAdd( item.StableId, item ) )
            {
                return null;
            }
        }

        return byId;
    }

    private static async ValueTask<bool> ApplicationsMatchOutsideWriteLockAsync( SqliteConnection connection,
        Dictionary<string, IndexedItem> desired, CancellationToken cancellationToken )
    {
        using var snapshot = connection.BeginTransaction( deferred: true );
        var existing = await ReadExistingApplicationsAsync( connection, snapshot, cancellationToken )
            .ConfigureAwait( false );

        return ApplicationsEqual( existing, desired );
    }

    private static async ValueTask<Dictionary<string, ExistingApplicationRow>> ReadExistingApplicationsAsync( SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken cancellationToken )
    {
        await using var command = connection.CreateCommand( );
        command.Transaction = transaction;

        command.CommandText = """
                              SELECT i.stable_id, i.fts_rowid, i.kind, i.title, i.subtitle, i.path, i.icon, i.payload_json,
                                     i.size_bytes, i.modified_unix_ms, i.provider_id, i.startup_wm_class, i.source_id,
                                     i.extractor_version, i.index_policy_json, i.title_in_search, i.metadata_in_search,
                                     f.stable_id, f.kind, f.source_id, f.title, f.subtitle, f.path, f.body, f.config_keys
                                FROM catalog_items i
                                LEFT JOIN catalog_fts f ON f.rowid = i.fts_rowid
                               WHERE i.source_id = $source_id;
                              """;

        command.Parameters.AddWithValue( "$source_id", SourceIds.Applications );
        Dictionary<string, ExistingApplicationRow> rows = new( StringComparer.Ordinal );

        await using var reader = await command
            .ExecuteReaderAsync( cancellationToken )
            .ConfigureAwait( false );

        while ( await reader
                   .ReadAsync( cancellationToken )
                   .ConfigureAwait( false ) )
        {
            var row = ReadExistingApplicationRow( reader );
            rows[row.StableId] = row;
        }

        return rows;
    }

    private static ExistingApplicationRow ReadExistingApplicationRow( SqliteDataReader reader ) => new(
        StableId: reader.GetString( 0 ),
        FtsRowId: reader.IsDBNull( 1 ) ? null : reader.GetInt64( 1 ),
        Kind: reader.GetString( 2 ),
        Title: reader.GetString( 3 ),
        Subtitle: reader.IsDBNull( 4 ) ? null : reader.GetString( 4 ),
        Path: reader.IsDBNull( 5 ) ? null : reader.GetString( 5 ),
        Icon: reader.IsDBNull( 6 ) ? null : reader.GetString( 6 ),
        PayloadJson: reader.IsDBNull( 7 ) ? null : reader.GetString( 7 ),
        SizeBytes: reader.IsDBNull( 8 ) ? null : reader.GetInt64( 8 ),
        ModifiedUnixMilliseconds: reader.IsDBNull( 9 ) ? null : reader.GetInt64( 9 ),
        ProviderId: reader.GetString( 10 ),
        StartupWmClass: reader.IsDBNull( 11 ) ? null : reader.GetString( 11 ),
        SourceId: reader.GetString( 12 ),
        ExtractorVersion: reader.IsDBNull( 13 ) ? null : reader.GetString( 13 ),
        IndexPolicyJson: reader.IsDBNull( 14 ) ? null : reader.GetString( 14 ),
        IncludeTitleInSearch: reader.GetInt64( 15 ) != 0,
        IncludeMetadataInSearch: reader.GetInt64( 16 ) != 0,
        SearchStableId: reader.IsDBNull( 17 ) ? null : reader.GetString( 17 ),
        SearchKind: reader.IsDBNull( 18 ) ? null : reader.GetString( 18 ),
        SearchSourceId: reader.IsDBNull( 19 ) ? null : reader.GetString( 19 ),
        SearchTitle: reader.IsDBNull( 20 ) ? null : reader.GetString( 20 ),
        SearchSubtitle: reader.IsDBNull( 21 ) ? null : reader.GetString( 21 ),
        SearchPath: reader.IsDBNull( 22 ) ? null : reader.GetString( 22 ),
        SearchBody: reader.IsDBNull( 23 ) ? null : reader.GetString( 23 ),
        SearchConfigKeys: reader.IsDBNull( 24 ) ? null : reader.GetString( 24 ) );

    private static bool ApplicationsEqual( Dictionary<string, ExistingApplicationRow> existing, Dictionary<string, IndexedItem> desired )
    {
        if ( existing.Count != desired.Count )
        {
            return false;
        }

        foreach ( var pair in desired )
        {
            if ( !existing.TryGetValue( pair.Key, out var row ) || !ApplicationRowMatches( row, pair.Value ) )
            {
                return false;
            }
        }

        return true;
    }

    private static bool ApplicationRowMatches( ExistingApplicationRow row, IndexedItem item )
    {
        var policy = item.IndexPolicies.Count == 0 ? null : CatalogPolicyStorage.Encode( item.IndexPolicies );

        return ApplicationItemMatches( row, item, policy ) && ApplicationSearchMatches( row, item );
    }

    private static bool ApplicationItemMatches( ExistingApplicationRow row, IndexedItem item, string? policy ) =>
        string.Equals( row.Kind, item.Kind, StringComparison.Ordinal ) &&
        string.Equals( row.Title, item.Title, StringComparison.Ordinal ) &&
        string.Equals( row.Subtitle, item.Subtitle, StringComparison.Ordinal ) &&
        string.Equals( row.Path, item.Path, StringComparison.Ordinal ) &&
        string.Equals( row.Icon, item.Icon, StringComparison.Ordinal ) &&
        string.Equals( row.PayloadJson, item.PayloadJson, StringComparison.Ordinal ) &&
        row.SizeBytes == item.SizeBytes &&
        row.ModifiedUnixMilliseconds == item.ModifiedUnixMilliseconds &&
        string.Equals( row.ProviderId, item.ProviderId, StringComparison.Ordinal ) &&
        string.Equals( row.StartupWmClass, item.StartupWmClass, StringComparison.Ordinal ) &&
        string.Equals( row.SourceId, item.SourceId, StringComparison.Ordinal ) &&
        string.Equals( row.ExtractorVersion, item.ExtractorVersion, StringComparison.Ordinal ) &&
        string.Equals( row.IndexPolicyJson, policy, StringComparison.Ordinal ) &&
        row.IncludeTitleInSearch == item.IncludeTitleInSearch &&
        row.IncludeMetadataInSearch == item.IncludeMetadataInSearch;

    private static bool ApplicationSearchMatches( ExistingApplicationRow row, IndexedItem item ) =>
        string.Equals( row.SearchStableId, item.StableId, StringComparison.Ordinal ) &&
        string.Equals( row.SearchKind, item.Kind, StringComparison.Ordinal ) &&
        string.Equals( row.SearchSourceId, item.SourceId, StringComparison.Ordinal ) &&
        string.Equals( row.SearchTitle, SearchTitle( item.Title, item.IncludeTitleInSearch ), StringComparison.Ordinal ) &&
        string.Equals( row.SearchSubtitle, SearchMetadata( item.Subtitle, item.IncludeMetadataInSearch ), StringComparison.Ordinal ) &&
        string.Equals( row.SearchPath, SearchMetadata( item.Path, item.IncludeMetadataInSearch ), StringComparison.Ordinal ) &&
        string.Equals( row.SearchBody, item.Body ?? string.Empty, StringComparison.Ordinal ) &&
        string.Equals( row.SearchConfigKeys, item.ConfigKeys ?? string.Empty, StringComparison.Ordinal );

    private static async ValueTask ApplyApplicationDiffAsync( SqliteConnection connection, SqliteTransaction transaction,
        Dictionary<string, ExistingApplicationRow> existing, IReadOnlyList<IndexedItem> items, CancellationToken cancellationToken )
    {
        HashSet<string> unchanged = new( StringComparer.Ordinal );
        List<IndexedItem> toInsert = [];

        foreach ( var item in items )
        {
            if ( existing.TryGetValue( item.StableId, out var row ) && ApplicationRowMatches( row, item ) && unchanged.Add( item.StableId ) )
            {
                continue;
            }

            toInsert.Add( item );
        }

        List<ExistingApplicationRow> toRemove = [];

        foreach ( var row in existing.Values )
        {
            if ( !unchanged.Contains( row.StableId ) )
            {
                toRemove.Add( row );
            }
        }

        if ( toRemove.Count > 0 )
        {
            await DeleteApplicationRowsAsync( connection, transaction, toRemove, cancellationToken )
                .ConfigureAwait( false );
        }

        if ( toInsert.Count > 0 )
        {
            await InsertApplicationRowsAsync( connection, transaction, toInsert, cancellationToken )
                .ConfigureAwait( false );
        }
    }

    private static async ValueTask DeleteApplicationRowsAsync( SqliteConnection connection, SqliteTransaction transaction,
        List<ExistingApplicationRow> rows, CancellationToken cancellationToken )
    {
        await using var deleteFts = connection.CreateCommand( );
        deleteFts.Transaction = transaction;
        deleteFts.CommandText = "DELETE FROM catalog_fts WHERE rowid = $fts_rowid;";
        var ftsParameter = deleteFts.Parameters.Add( "$fts_rowid", SqliteType.Integer );

        await deleteFts
            .PrepareAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var deleteItem = connection.CreateCommand( );
        deleteItem.Transaction = transaction;
        deleteItem.CommandText = "DELETE FROM catalog_items WHERE stable_id = $stable_id;";
        var idParameter = deleteItem.Parameters.Add( "$stable_id", SqliteType.Text );

        await deleteItem
            .PrepareAsync( cancellationToken )
            .ConfigureAwait( false );

        foreach ( var row in rows )
        {
            if ( row.FtsRowId is { } ftsRowId )
            {
                ftsParameter.Value = ftsRowId;

                await deleteFts
                    .ExecuteNonQueryAsync( cancellationToken )
                    .ConfigureAwait( false );
            }

            idParameter.Value = row.StableId;

            await deleteItem
                .ExecuteNonQueryAsync( cancellationToken )
                .ConfigureAwait( false );
        }
    }

    private static async ValueTask InsertApplicationRowsAsync( SqliteConnection connection, SqliteTransaction transaction,
        List<IndexedItem> items, CancellationToken cancellationToken )
    {
        await using var insertFts = CreateInsertSearchRowCommand( connection );
        insertFts.Transaction = transaction;

        await insertFts
            .PrepareAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var insertItem = CreateInsertItemCommand( connection );
        insertItem.Transaction = transaction;

        await insertItem
            .PrepareAsync( cancellationToken )
            .ConfigureAwait( false );

        foreach ( var item in items )
        {
            BindFts( insertFts, item );

            await insertFts
                .ExecuteNonQueryAsync( cancellationToken )
                .ConfigureAwait( false );

            BindItem( insertItem, item );

            await insertItem
                .ExecuteNonQueryAsync( cancellationToken )
                .ConfigureAwait( false );
        }
    }
}
