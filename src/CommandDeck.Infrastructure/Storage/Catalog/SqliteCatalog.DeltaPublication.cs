using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    internal Action<string, int, int>? PublicationObserver { get; set; }

    private void ObservePhase( SqliteConnection connection, string phase ) =>
        PublicationObserver?.Invoke( phase, CacheWrites( connection ), CacheSpills( connection ) );

    private static int CacheSpills( SqliteConnection connection )
    {
        const int sqliteDbStatusCacheSpill = 12;
        SQLitePCL.raw.sqlite3_db_status( connection.Handle, sqliteDbStatusCacheSpill, out var spills, out _, 0 );

        return spills;
    }

    private readonly record struct PublicationCost( long Duration, long Pages, long Spills, long CheckpointTime, int Frames, int Copied, bool Busy = false )
    {
        public int Remaining => Math.Max( 0, Frames - Copied );
    }

    private async ValueTask<PublicationCost> PublishStagedDeltaAsync( SqliteConnection connection, PathDelta delta, long estimate,
        bool background, CancellationToken token )
    {
        // A small cache can spill the same dirty index page hundreds of times
        // during one atomic move. Increase only the publishing handle's ceiling.
        var large = background && estimate >= 4_000_000;
        using var settings = connection.CreateCommand( );
        var cache = large ? ReadSetting( settings, "PRAGMA main.cache_size;" ) : 0;
        var pageSize = ReadSetting( settings, "PRAGMA main.page_size;" );
        if ( background )
        {
            await AdmitPublicationAsync( connection, estimate, pageSize, token ).ConfigureAwait( false );
        }

        // An older read snapshot limits PASSIVE checkpoints on every writer,
        // including connections checked out before this publication. No global
        // pragma changes or write lock are needed while awaiting the budget.
        await using var fence = large ? await OpenAsync( token ).ConfigureAwait( false ) : null;
        using var snapshot = fence?.BeginTransaction( deferred: true );
        var needsCheckpoint = false;
        Interlocked.Increment( ref _publishing );
        try
        {
            if ( large )
            {
                using var read = fence!.CreateCommand( );
                read.Transaction = snapshot;
                ReadSetting( read, "SELECT count(*) FROM schema_migrations;" );
                // Keep the expected working set resident to avoid rewriting
                // WAL frame checksums. The VFS still charges actual spills.
                ReservePublicationCache( settings, estimate );
            }

            var charged = _writeWindow.Charged;
            var before = CacheWrites( connection );
            var beforeSpills = CacheSpills( connection );
            var started = Environment.TickCount64;
            ObservePhase( connection, "commit-start" );
            if ( background )
            {
                await BeginPublicationAsync( connection, token ).ConfigureAwait( false );
                try
                {
                    CommitBackgroundDelta( connection, delta, token );
                }
                finally
                {
                    await FinishPublicationAsync( ).ConfigureAwait( false );
                }
            }
            else
            {
                CommitDelta( connection, delta, token );
            }
            needsCheckpoint = large;
            if ( delta.SearchMutations > 0 )
            {
                Interlocked.Increment( ref _searchRevision );
            }

            ObservePhase( connection, "commit-end" );
            var duration = Environment.TickCount64 - started;
            var pages = Math.Max( 0, CacheWrites( connection ) - before );
            var spills = Math.Max( 0, CacheSpills( connection ) - beforeSpills );
            var bytes = pages * pageSize;
            var written = Math.Max( bytes, _writeWindow.Charged - charged );
            if ( background && delta.Inserted + delta.Updated + delta.Removed >= 32 )
            {
                WriteBudget.Observe( delta.Inserted, delta.Updated, delta.Removed, bytes );
            }

            if ( !large )
            {
                delta.ChargeExcess( bytes + written - estimate );
                return new PublicationCost( duration, pages, spills, 0, 0, 0 );
            }

            // Commit has released the writer. Account for the WAL and reserve
            // the copy back separately. PASSIVE never waits for old readers.
            await delta.PaceAsync( bytes + Math.Max( 0, written - estimate ), token ).ConfigureAwait( false );
            snapshot!.Rollback( );
            ObservePhase( connection, "checkpoint-start" );
            var result = Checkpoint( connection, duration, pages, spills );
            needsCheckpoint = result.Busy || result.Frames > result.Copied;
            ObservePhase( connection, "checkpoint-end" );

            return result;
        }
        finally
        {
            Interlocked.Decrement( ref _publishing );
            if ( needsCheckpoint )
            {
                ScheduleCheckpointRetry( );
            }

            if ( large )
            {
                RestorePageCache( settings, cache );
            }
        }
    }

    private static void ReservePublicationCache( SqliteCommand settings, long estimate, bool generation = false )
    {
        var mebibytes = estimate switch
        {
            // A full scan builds both secondary indexes and FTS. On a
            // large host avoid spilling these pages and rewriting each
            // WAL frame header. Keep the smaller ceiling under pressure.
            >= 160_000_000 when generation && GC.GetGCMemoryInfo( ).TotalAvailableMemoryBytes >= 16L * 1024 * 1024 * 1024 &&
                !IndexWriteBudget.UnderPressure( ) => 352,
            >= 110_000_000 => 192,
            >= 40_000_000 => 96,
            _ => 48
        };

        settings.CommandText = FormattableString.Invariant( $"PRAGMA main.cache_size=-{mebibytes * 1024};" );
        settings.ExecuteNonQuery( );
    }

    private static void RestorePageCache( SqliteCommand settings, long cache )
    {
        try
        {
            settings.CommandText = FormattableString.Invariant( $"PRAGMA main.cache_size={cache}; PRAGMA shrink_memory;" );
            settings.ExecuteNonQuery( );
        }
        catch ( SqliteException )
        {
            if ( settings.Connection is { } connection )
            {
                SqliteConnection.ClearPool( connection );
            }
        }
    }

    private static long ReadSetting( SqliteCommand command, string sql )
    {
        command.CommandText = sql;

        return ( long ) command.ExecuteScalar( )!;
    }

    private void CommitBackgroundDelta( SqliteConnection connection, PathDelta delta, CancellationToken token )
    {
        using var limit = _writeWindow.Enter( );
        CommitDelta( connection, delta, token );
    }

    private void CommitDelta( SqliteConnection connection, PathDelta delta, CancellationToken token )
    {
        token.ThrowIfCancellationRequested( );
        using var writer = MeasureWriter( connection );
        var transaction = writer.Transaction;
        using var command = connection.CreateCommand( );
        command.Transaction = transaction;
        command.CommandText = "SELECT rowid FROM catalog_fts ORDER BY rowid DESC LIMIT 1;";
        var highest = command.ExecuteScalar( ) as long? ?? 0;
        command.CommandText = DeleteSearchSql;
        command.ExecuteNonQuery( );
        ObservePhase( connection, "delete-search" );
        var bulkInsert = delta.Inserted >= BulkChangeThreshold && delta.Updated == 0;
        var rebuildAlias = bulkInsert || delta.Removed >= BulkChangeThreshold;
        if ( rebuildAlias )
        {
            // The partial JSON expression can throw, so SQLite otherwise
            // journals every existing page touched by either bulk statement.
            command.CommandText = "DROP INDEX ix_catalog_items_quicklink_alias;";
            command.ExecuteNonQuery( );
        }

        if ( delta.Removed > 0 )
        {
            command.CommandText = delta.Removed >= BulkChangeThreshold ? BulkDeleteSql : RemoveStagedSql;
            command.ExecuteNonQuery( );
        }

        ObservePhase( connection, "delete-items" );
        if ( delta.Inserted + delta.Updated > 0 )
        {
            command.Parameters.AddWithValue( "$base", highest );
            command.CommandText = bulkInsert ? BulkInsertSql : PublishItemSql;
            command.ExecuteNonQuery( );
            ObservePhase( connection, "insert-items" );
            command.CommandText = PublishSearchSql;
            command.ExecuteNonQuery( );
        }

        if ( rebuildAlias )
        {
            command.CommandText = QuicklinkAliasIndex;
            command.ExecuteNonQuery( );
        }

        token.ThrowIfCancellationRequested( );
        ObservePhase( connection, "rows-ready" );
        transaction.Commit( );
    }

    private const int BulkChangeThreshold = 1024;
    private const string RemoveStagedSql =
        "DELETE FROM catalog_items WHERE stable_id IN (SELECT item_id FROM temp.staged_removals WHERE item_id IS NOT NULL);";

    // Large trigger-driven statements can copy the entire change into a
    // temporary statement journal. Account for each affected group once.
    // Trigger changes and counts roll back with the rest of the transaction.
    private const string BulkDeleteSql = $"""
        DROP TRIGGER catalog_counts_delete;
        UPDATE catalog_counts AS counts SET item_count = counts.item_count - removed.n
        FROM (
            SELECT i.source_id, i.kind, count(*) AS n FROM temp.staged_removals r
            CROSS JOIN catalog_items i ON i.stable_id = r.item_id
            GROUP BY i.source_id, i.kind
        ) removed
        WHERE counts.source_id = removed.source_id AND counts.kind = removed.kind;
        DELETE FROM catalog_counts WHERE item_count = 0;
        {RemoveStagedSql}
        {DeleteCountTrigger}
        """;

    private const string BulkInsertSql = $"""
        DROP TRIGGER catalog_counts_insert;
        INSERT OR ROLLBACK INTO catalog_items({CatalogItemColumns})
        SELECT {CatalogItemFields}, fts_rowid + $base FROM temp.staged_path_items ORDER BY stable_id;
        INSERT INTO catalog_counts(source_id, kind, item_count)
        SELECT source_id, kind, count(*) FROM temp.staged_path_items GROUP BY source_id, kind
        ON CONFLICT(source_id, kind) DO UPDATE SET item_count = item_count + excluded.item_count;
        {InsertCountTrigger}
        """;
}
