using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // The unary plus keeps the planner off the low-selectivity source index, so
    // the comparison finds the changed rows through ix_catalog_items_path.
    private const string ChangedPathRowsPredicate = """
                                                    +source_id IN ($files_source_id, $configuration_source_id)
                                                      AND (path = $path OR (
                                                          $remove_descendants = 1 AND
                                                          path >= $descendant_lower AND path < $descendant_upper
                                                      ))
                                                    """;

    public ValueTask ApplyPathChangesAsync( IReadOnlyList<IndexedPathChange> changes, CancellationToken cancellationToken )
    {
        ArgumentNullException.ThrowIfNull( changes );

        return ApplyMaterializedAsync( changes, cancellationToken );
    }

    private async ValueTask ApplyMaterializedAsync( IReadOnlyList<IndexedPathChange> changes, CancellationToken cancellationToken )
    {
        // Offline reconciliation, stale-path cleanup and extractor refreshes
        // supply materialized batches. Share the watcher's write schedule.
        var streams = changes.Select( static change =>
            new StagedPathChange( change.Path, change.RemoveDescendants, change.Items.ToAsyncEnumerable( ), Background: true ) ).ToArray( );

        await (( IStagedPathChangeStore ) this).ReplacePathsAsync( streams, cancellationToken ).ConfigureAwait( false );
    }

    private static bool IsOutsidePathChange( string? itemPath, string changedPath, bool removeDescendants, string pathPrefix )
    {
        return !string.Equals( itemPath, changedPath, StringComparison.Ordinal ) &&
               (!removeDescendants || itemPath is null || !itemPath.StartsWith( pathPrefix, StringComparison.Ordinal ));
    }

    private static SqliteCommand CreateInsertSearchRowCommand( SqliteConnection connection )
    {
        var command = connection.CreateCommand( );

        command.CommandText = """
                              INSERT INTO catalog_fts(
                                  stable_id, kind, source_id, title, subtitle, path, body, config_keys)
                              VALUES(
                                  $stable_id, $kind, $source_id, $title, $subtitle, $path, $body, $config_keys);
                              """;

        AddParameters( command, "$stable_id", "$kind", "$source_id", "$title", "$subtitle",
            "$path", "$body", "$config_keys" );

        return command;
    }

    // Runs directly after the search row insert on the same connection, so
    // last_insert_rowid() is the rowid of the search row of this catalog row.
    private static SqliteCommand CreateInsertItemCommand( SqliteConnection connection )
    {
        var command = connection.CreateCommand( );

        command.CommandText = """
                              INSERT INTO catalog_items(
                                  stable_id, kind, title, subtitle, path, icon, payload_json,
                                  size_bytes, modified_unix_ms, provider_id, startup_wm_class, source_id,
                                  extractor_version, index_policy_json, title_in_search, metadata_in_search,
                                  fts_rowid)
                              VALUES(
                                  $stable_id, $kind, $title, $subtitle, $path, $icon, $payload_json,
                                  $size_bytes, $modified_unix_ms, $provider_id, $startup_wm_class, $source_id,
                                  $extractor_version, $index_policy_json, $title_in_search, $metadata_in_search,
                                  last_insert_rowid());
                              """;

        AddParameters( command, "$stable_id", "$kind", "$title", "$subtitle", "$path",
            "$icon", "$payload_json", "$size_bytes", "$modified_unix_ms", "$provider_id", "$startup_wm_class",
            "$source_id", "$extractor_version", "$index_policy_json", "$title_in_search", "$metadata_in_search" );

        return command;
    }

    internal static SqliteCommand CreatePathCandidatesCommand( SqliteConnection connection )
    {
        var command = connection.CreateCommand( );
        command.CommandText = $"SELECT fts_rowid, stable_id, path FROM catalog_items WHERE {ChangedPathRowsPredicate};";
        AddPathRemovalParameters( command );

        return command;
    }

    private static void AddPathRemovalParameters( SqliteCommand command )
    {
        command.Parameters.Add( "$path", SqliteType.Text );
        command.Parameters.Add( "$descendant_lower", SqliteType.Text );
        command.Parameters.Add( "$descendant_upper", SqliteType.Text );
        command.Parameters.Add( "$remove_descendants", SqliteType.Integer );
        command.Parameters.AddWithValue( "$files_source_id", SourceIds.Files );
        command.Parameters.AddWithValue( "$configuration_source_id", SourceIds.Configuration );
    }

    // path is compared with BINARY collation, so the paths that start with
    // "dir/" are exactly those in ["dir/", "dir0"): '0' follows '/' in UTF-8.
    private static string DescendantUpperBound( string prefix ) => prefix[..^1] + ( char ) (prefix[^1] + 1);

    private static void BindPathRemoval( SqliteCommand command, IndexedPathChange change, string pathPrefix )
    {
        var upperBound = DescendantUpperBound( pathPrefix );
        command.Parameters["$path"].Value = change.Path;
        command.Parameters["$descendant_lower"].Value = pathPrefix;
        command.Parameters["$descendant_upper"].Value = upperBound;
        command.Parameters["$remove_descendants"].Value = change.RemoveDescendants ? 1 : 0;
    }

    public async ValueTask<IReadOnlyList<string>> GetPathsRequiringExtractorVersionAsync( string extractorVersion, int limit,
        CancellationToken cancellationToken )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace( extractorVersion );
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero( limit );

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var command = connection.CreateCommand( );

        command.CommandText = """
                              SELECT DISTINCT path
                              FROM catalog_items
                              WHERE source_id IN ($files_source_id, $configuration_source_id)
                                AND path IS NOT NULL
                                AND COALESCE(extractor_version, '') <> $extractor_version
                              ORDER BY path COLLATE NOCASE
                              LIMIT $limit;
                              """;

        command.Parameters.AddWithValue( "$files_source_id", SourceIds.Files );
        command.Parameters.AddWithValue( "$configuration_source_id", SourceIds.Configuration );
        command.Parameters.AddWithValue( "$extractor_version", extractorVersion );
        command.Parameters.AddWithValue( "$limit", limit );
        List<string> paths = [];

        await using var reader = await command
            .ExecuteReaderAsync( cancellationToken )
            .ConfigureAwait( false );

        while ( await reader
                   .ReadAsync( cancellationToken )
                   .ConfigureAwait( false ) )
        {
            paths.Add( reader.GetString( 0 ) );
        }

        return paths;
    }

    public async ValueTask<IReadOnlyList<string>> GetIndexedPathsAfterAsync( string? afterPath, int limit, CancellationToken cancellationToken )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero( limit );

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var command = CreateIndexedPathsPageCommand( connection, afterPath, limit );
        List<string> paths = [];

        await using var reader = await command
            .ExecuteReaderAsync( cancellationToken )
            .ConfigureAwait( false );

        while ( await reader
                   .ReadAsync( cancellationToken )
                   .ConfigureAwait( false ) )
        {
            paths.Add( reader.GetString( 0 ) );
        }

        return paths;
    }

    public async ValueTask<Dictionary<string, IndexedFileState?>> GetIndexedFileStatesAsync( string rootPath, bool namesOnly,
        CancellationToken cancellationToken )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace( rootPath );

        var path = Path.TrimEndingDirectorySeparator( rootPath );
        var pathPrefix = PathPrefix( path );

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var command = connection.CreateCommand( );

        // The path index covers names-only roots. The lower bound also admits the root itself,
        // so exclude siblings between "dir" and "dir/" (for example "dir-old").
        var columns = namesOnly ? "path" : "path, size_bytes, modified_unix_ms";
        command.CommandText = $"""
                               SELECT {columns} FROM catalog_items
                               WHERE +source_id = $files_source_id
                                 AND path >= $path AND path < $upper
                                 AND (path = $path OR path >= $path_prefix);
                               """;

        command.Parameters.AddWithValue( "$files_source_id", SourceIds.Files );
        command.Parameters.AddWithValue( "$path", path );
        command.Parameters.AddWithValue( "$path_prefix", pathPrefix );
        command.Parameters.AddWithValue( "$upper", DescendantUpperBound( pathPrefix ) );
        Dictionary<string, IndexedFileState?> states = new( StringComparer.Ordinal );

        await using var reader = await command
            .ExecuteReaderAsync( cancellationToken )
            .ConfigureAwait( false );

        while ( await reader
                   .ReadAsync( cancellationToken )
                   .ConfigureAwait( false ) )
        {
            var file = reader.GetString( 0 );
            IndexedFileState? state = null;
            if ( !namesOnly )
            {
                state = new IndexedFileState( file, reader.IsDBNull( 1 ) ? null : reader.GetInt64( 1 ), reader.IsDBNull( 2 ) ? null : reader.GetInt64( 2 ) );
            }

            states[file] = state;
        }

        return states;
    }

    // Each page is a range scan of the covering (path, source_id) index, which
    // already yields distinct paths in order. A parameter-dependent OR in the
    // path predicate would stop SQLite from starting the scan at $after_path.
    internal static SqliteCommand CreateIndexedPathsPageCommand( SqliteConnection connection, string? afterPath, int limit )
    {
        var pathPredicate = IndexedPathsPagePredicate( afterPath );
        var command = connection.CreateCommand( );

        command.CommandText = $"""
                               SELECT DISTINCT path
                               FROM catalog_items
                               WHERE +source_id IN ($files_source_id, $configuration_source_id)
                                 AND {pathPredicate}
                               ORDER BY path COLLATE BINARY
                               LIMIT $limit;
                               """;

        command.Parameters.AddWithValue( "$files_source_id", SourceIds.Files );
        command.Parameters.AddWithValue( "$configuration_source_id", SourceIds.Configuration );

        if ( afterPath is not null )
        {
            command.Parameters.AddWithValue( "$after_path", afterPath );
        }

        command.Parameters.AddWithValue( "$limit", limit );

        return command;
    }

    private static string IndexedPathsPagePredicate( string? afterPath )
    {
        if ( afterPath is null )
        {
            return "path IS NOT NULL";
        }

        return "path COLLATE BINARY > $after_path COLLATE BINARY";
    }
}
