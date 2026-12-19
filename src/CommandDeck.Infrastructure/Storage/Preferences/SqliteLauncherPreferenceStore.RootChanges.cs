using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CommandDeck;

internal sealed partial class SqliteLauncherPreferenceStore : IIndexRootChangeStore
{
    public async ValueTask CommitRootsAsync( IndexRootPreferences preferences, IndexExclusionPolicy previousPolicy, IndexExclusionPolicy policy, bool reset,
        CancellationToken cancellationToken, IReadOnlyList<string>? scopeFolders = null, bool requireReindex = true )
    {
        await using var connection = await _settingsWrite( cancellationToken )
            .ConfigureAwait( false );

        // A purge can touch every file row. With the default 2 MiB cache, SQLite
        // writes the same dirty index pages to the WAL again and again. The
        // ceiling costs nothing until pages are used, and is restored after.
        using var settings = connection.CreateCommand( );
        settings.CommandText = "PRAGMA main.cache_size;";
        var cache = ( long ) settings.ExecuteScalar( )!;
        settings.CommandText = FormattableString.Invariant( $"PRAGMA main.cache_size=-{PurgeCacheKibibytes};" );
        settings.ExecuteNonQuery( );

        try
        {
            await CommitRootsCoreAsync( connection, preferences, previousPolicy, policy, reset, scopeFolders, requireReindex, cancellationToken )
                .ConfigureAwait( false );
        }
        finally
        {
            try
            {
                settings.CommandText = FormattableString.Invariant( $"PRAGMA main.cache_size={cache}; PRAGMA shrink_memory;" );
                settings.ExecuteNonQuery( );
            }
            catch ( SqliteException )
            {
                SqliteConnection.ClearPool( connection );
            }
        }
    }

    private const int PurgeCacheKibibytes = 96 * 1024;

    private const string RequireReindexSql =
        "INSERT INTO catalog_state(key, value) VALUES('reindex_required', '1') ON CONFLICT(key) DO UPDATE SET value = excluded.value;";

    public async ValueTask RequireReindexAsync( CancellationToken cancellationToken )
    {
        await using var connection = await _settingsWrite( cancellationToken )
            .ConfigureAwait( false );

        await using var command = connection.CreateCommand( );
        command.CommandText = RequireReindexSql;

        await command
            .ExecuteNonQueryAsync( cancellationToken )
            .ConfigureAwait( false );
    }

    private async ValueTask CommitRootsCoreAsync( SqliteConnection connection, IndexRootPreferences preferences, IndexExclusionPolicy previousPolicy,
        IndexExclusionPolicy policy, bool reset, IReadOnlyList<string>? scopeFolders, bool requireReindex, CancellationToken cancellationToken )
    {
        await using var transaction = ( SqliteTransaction ) await connection
            .BeginTransactionAsync( cancellationToken )
            .ConfigureAwait( false );

        if ( reset )
        {
            await ResetRowsAsync( connection, transaction, cancellationToken )
                .ConfigureAwait( false );
        }

        await WriteIndexRootsAsync( connection, transaction, preferences, cancellationToken )
            .ConfigureAwait( false );

        // Excluded folders never change which roots exist, so coverage stays.
        if ( scopeFolders is null )
        {
            await PurgeUncoveredRootsAsync( connection, transaction, policy, cancellationToken )
                .ConfigureAwait( false );
        }

        await PurgeRootPolicyAsync( connection, transaction, previousPolicy, policy, scopeFolders, cancellationToken )
            .ConfigureAwait( false );

        // An excluded folder change the watcher can rescan needs no full scan.
        if ( requireReindex )
        {
            await SqliteCatalog
                .ExecuteNonQueryAsync( connection, transaction, RequireReindexSql, cancellationToken )
                .ConfigureAwait( false );
        }

        await transaction
            .CommitAsync( cancellationToken )
            .ConfigureAwait( false );

        if ( reset )
        {
            InvalidateHiddenItems( );
        }
    }

    private static async ValueTask PurgeUncoveredRootsAsync( SqliteConnection connection, SqliteTransaction transaction, IndexExclusionPolicy policy,
        CancellationToken cancellationToken )
    {
        await SqliteCatalog
            .ExecuteNonQueryAsync( connection, transaction, "CREATE TEMP TABLE effective_root_coverage(path TEXT, lower_path TEXT, upper_path TEXT);",
                cancellationToken )
            .ConfigureAwait( false );

        var roots = policy.ResolveRoots( );
        foreach ( var (boundary, _) in roots.Where( root => roots.Count( other => other.Boundary.CanonicalRoot == root.Boundary.CanonicalRoot ) == 1 ) )
        {
            var prefix = boundary.CanonicalRoot;
            if ( !Path.EndsInDirectorySeparator( prefix ) )
            {
                prefix += Path.DirectorySeparatorChar;
            }

            await using var insert = connection.CreateCommand( );
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO effective_root_coverage VALUES($path, $lower, $upper);";
            insert.Parameters.AddWithValue( "$path", boundary.CanonicalRoot );
            insert.Parameters.AddWithValue( "$lower", prefix );
            insert.Parameters.AddWithValue( "$upper", prefix[..^1] + ( char ) (prefix[^1] + 1) );

            await insert
                .ExecuteNonQueryAsync( cancellationToken )
                .ConfigureAwait( false );
        }

        // Canonical coverage also removes rows from a root whose symlink has
        // disappeared or changed target since the last successful scan.
        const string uncovered = """
                                 source_id IN ($files, $config) AND NOT EXISTS (
                                     SELECT 1 FROM effective_root_coverage r WHERE catalog_items.path = r.path
                                         OR (catalog_items.path >= r.lower_path AND catalog_items.path < r.upper_path))
                                 """;

        await using var purge = connection.CreateCommand( );
        purge.Transaction = transaction;

        purge.CommandText = $"""
                             DELETE FROM catalog_fts WHERE rowid IN (SELECT fts_rowid FROM catalog_items WHERE {uncovered});
                             DELETE FROM catalog_items WHERE {uncovered};
                             DROP TABLE effective_root_coverage;
                             """;

        purge.Parameters.AddWithValue( "$files", SourceIds.Files );
        purge.Parameters.AddWithValue( "$config", SourceIds.Configuration );

        await purge
            .ExecuteNonQueryAsync( cancellationToken )
            .ConfigureAwait( false );
    }

    // No source content is read in the preference transaction. Retained file
    // rows keep their identity and Home coverage, with only allowed search
    // fields. Changed extraction limits require fresh content, so changed root
    // policies revoke old bodies and extracted configuration before that scan.
    private static async ValueTask PurgeRootPolicyAsync( SqliteConnection connection, SqliteTransaction transaction, IndexExclusionPolicy previousPolicy,
        IndexExclusionPolicy policy, IReadOnlyList<string>? scopeFolders, CancellationToken cancellationToken )
    {
        // A folder the new policy excludes whole loses every row below it in
        // one statement. Each path otherwise costs four statements, hundreds of
        // thousands of them for a large folder.
        List<string>? remaining = null;
        if ( scopeFolders is not null )
        {
            remaining = [];
            foreach ( var folder in scopeFolders )
            {
                if ( IsWhollyExcluded( policy, folder ) )
                {
                    await DeleteFolderRowsAsync( connection, transaction, folder, cancellationToken )
                        .ConfigureAwait( false );
                }
                else
                {
                    remaining.Add( folder );
                }
            }

            if ( remaining.Count == 0 )
            {
                return;
            }
        }

        var affected = await ReadAffectedPathsAsync( connection, transaction, remaining, cancellationToken )
            .ConfigureAwait( false );

        Dictionary<IndexRootOptions, string> identities = [];

        string Identity( IndexRootOptions options )
        {
            if ( !identities.TryGetValue( options, out var identity ) )
            {
                identity = SerializeRootPolicy( options );
                identities.Add( options, identity );
            }

            return identity;
        }

        await using var deleteCommand = CreatePurgeDeleteCommand( connection, transaction );
        await using var updateFtsCommand = CreatePurgeUpdateFtsCommand( connection, transaction );
        await using var updateItemsCommand = CreatePurgeUpdateItemsCommand( connection, transaction );

        await deleteCommand.PrepareAsync( cancellationToken ).ConfigureAwait( false );
        await updateFtsCommand.PrepareAsync( cancellationToken ).ConfigureAwait( false );
        await updateItemsCommand.PrepareAsync( cancellationToken ).ConfigureAwait( false );

        foreach ( var path in affected )
        {
            cancellationToken.ThrowIfCancellationRequested( );

            await PurgeAffectedPathAsync( path, previousPolicy, policy, Identity, deleteCommand, updateFtsCommand, updateItemsCommand, cancellationToken )
                .ConfigureAwait( false );
        }
    }

    private static async ValueTask PurgeAffectedPathAsync( string path, IndexExclusionPolicy previousPolicy, IndexExclusionPolicy policy,
        Func<IndexRootOptions, string> identity, SqliteCommand deleteCommand, SqliteCommand updateFtsCommand, SqliteCommand updateItemsCommand,
        CancellationToken cancellationToken )
    {
        var root = policy.FindRoot( path );
        var previous = previousPolicy.FindRoot( path );
        var unchangedPolicy = HasSameRootPolicy( root, previous, identity );
        var keep = IsObservedRootPath( root, policy, path );

        if ( keep && unchangedPolicy && previousPolicy.ShouldObserve( path ) )
        {
            return;
        }

        var fields = root is null ? default : FileIndexPolicyResolver.Resolve( root.Value.Options, path );
        var configKeep = keep && fields.IncludeContent && unchangedPolicy;

        if ( !keep || !configKeep )
        {
            await DeletePurgedPathAsync( deleteCommand, path, keep, configKeep, cancellationToken )
                .ConfigureAwait( false );
        }

        if ( !keep )
        {
            return;
        }

        var keepContent = fields.IncludeContent && unchangedPolicy;

        if ( !keepContent || !fields.IncludeFileName || !fields.IncludeMetadata )
        {
            await UpdatePurgedFtsAsync( updateFtsCommand, path, keepContent, fields, cancellationToken )
                .ConfigureAwait( false );
        }

        await UpdatePurgedItemAsync( updateItemsCommand, path, fields, cancellationToken )
            .ConfigureAwait( false );
    }

    private static ValueTask DeletePurgedPathAsync( SqliteCommand command, string path, bool keep, bool configKeep,
        CancellationToken cancellationToken )
    {
        command.Parameters["$path"].Value = path;
        command.Parameters["$keep"].Value = keep ? 1 : 0;
        command.Parameters["$configKeep"].Value = configKeep ? 1 : 0;

        return new ValueTask( command.ExecuteNonQueryAsync( cancellationToken ) );
    }

    private static ValueTask UpdatePurgedFtsAsync( SqliteCommand command, string path, bool keepContent, FileIndexPolicy fields,
        CancellationToken cancellationToken )
    {
        command.Parameters["$path"].Value = path;
        command.Parameters["$content"].Value = keepContent ? 1 : 0;
        command.Parameters["$title"].Value = fields.IncludeFileName ? 1 : 0;
        command.Parameters["$metadata"].Value = fields.IncludeMetadata ? 1 : 0;

        return new ValueTask( command.ExecuteNonQueryAsync( cancellationToken ) );
    }

    private static ValueTask UpdatePurgedItemAsync( SqliteCommand command, string path, FileIndexPolicy fields, CancellationToken cancellationToken )
    {
        command.Parameters["$path"].Value = path;
        command.Parameters["$title"].Value = fields.IncludeFileName ? 1 : 0;
        command.Parameters["$metadata"].Value = fields.IncludeMetadata ? 1 : 0;
        command.Parameters["$policy"].Value = SerializeFieldProvenance( fields );

        return new ValueTask( command.ExecuteNonQueryAsync( cancellationToken ) );
    }

    private static SqliteCommand CreatePurgeDeleteCommand( SqliteConnection connection, SqliteTransaction transaction )
    {
        var command = connection.CreateCommand( );
        command.Transaction = transaction;

        command.CommandText = """
                              DELETE FROM catalog_fts WHERE rowid IN (
                                  SELECT fts_rowid FROM catalog_items WHERE path = $path
                                  AND ((source_id = $config AND $configKeep = 0) OR (source_id = $files AND $keep = 0)));
                              DELETE FROM catalog_items WHERE path = $path
                                  AND ((source_id = $config AND $configKeep = 0) OR (source_id = $files AND $keep = 0));
                              """;

        command.Parameters.Add( "$path", SqliteType.Text );
        command.Parameters.AddWithValue( "$files", SourceIds.Files );
        command.Parameters.AddWithValue( "$config", SourceIds.Configuration );
        command.Parameters.Add( "$keep", SqliteType.Integer );
        command.Parameters.Add( "$configKeep", SqliteType.Integer );

        return command;
    }

    private static SqliteCommand CreatePurgeUpdateFtsCommand( SqliteConnection connection, SqliteTransaction transaction )
    {
        var command = connection.CreateCommand( );
        command.Transaction = transaction;

        command.CommandText = """
                              UPDATE catalog_fts SET body = CASE WHEN $content THEN body ELSE '' END,
                                  title = CASE WHEN $title THEN title ELSE '' END,
                                  subtitle = CASE WHEN $metadata THEN subtitle ELSE '' END,
                                  path = CASE WHEN $metadata THEN path ELSE '' END
                              WHERE rowid IN (SELECT fts_rowid FROM catalog_items WHERE path = $path AND source_id = $files);
                              """;

        command.Parameters.Add( "$path", SqliteType.Text );
        command.Parameters.AddWithValue( "$files", SourceIds.Files );
        command.Parameters.Add( "$content", SqliteType.Integer );
        command.Parameters.Add( "$title", SqliteType.Integer );
        command.Parameters.Add( "$metadata", SqliteType.Integer );

        return command;
    }

    private static SqliteCommand CreatePurgeUpdateItemsCommand( SqliteConnection connection, SqliteTransaction transaction )
    {
        var command = connection.CreateCommand( );
        command.Transaction = transaction;

        command.CommandText = """
                              UPDATE catalog_items SET title_in_search = title_in_search AND $title,
                                  metadata_in_search = metadata_in_search AND $metadata,
                                  index_policy_json = $policy
                              WHERE path = $path AND source_id = $files
                                AND (title_in_search <> (title_in_search AND $title)
                                  OR metadata_in_search <> (metadata_in_search AND $metadata)
                                  OR index_policy_json IS NOT $policy);
                              """;

        command.Parameters.Add( "$path", SqliteType.Text );
        command.Parameters.AddWithValue( "$files", SourceIds.Files );
        command.Parameters.Add( "$title", SqliteType.Integer );
        command.Parameters.Add( "$metadata", SqliteType.Integer );
        command.Parameters.Add( "$policy", SqliteType.Text );

        return command;
    }

    // An indexed folder at or below the excluded one keeps its own policy, so
    // its rows are judged one by one.
    private static bool IsWhollyExcluded( IndexExclusionPolicy policy, string folder )
    {
        return !policy.ShouldObserve( folder ) && !policy
            .ResolveRoots( )
            .Any( root => ExcludedFolderPaths.IsSameOrDescendant( folder, root.Boundary.LexicalRoot )
                || ExcludedFolderPaths.IsSameOrDescendant( folder, root.Boundary.CanonicalRoot ) );
    }

    private static async ValueTask DeleteFolderRowsAsync( SqliteConnection connection, SqliteTransaction transaction, string folder,
        CancellationToken cancellationToken )
    {
        const string below = "+source_id IN ($files, $config) AND (path = $folder OR (path >= $lower AND path < $upper))";
        var prefix = FolderPrefix( folder );
        await using var command = connection.CreateCommand( );
        command.Transaction = transaction;
        command.CommandText = $"""
                               DELETE FROM catalog_fts WHERE rowid IN (SELECT fts_rowid FROM catalog_items WHERE {below});
                               DELETE FROM catalog_items WHERE {below};
                               """;

        command.Parameters.AddWithValue( "$files", SourceIds.Files );
        command.Parameters.AddWithValue( "$config", SourceIds.Configuration );
        command.Parameters.AddWithValue( "$folder", folder );
        command.Parameters.AddWithValue( "$lower", prefix );
        command.Parameters.AddWithValue( "$upper", prefix[..^1] + ( char ) (prefix[^1] + 1) );

        await command
            .ExecuteNonQueryAsync( cancellationToken )
            .ConfigureAwait( false );
    }

    // Every file and configuration row, or only those at or below the scope
    // folders: the folder itself and the range of paths that start with "folder/".
    private static async ValueTask<List<string>> ReadAffectedPathsAsync( SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<string>? scopeFolders, CancellationToken cancellationToken )
    {
        List<string> affected = [];
        var ranges = scopeFolders ?? [""];

        foreach ( var folder in ranges )
        {
            await using var paths = connection.CreateCommand( );
            paths.Transaction = transaction;
            paths.CommandText = CreateAffectedPathsQuery( scopeFolders is not null );
            paths.Parameters.AddWithValue( "$files", SourceIds.Files );
            paths.Parameters.AddWithValue( "$config", SourceIds.Configuration );

            if ( scopeFolders is not null )
            {
                var prefix = FolderPrefix( folder );
                paths.Parameters.AddWithValue( "$folder", folder );
                paths.Parameters.AddWithValue( "$lower", prefix );
                paths.Parameters.AddWithValue( "$upper", prefix[..^1] + ( char ) (prefix[^1] + 1) );
            }

            await using var reader = await paths
                .ExecuteReaderAsync( cancellationToken )
                .ConfigureAwait( false );

            while ( await reader
                       .ReadAsync( cancellationToken )
                       .ConfigureAwait( false ) )
            {
                affected.Add( reader.GetString( 0 ) );
            }
        }

        return affected
            .Distinct( StringComparer.Ordinal )
            .ToList( );
    }

    private static string CreateAffectedPathsQuery( bool scoped )
    {
        if ( !scoped )
        {
            return "SELECT DISTINCT path FROM catalog_items WHERE +source_id IN ($files, $config);";
        }

        return """
               SELECT DISTINCT path FROM catalog_items
               WHERE +source_id IN ($files, $config) AND (path = $folder OR (path >= $lower AND path < $upper));
               """;
    }

    private static string SerializeFieldProvenance( FileIndexPolicy fields )
    {
        if ( fields.Provenance is null )
        {
            return "[]";
        }

        return CatalogPolicyStorage.Encode( fields.Provenance.ToList( ) );
    }

    private static string SerializeRootPolicy( IndexRootOptions options )
    {
        return JsonSerializer.Serialize( options with { Path = IndexRootPaths.Normalize( options.Path ) }, CommandDeckJsonContext.Default.IndexRootOptions );
    }

    private static bool HasSameRootPolicy( (CanonicalPathBoundary Boundary, IndexRootOptions Options)? root,
        (CanonicalPathBoundary Boundary, IndexRootOptions Options)? previous, Func<IndexRootOptions, string> identity )
    {
        return root is not null &&
               previous is not null &&
               root.Value.Boundary.CanonicalRoot == previous.Value.Boundary.CanonicalRoot &&
               identity( root.Value.Options ) == identity( previous.Value.Options );
    }

    private static string FolderPrefix( string folder )
    {
        var trimmed = Path.TrimEndingDirectorySeparator( folder );

        return Path.EndsInDirectorySeparator( trimmed ) ? trimmed : trimmed + Path.DirectorySeparatorChar;
    }

    private static bool IsObservedRootPath( (CanonicalPathBoundary Boundary, IndexRootOptions Options)? root, IndexExclusionPolicy policy, string path )
    {
        return root is not null && policy.ShouldObserve( path );
    }
}
