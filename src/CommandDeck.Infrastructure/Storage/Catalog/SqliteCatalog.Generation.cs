using System.Globalization;
using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    private const string StagedCatalogItems = "staged_catalog_items";
    private const string StagedCatalogSearchRows = "staged_catalog_fts";
    private const int GenerationProgressInterval = 100;

    public ValueTask ReplaceAllAsync( IAsyncEnumerable<IndexedItem> items, IProgress<IndexProgress>? progress, CancellationToken cancellationToken ) =>
        ReplaceGenerationAsync( items, static ( ) => [], static ( ) => [], progress, cancellationToken );

    public ValueTask ReplaceGenerationAsync( IAsyncEnumerable<IndexedItem> items, Func<IReadOnlyList<IndexExclusionDiagnostic>> diagnostics,
        IProgress<IndexProgress>? progress, CancellationToken cancellationToken ) =>
        ReplaceGenerationAsync( items, diagnostics, static ( ) => [], progress, cancellationToken );

    public ValueTask ReplaceGenerationAsync( IAsyncEnumerable<IndexedItem> items, Func<IReadOnlyList<IndexExclusionDiagnostic>> diagnostics,
        Func<IReadOnlyList<IndexWorkItem>> workItems, IProgress<IndexProgress>? progress, CancellationToken cancellationToken ) =>
        ReplaceGenerationAsync( items, diagnostics, workItems, progress, background: false, cancellationToken );

    internal async ValueTask ReplaceGenerationAsync( IAsyncEnumerable<IndexedItem> items, Func<IReadOnlyList<IndexExclusionDiagnostic>> diagnostics,
        Func<IReadOnlyList<IndexWorkItem>> workItems, IProgress<IndexProgress>? progress, bool background, CancellationToken cancellationToken )
    {
        ArgumentNullException.ThrowIfNull( diagnostics );
        ArgumentNullException.ThrowIfNull( workItems );

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        var started = Environment.TickCount64;
        var charged = _writeWindow.Charged;
        var paced = WriteBudget.Waited + _writeWindow.Waited;
        PathDelta budget = new( WriteBudget, recovery: true, _writeWindow );
        await using var stage = new GenerationStage( connection );
        using var settings = connection.CreateCommand( );
        var cache = ReadSetting( settings, "PRAGMA main.cache_size;" );
        var pageSize = ReadSetting( settings, "PRAGMA main.page_size;" );
        using var interrupt = InterruptOnCancellation( connection, cancellationToken );
        try
        {
            stage.ReserveDirectoryCache( );
            var count = await StageGenerationAsync( connection, items, budget, progress, cancellationToken ).ConfigureAwait( false );
            var stageBytes = TemporaryBytes( settings );
            var staged = _writeWindow.Charged - charged;
            var staging = Environment.TickCount64 - started;
            var estimate = Math.Max( stageBytes, count * 1024 );
            await budget.PaceAsync( estimate + budget.UnchargedStageBytes, cancellationToken ).ConfigureAwait( false );
            var diagnosticSnapshot = diagnostics( );
            var workSnapshot = workItems( );
            Interlocked.Increment( ref _publishing );
            try
            {
                ReservePublicationCache( settings, estimate, generation: true );
                await BeginPublicationAsync( connection, cancellationToken ).ConfigureAwait( false );
                var before = CacheWrites( connection );
                var spills = CacheSpills( connection );
                var publishing = Environment.TickCount64;
                charged = _writeWindow.Charged;
                try
                {
                    await CommitGenerationAsync( connection, diagnosticSnapshot, workSnapshot, cancellationToken ).ConfigureAwait( false );
                }
                finally
                {
                    await FinishPublicationAsync( ).ConfigureAwait( false );
                }

                var duration = Environment.TickCount64 - publishing;
                var pages = Math.Max( 0, CacheWrites( connection ) - before );
                var written = _writeWindow.Charged - charged;
                spills = Math.Max( 0, CacheSpills( connection ) - spills );
                interrupt.Dispose( );
                await InvalidateFileHandlersAsync( ).ConfigureAwait( false );
                var checkpointStart = Environment.TickCount64;
                charged = _writeWindow.Charged;
                await FinishGenerationCheckpointAsync( connection, budget, pages * pageSize + Math.Max( 0, written - estimate ), cancellationToken )
                    .ConfigureAwait( false );

                lock ( _metricsLock )
                {
                    var previous = _publication;
                    _publication = previous with
                    {
                        Generations = previous.Generations + 1,
                        LastGenerationKind = background ? "automatic" : "manual",
                        GenerationItems = previous.GenerationItems + count,
                        GenerationStageBytes = previous.GenerationStageBytes + stageBytes,
                        GenerationStageWrittenBytes = previous.GenerationStageWrittenBytes + staged,
                        GenerationStagingMilliseconds = previous.GenerationStagingMilliseconds + staging,
                        GenerationTransactionMilliseconds = previous.GenerationTransactionMilliseconds + duration,
                        GenerationWalPages = previous.GenerationWalPages + pages,
                        GenerationPublicationBytes = previous.GenerationPublicationBytes + written,
                        GenerationCacheSpills = previous.GenerationCacheSpills + spills,
                        GenerationCheckpointMilliseconds = previous.GenerationCheckpointMilliseconds + Environment.TickCount64 - checkpointStart,
                        GenerationCheckpointBytes = previous.GenerationCheckpointBytes + _writeWindow.Charged - charged,
                        GenerationPacingMilliseconds = previous.GenerationPacingMilliseconds + WriteBudget.Waited + _writeWindow.Waited - paced
                    };
                }
            }
            finally
            {
                interrupt.Dispose( );
                Interlocked.Decrement( ref _publishing );
                RestorePageCache( settings, cache );
            }
        }
        catch ( SqliteException exception ) when ( WasInterrupted( exception, cancellationToken ) )
        {
            throw new OperationCanceledException( "The catalog generation was cancelled.", exception, cancellationToken );
        }
    }

    private async ValueTask<long> StageGenerationAsync( SqliteConnection connection, IAsyncEnumerable<IndexedItem> items,
        PathDelta budget, IProgress<IndexProgress>? progress, CancellationToken cancellationToken )
    {
        ForgetPublishedDiagnostics( );

        await using ( var createStage = connection.CreateCommand( ) )
        {
            // The connection-local tables spill to disk without holding the main
            // database writer lock while discovery and extraction await I/O.
            createStage.CommandText = CreateRowStageSql( StagedCatalogItems, StagedCatalogSearchRows, byChange: false );

            await createStage
                .ExecuteNonQueryAsync( cancellationToken )
                .ConfigureAwait( false );
        }

        // Each staged item and its search row share one generation-local number,
        // which becomes the published search rowid.
        await using var stager = await RowStager
            .CreateAsync( connection, StagedCatalogItems, StagedCatalogSearchRows, byChange: false, cancellationToken )
            .ConfigureAwait( false );

        using var batch = new StageBatch( connection, null, null, stager, _writeWindow );
        long indexed = 0;

        await foreach ( var item in items
                           .WithCancellation( cancellationToken )
                           .ConfigureAwait( false ) )
        {
            var bytes = StageEstimate( item, search: true );
            await budget.StageAsync( bytes, cancellationToken ).ConfigureAwait( false );
            batch.Reserve( bytes );
            stager.Stage( item, _writeWindow, null, cancellationToken );
            indexed++;

            if ( indexed % GenerationProgressInterval == 0 )
            {
                progress?.Report( new IndexProgress { Stage = IndexProgressStages.Write, Indexed = indexed, CurrentPath = item.Path } );
            }
        }

        batch.Finish( );

        // Full generations never look up keys during enumeration. Repeated
        // random inserts into a growing unique index would journal its pages
        // again for each TEMP batch. Sort once and check uniqueness before
        // acquiring the main writer. Path deltas need the index throughout.
        cancellationToken.ThrowIfCancellationRequested( );
        using var identity = connection.CreateCommand( );
        identity.CommandText = StageIdentityIndex( StagedCatalogItems );
        using var limit = _writeWindow.Enter( );
        identity.ExecuteNonQuery( );
        return indexed;
    }

    private async ValueTask CommitGenerationAsync( SqliteConnection connection, IReadOnlyList<IndexExclusionDiagnostic> diagnosticSnapshot,
        IReadOnlyList<IndexWorkItem> workItemSnapshot, CancellationToken cancellationToken )
    {
        cancellationToken.ThrowIfCancellationRequested( );
        using var writer = MeasureWriter( connection );
        var transaction = writer.Transaction;
        ObservePhase( connection, "generation-writer" );
        using ( var command = connection.CreateCommand( ) )
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                {RecreateCatalogFtsSql}
                {ClearCatalogItemsSql}
                {CopyStagedRowsSql( StagedCatalogItems, StagedCatalogSearchRows )}
                INSERT INTO catalog_state(key, value) VALUES('reindex_required', '0')
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            using var limit = _writeWindow.Enter( );
            command.ExecuteNonQuery( );
        }

        await ReplaceExclusionDiagnosticsAsync( connection, transaction, diagnosticSnapshot, cancellationToken )
            .ConfigureAwait( false );

        await ReplaceIndexWorkItemsAsync( connection, transaction, workItemSnapshot, cancellationToken )
            .ConfigureAwait( false );

        if ( _configuredQuicklinks is not null )
        {
            var quicklinks = await ReadQuicklinksAsync( connection, transaction, null, cancellationToken )
                .ConfigureAwait( false );

            await PublishQuicklinksAsync( connection, transaction, quicklinks.Quicklinks, cancellationToken )
                .ConfigureAwait( false );
        }

        // The scheduled maintenance worker merges FTS segments in bounded
        // steps. A full optimize here would rewrite them under the same lock.
        cancellationToken.ThrowIfCancellationRequested( );
        using ( _writeWindow.Enter( ) )
        {
            transaction.Commit( );
        }

        Interlocked.Increment( ref _searchRevision );
        // The next incremental batch republishes the same diagnostics.
        RememberPublishedDiagnostics( diagnosticSnapshot );
    }

    private async ValueTask FinishGenerationCheckpointAsync( SqliteConnection connection, PathDelta budget, long bytes, CancellationToken token )
    {
        try
        {
            await budget.PaceAsync( bytes, token ).ConfigureAwait( false );
        }
        catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
        {
            // The generation committed. Hand the copy back to the owner.
            ScheduleCheckpointRetry( );
            return;
        }

        TruncateWriteAheadLog( connection );
    }

    private void TruncateWriteAheadLog( SqliteConnection connection )
    {
        // Copy without a writer lock. Only reclaim space after PASSIVE
        // drained the WAL. Never wait here for a pinned older generation.
        using var limit = _writeWindow.Enter( );
        if ( CheckpointState( connection, copy: true ) is not { Busy: false, Remaining: 0 } )
        {
            ScheduleCheckpointRetry( );
            return;
        }

        using var command = connection.CreateCommand( );
        var busyTimeout = ReadSetting( command, "PRAGMA busy_timeout;" );
        try
        {
            command.CommandText = "PRAGMA busy_timeout=0; PRAGMA main.wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery( );
        }
        finally
        {
            try
            {
                command.CommandText = string.Create( CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={busyTimeout};" );
                command.ExecuteNonQuery( );
            }
            catch ( SqliteException )
            {
                SqliteConnection.ClearPool( connection );
            }
        }
    }

    private async ValueTask ReplaceIndexWorkItemsAsync( SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<IndexWorkItem> workItems, CancellationToken cancellationToken )
    {
        using ( var delete = connection.CreateCommand( ) )
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM index_work_items;";
            using var limit = _writeWindow.Enter( );
            delete.ExecuteNonQuery( );
        }

        await using var insert = connection.CreateCommand( );
        insert.Transaction = transaction;

        insert.CommandText = """
                             INSERT INTO index_work_items(
                                 id, state, root, relative_path, reason, updated_unix_ms)
                             VALUES(
                                 $id, $state, $root, $relative_path, $reason, $updated_unix_ms);
                             """;

        AddParameters( insert, "$id", "$state", "$root", "$relative_path", "$reason",
            "$updated_unix_ms" );

        await insert
            .PrepareAsync( cancellationToken )
            .ConfigureAwait( false );

        foreach ( var item in workItems )
        {
            insert.Parameters["$id"].Value = item.Id;
            insert.Parameters["$state"].Value = item.State;
            insert.Parameters["$root"].Value = item.Root;
            insert.Parameters["$relative_path"].Value = item.RelativePath;
            insert.Parameters["$reason"].Value = item.Reason;
            insert.Parameters["$updated_unix_ms"].Value = item.UpdatedUnixMilliseconds;

            cancellationToken.ThrowIfCancellationRequested( );
            using var limit = _writeWindow.Enter( );
            insert.ExecuteNonQuery( );
        }
    }

    private static void BindItem( SqliteCommand command, IndexedItem item )
    {
        command.Parameters["$stable_id"].Value = item.StableId;
        command.Parameters["$kind"].Value = item.Kind;
        command.Parameters["$title"].Value = item.Title;
        command.Parameters["$subtitle"].Value = ( object? ) item.Subtitle ?? DBNull.Value;
        command.Parameters["$path"].Value = ( object? ) item.Path ?? DBNull.Value;
        command.Parameters["$icon"].Value = ( object? ) item.Icon ?? DBNull.Value;
        command.Parameters["$payload_json"].Value = ( object? ) item.PayloadJson ?? DBNull.Value;
        command.Parameters["$size_bytes"].Value = ( object? ) item.SizeBytes ?? DBNull.Value;

        command.Parameters["$modified_unix_ms"].Value = ( object? ) item.ModifiedUnixMilliseconds ?? DBNull.Value;

        command.Parameters["$provider_id"].Value = item.ProviderId;
        command.Parameters["$startup_wm_class"].Value = ( object? ) item.StartupWmClass ?? DBNull.Value;
        command.Parameters["$source_id"].Value = item.SourceId;
        command.Parameters["$extractor_version"].Value = ( object? ) item.ExtractorVersion ?? DBNull.Value;
        command.Parameters["$index_policy_json"].Value = SerializeIndexPolicies( item );
        command.Parameters["$title_in_search"].Value = item.IncludeTitleInSearch ? 1 : 0;
        command.Parameters["$metadata_in_search"].Value = item.IncludeMetadataInSearch ? 1 : 0;
    }

    private static object SerializeIndexPolicies( IndexedItem item )
    {
        if ( item.IndexPolicies.Count == 0 )
        {
            return DBNull.Value;
        }

        return CatalogPolicyStorage.Encode( item.IndexPolicies );
    }

    private static void BindFts( SqliteCommand command, IndexedItem item )
    {
        command.Parameters["$stable_id"].Value = item.StableId;
        command.Parameters["$kind"].Value = item.Kind;
        command.Parameters["$source_id"].Value = item.SourceId;
        command.Parameters["$title"].Value = SearchTitle( item.Title, item.IncludeTitleInSearch );

        command.Parameters["$subtitle"].Value = SearchMetadata( item.Subtitle, item.IncludeMetadataInSearch );

        command.Parameters["$path"].Value = SearchMetadata( item.Path, item.IncludeMetadataInSearch );
        command.Parameters["$body"].Value = ( object? ) item.Body ?? string.Empty;
        command.Parameters["$config_keys"].Value = ( object? ) item.ConfigKeys ?? string.Empty;
    }

    private sealed class GenerationStage( SqliteConnection connection, Action<string, int, int>? observer = null ) : IAsyncDisposable
    {
        // Keep small directory stages resident and retain file-backed spill
        // for larger ones. The cache belongs to the disposable TEMP database.
        public void ReserveDirectoryCache( )
        {
            using var command = connection.CreateCommand( );
            command.CommandText = "PRAGMA temp.cache_size=-32768;";
            command.ExecuteNonQuery( );
        }

        public async ValueTask DisposeAsync( )
        {
            // Each stage owns the TEMP database on its private connection.
            // DROP alone leaves its file and free pages in the pool. Reusing
            // those pages journals them on each subsequent staged insert.
            // Changing temp_store closes that database and its page cache.
            try
            {
                await using var cleanup = connection.CreateCommand( );
                cleanup.CommandText = "PRAGMA temp_store=DEFAULT; PRAGMA temp_store=FILE;";
                await cleanup.ExecuteNonQueryAsync( CancellationToken.None ).ConfigureAwait( false );
                observer?.Invoke( "cleanup", CacheWrites( connection ), CacheSpills( connection ) );
            }
            catch ( SqliteException )
            {
                SqliteConnection.ClearPool( connection );
            }
        }
    }
}
