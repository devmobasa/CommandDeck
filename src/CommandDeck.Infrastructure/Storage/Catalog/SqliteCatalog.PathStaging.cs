using Microsoft.Data.Sqlite;

namespace CommandDeck;

// Compare complete catalog and search projections before spilling any payload.
// The coordinator serializes catalog changes. Readers keep the old generation
// until removals, updates and inserts commit together.
public sealed partial class SqliteCatalog : IStagedPathChangeStore
{
    internal IndexWriteBudget WriteBudget { get; } = new( );
    private readonly object _metricsLock = new( );
    private IndexPublication _publication = new( );
    internal IndexPublication Publication { get { lock ( _metricsLock ) { return _publication; } } }

    private const string StagedPathItems = "staged_path_items";
    private const string StagedPathSearchRows = "staged_path_fts";

    async ValueTask<long> IStagedPathChangeStore.ReplacePathsAsync( IReadOnlyList<StagedPathChange> changes, CancellationToken cancellationToken )
    {
        ArgumentNullException.ThrowIfNull( changes );

        if ( changes.Count == 0 )
        {
            return 0;
        }

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        // Declared first so it is dropped after the interrupt is unregistered: a
        // late interrupt cannot cut the cleanup short.
        await using var stage = new GenerationStage( connection, PublicationObserver );

        if ( changes.Any( static change => change.ScanDirectory ) )
        {
            stage.ReserveDirectoryCache( );
        }

        // A rescan of a large folder deletes and copies many rows in single
        // statements; shutdown interrupts them instead of waiting them out.
        using var interrupt = InterruptOnCancellation( connection, cancellationToken );

        try
        {
            return await ReplaceStagedPathsAsync( connection, changes, cancellationToken )
                .ConfigureAwait( false );
        }
        catch ( SqliteException exception ) when ( WasInterrupted( exception, cancellationToken ) )
        {
            throw new OperationCanceledException( "The catalog update was cancelled.", exception, cancellationToken );
        }
    }

    internal const string CreateRemovalsSql = "CREATE TEMP TABLE staged_removals(search_id INTEGER PRIMARY KEY, item_id TEXT);";
    internal const string DeleteSearchSql = "DELETE FROM catalog_fts WHERE rowid IN (SELECT search_id FROM temp.staged_removals);";

    private static readonly string UpdateAssignments = string.Join( ", ", CatalogItemColumns.Split( ',', StringSplitOptions.TrimEntries )
        .Skip( 1 ).Select( static field => $"{field}=excluded.{field}" ) );

    private static readonly string PublishItemSql = $"""
        INSERT INTO catalog_items({CatalogItemColumns})
        SELECT {CatalogItemFields}, coalesce(existing_search, fts_rowid + $base)
        FROM temp.staged_path_items WHERE true ORDER BY stable_id
        ON CONFLICT(stable_id) DO UPDATE SET {UpdateAssignments};
        """;

    private const string PublishSearchSql = $"""
        INSERT INTO catalog_fts(rowid, {CatalogSearchColumns})
        SELECT rowid + $base, {CatalogSearchColumns} FROM temp.staged_path_fts ORDER BY rowid;
        """;

    private async ValueTask<long> ReplaceStagedPathsAsync( SqliteConnection connection, IReadOnlyList<StagedPathChange> changes,
        CancellationToken cancellationToken )
    {
        using var command = connection.CreateCommand( );
        command.CommandText = CreateRowStageSql( StagedPathItems, StagedPathSearchRows, byChange: true ) + CreateRemovalsSql;
        command.ExecuteNonQuery( );
        var baseline = TemporaryBytes( command );
        var stagingStarted = Environment.TickCount64;
        var waited = WriteBudget.Waited + _writeWindow.Waited;
        var stageStart = _writeWindow.Charged;
        PathDelta delta = new( changes[0].Background ? WriteBudget : null, changes[0].Recovery, changes[0].Background ? _writeWindow : null );

        await using var stager = await RowStager.CreateAsync( connection, StagedPathItems, StagedPathSearchRows, byChange: true, cancellationToken )
            .ConfigureAwait( false );
        using var remove = connection.CreateCommand( );
        remove.CommandText = "INSERT OR IGNORE INTO temp.staged_removals VALUES($search, $item);";
        AddParameters( remove, "$search", "$item" );
        remove.Prepare( );

        await ComparePathsAsync( connection, changes, stager, remove, delta, cancellationToken ).ConfigureAwait( false );
        await StageRemovalsAsync( connection, changes, remove, delta, cancellationToken ).ConfigureAwait( false );
        var stageBytes = TemporaryBytes( command ) - baseline;
        var staging = Environment.TickCount64 - stagingStarted;
        var stageWritten = _writeWindow.Charged - stageStart;
        ObservePhase( connection, "stage-end" );
        var estimate = Math.Max( stageBytes, WriteBudget.Estimate( delta.Inserted, delta.Updated, delta.Removed ) );
        // The temporary removal set stores links only. It can represent a
        // much larger payload than its own page count, even for one rename.
        if ( changes[0].Background && delta.SearchMutations > 0 && (delta.Updated > 0 || delta.Removed > 0) )
        {
            command.CommandText = """
                SELECT coalesce(sum(length(CAST(f.body AS BLOB))+length(CAST(f.config_keys AS BLOB))),0)
                FROM temp.staged_removals r CROSS JOIN catalog_fts f ON f.rowid=r.search_id;
                """;
            var retiring = ( long ) command.ExecuteScalar( )!;
            estimate = Math.Max( estimate, stageBytes + retiring );
        }

        var result = new PublicationCost( );
        if ( stager.Count > 0 || delta.Removed > 0 )
        {
            await delta.PaceAsync( estimate + delta.UnchargedStageBytes, cancellationToken ).ConfigureAwait( false );
            result = await PublishStagedDeltaAsync( connection, delta, estimate, changes[0].Background, cancellationToken ).ConfigureAwait( false );
        }

        lock ( _metricsLock )
        {
            var previous = _publication;
            _publication = previous with
            {
                DirectoryScans = previous.DirectoryScans + changes.Count( static change => change.ScanDirectory ),
                Inspected = previous.Inspected + delta.Inspected,
                Unchanged = previous.Unchanged + delta.Unchanged,
                Inserted = previous.Inserted + delta.Inserted,
                Updated = previous.Updated + delta.Updated,
                Removed = previous.Removed + delta.Removed,
                SearchMutations = previous.SearchMutations + delta.SearchMutations,
                StageBytes = previous.StageBytes + stageBytes,
                StagedItems = previous.StagedItems + stager.Count,
                TransactionMilliseconds = previous.TransactionMilliseconds + result.Duration,
                WalPagesWritten = previous.WalPagesWritten + result.Pages,
                CacheSpills = previous.CacheSpills + result.Spills,
                StagingMilliseconds = previous.StagingMilliseconds + staging,
                EstimatedWalBytes = previous.EstimatedWalBytes + estimate,
                RecoveryBatches = previous.RecoveryBatches + (changes[0].Recovery ? 1 : 0),
                StageWrittenBytes = previous.StageWrittenBytes + stageWritten,
                PacingMilliseconds = previous.PacingMilliseconds + WriteBudget.Waited + _writeWindow.Waited - waited
            };
        }

        return delta.Inspected;
    }

    private static int CacheWrites( SqliteConnection connection )
    {
        SQLitePCL.raw.sqlite3_db_status( connection.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_WRITE, out var writes, out _, 0 );

        return writes;
    }

    private static long TemporaryBytes( SqliteCommand command )
    {
        command.CommandText = "PRAGMA temp.freelist_count;";
        var free = ( long ) command.ExecuteScalar( )!;
        command.CommandText = "SELECT page_count * page_size FROM pragma_page_count('temp'), pragma_page_size('temp');";
        var size = ( long ) command.ExecuteScalar( )!;
        command.CommandText = "PRAGMA temp.page_size;";

        return size - free * ( long ) command.ExecuteScalar( )!;
    }

    // Only integer identities survive enumeration. Same-size replacements, policy
    // transitions and configuration rows all go through the same comparison.
    private sealed class PathDelta( IndexWriteBudget? budget, bool recovery, CatalogWriteVfs.Window? window )
    {
        public CatalogWriteVfs.Window? Window => window;
        public bool Background => budget is not null;
        public long UnchargedStageBytes { get; private set; }

        public ValueTask PaceAsync( long bytes, CancellationToken token ) =>
            budget?.PaceAsync( bytes, recovery, token ) ?? ValueTask.CompletedTask;

        public void ChargeExcess( long bytes )
        {
            if ( bytes > 0 )
            {
                budget?.Reserve( Environment.TickCount64, bytes, recovery, busy: false );
            }
        }

        public ValueTask StageAsync( long bytes, CancellationToken token )
        {
            UnchargedStageBytes += bytes;
            if ( UnchargedStageBytes < 256 * 1024 )
            {
                return ValueTask.CompletedTask;
            }

            var charge = UnchargedStageBytes;
            UnchargedStageBytes = 0;

            return PaceAsync( charge, token );
        }

        public HashSet<long> Seen { get; } = [];
        public long Inspected;
        public long Unchanged;
        public long Inserted;
        public long Updated;
        public long Removed;
        public long SearchMutations;
    }

    private static SqliteCommand CreateComparison( SqliteConnection connection )
    {
        var command = connection.CreateCommand( );
        command.CommandText = """
            SELECT i.fts_rowid,
              (i.kind, i.title, i.subtitle, i.path, i.icon, i.payload_json, i.size_bytes,
               i.modified_unix_ms, i.provider_id, i.startup_wm_class, i.source_id,
               i.extractor_version, i.index_policy_json, i.title_in_search, i.metadata_in_search)
              IS ($kind, $title, $subtitle, $path, $icon, $payload_json, $size_bytes,
                  $modified_unix_ms, $provider_id, $startup_wm_class, $source_id,
                  $extractor_version, $index_policy_json, $title_in_search, $metadata_in_search),
              (f.stable_id, f.kind, f.source_id, f.title, f.subtitle, f.path, f.body, f.config_keys)
              IS ($stable_id, $kind, $source_id, $search_title, $search_subtitle, $search_path, $body, $config_keys)
            FROM catalog_items i LEFT JOIN catalog_fts f ON f.rowid=i.fts_rowid
            WHERE i.stable_id=$stable_id;
            """;
        AddParameters( command, "$stable_id", "$kind", "$title", "$subtitle", "$path", "$icon", "$payload_json", "$size_bytes",
            "$modified_unix_ms", "$provider_id", "$startup_wm_class", "$source_id", "$extractor_version", "$index_policy_json",
            "$title_in_search", "$metadata_in_search", "$search_title", "$search_subtitle", "$search_path", "$body", "$config_keys" );
        command.Prepare( );

        return command;
    }

    private static async ValueTask ComparePathsAsync( SqliteConnection connection, IReadOnlyList<StagedPathChange> changes, RowStager stager,
        SqliteCommand remove, PathDelta delta, CancellationToken cancellationToken )
    {
        using var compare = CreateComparison( connection );
        using var batch = new StageBatch( connection, compare, remove, stager, delta.Window );
        Dictionary<string, int> last = new( StringComparer.Ordinal );
        Dictionary<string, int> subtrees = new( StringComparer.Ordinal );
        for ( var i = 0; i < changes.Count; i++ )
        {
            var change = changes[i];
            ArgumentException.ThrowIfNullOrEmpty( change.Path );
            last[change.Path] = i;
            if ( change.RemoveDescendants )
            {
                subtrees[Path.TrimEndingDirectorySeparator( change.Path )] = i;
            }
        }

        for ( var index = 0; index < changes.Count; index++ )
        {
            var change = changes[index];
            var prefix = PathPrefix( change.Path );
            HashSet<string>? shadowed = null;
            await foreach ( var item in change.Items.WithCancellation( cancellationToken ).ConfigureAwait( false ) )
            {
                cancellationToken.ThrowIfCancellationRequested( );
                if ( IsOutsidePathChange( item.Path, change.Path, change.RemoveDescendants, prefix ) )
                {
                    throw new InvalidOperationException( "An incremental catalog item must belong to its path change." );
                }

                // Later changes replace the covered part of an earlier stream.
                if ( index + 1 < changes.Count && Superseded( item.Path!, index, last, subtrees ) )
                {
                    if ( (shadowed ??= new( StringComparer.Ordinal )).Add( item.StableId ) )
                    {
                        delta.Inspected++;
                    }

                    continue;
                }

                if ( delta.Inspected % 512 == 0 )
                {
                    await delta.PaceAsync( 0, cancellationToken ).ConfigureAwait( false );
                }

                await CompareItemAsync( compare, item, stager, remove, delta, batch, cancellationToken ).ConfigureAwait( false );
            }
        }

        batch.Finish( );
    }

    private static bool Superseded( string path, int index, Dictionary<string, int> last, Dictionary<string, int> subtrees )
    {
        if ( last.GetValueOrDefault( path ) > index )
        {
            return true;
        }

        if ( subtrees.Count > 0 )
        {
            for ( var parent = Path.GetDirectoryName( path ); parent is not null; parent = Path.GetDirectoryName( parent ) )
            {
                if ( subtrees.GetValueOrDefault( parent ) > index )
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void BindComparison( SqliteCommand compare, IndexedItem item )
    {
        BindItem( compare, item );
        compare.Parameters["$search_title"].Value = SearchTitle( item.Title, item.IncludeTitleInSearch );
        compare.Parameters["$search_subtitle"].Value = SearchMetadata( item.Subtitle, item.IncludeMetadataInSearch );
        compare.Parameters["$search_path"].Value = SearchMetadata( item.Path, item.IncludeMetadataInSearch );
        compare.Parameters["$body"].Value = item.Body ?? string.Empty;
        compare.Parameters["$config_keys"].Value = item.ConfigKeys ?? string.Empty;
    }

    private static async ValueTask CompareItemAsync( SqliteCommand compare, IndexedItem item, RowStager stager, SqliteCommand remove,
        PathDelta delta, StageBatch batch, CancellationToken cancellationToken )
    {
        BindComparison( compare, item );
        long? keep = null;
        bool existing;
        using ( var reader = compare.ExecuteReader( ) )
        {
            existing = reader.Read( );
            if ( existing )
            {
                if ( !reader.IsDBNull( 0 ) && !delta.Seen.Add( reader.GetInt64( 0 ) ) )
                {
                    return;
                }

                if ( reader.GetBoolean( 2 ) )
                {
                    if ( reader.GetBoolean( 1 ) )
                    {
                        delta.Unchanged++;
                        delta.Inspected++;

                        return;
                    }

                    keep = reader.GetInt64( 0 );
                }
                else if ( !reader.IsDBNull( 0 ) )
                {
                    batch.Reserve( 128 );
                    StageRemoval( remove, reader.GetInt64( 0 ), null, delta );
                }
            }
        }

        var bytes = StageEstimate( item, keep is null );
        batch.Reserve( bytes );

        await delta.StageAsync( bytes, cancellationToken ).ConfigureAwait( false );
        if ( stager.Stage( item, delta.Window, keep, cancellationToken ) )
        {
            delta.Inspected++;
            delta.Updated += existing ? 1 : 0;
            delta.Inserted += existing ? 0 : 1;
            delta.SearchMutations += keep is null ? 1 : 0;
        }
    }

    private static async ValueTask StageRemovalsAsync( SqliteConnection connection, IReadOnlyList<StagedPathChange> changes, SqliteCommand remove,
        PathDelta delta, CancellationToken cancellationToken )
    {
        const int removalBatchLimit = 2048;
        using var command = CreatePathCandidatesCommand( connection );
        command.Prepare( );
        List<(long SearchId, string ItemId)> pending = [];

        foreach ( var change in changes )
        {
            var scope = new IndexedPathChange { Path = change.Path, RemoveDescendants = change.RemoveDescendants };
            BindPathRemoval( command, scope, PathPrefix( change.Path ) );

            using ( var reader = command.ExecuteReader( ) )
            {
                while ( reader.Read( ) )
                {
                    cancellationToken.ThrowIfCancellationRequested( );
                    if ( reader.IsDBNull( 0 ) )
                    {
                        continue;
                    }

                    var id = reader.GetInt64( 0 );
                    if ( !delta.Seen.Contains( id ) && change.Preserve?.Invoke( reader.GetString( 2 ) ) != true )
                    {
                        var itemId = reader.GetString( 1 );
                        var bytes = Math.Max( 128, 24 + System.Text.Encoding.UTF8.GetByteCount( itemId ) );
                        await delta.StageAsync( bytes, cancellationToken )
                            .ConfigureAwait( false );
                        pending.Add( (id, itemId) );
                    }
                }
            }

            if ( pending.Count >= removalBatchLimit )
            {
                FlushPendingRemovals( connection, remove, pending, delta );
            }
        }

        FlushPendingRemovals( connection, remove, pending, delta );
    }

    private static void FlushPendingRemovals( SqliteConnection connection, SqliteCommand remove, List<(long SearchId, string ItemId)> pending,
        PathDelta delta )
    {
        if ( pending.Count == 0 )
        {
            return;
        }

        using var transaction = connection.BeginTransaction( deferred: true );
        remove.Transaction = transaction;

        try
        {
            foreach ( var (searchId, itemId) in pending )
            {
                StageRemoval( remove, searchId, itemId, delta );
            }

            using var scope = delta.Window is null ? default : delta.Window.Enter( );
            transaction.Commit( );
        }
        finally
        {
            remove.Transaction = null;
            pending.Clear( );
        }
    }

    private static void StageRemoval( SqliteCommand remove, long search, string? item, PathDelta delta )
    {
        remove.Parameters["$search"].Value = search;
        remove.Parameters["$item"].Value = ( object? ) item ?? DBNull.Value;
        using var scope = delta.Window is null ? default : delta.Window.Enter( );
        if ( remove.ExecuteNonQuery( ) > 0 )
        {
            delta.SearchMutations++;
            delta.Removed += item is null ? 0 : 1;
        }
    }

    private static string PathPrefix( string path ) => Path.EndsInDirectorySeparator( path ) ? path : path + Path.DirectorySeparatorChar;
}
