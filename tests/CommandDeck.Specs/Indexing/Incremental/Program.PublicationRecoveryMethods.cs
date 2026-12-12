using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task ShutdownDuringBudgetWaitPreservesJournalAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            var options = CreateIncrementalIndexOptions( database, root );
            var path = Path.Combine( root, "pending.txt" );
            await File.WriteAllTextAsync( path, "replayaftershutdown" );
            IndexWriteBudget budget = new( );
            IncrementalEventJournal journal = new( database );
            True( journal.Initialize( ) );
            journal.Append( IncrementalEventKind.Upsert, Path.Combine( root, "done.txt" ), null );
            journal.AdvanceCheckpoint( journal.LastSequence, ContentExtractor.ExtractorVersion );
            journal.Append( IncrementalEventKind.Upsert, path, null );
            await using ( IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                             async ( _, token ) =>
                             {
                                 await budget.PaceAsync( 200_000_000, false, token );

                                 return true;
                             }, static ( _, _, _ ) => ValueTask.FromResult( true ), journal ) )
            {
                using CancellationTokenSource stop = new( );
                var applying = engine.ProcessPendingAsync( engine.CapturePendingBatch( )!, stop.Token );
                True( !applying.IsCompleted );
                await stop.CancelAsync( );
                await ThrowsAsync<OperationCanceledException>( async ( ) => await applying );
            }

            IncrementalEventJournal replay = new( database );
            True( replay.Initialize( ) );
            Equal( path, replay.ReadPending( ).Single( ).Path );
            List<string> applied = [];
            await using IncrementalIndexEngine restarted = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                ( requests, _ ) =>
                {
                    applied.AddRange( requests.Select( static request => request.Path ) );

                    return ValueTask.FromResult( true );
                }, static ( _, _, _ ) => ValueTask.FromResult( true ), replay );
            await restarted.ProcessPendingAsync( restarted.CapturePendingBatch( )!, default );
            Equal( path, applied.Single( ) );
            Equal( 0L, replay.PendingCount );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task CatalogCountsMatchAfterStressAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            await using SqliteCatalog catalog = new( new StorageOptions { DatabasePath = database } );
            IStagedPathChangeStore store = catalog;
            await catalog.ReplaceAllAsync( Items( 0 ), null, default );
            await VerifyEmptyStageAsync( );
            await catalog.ConfigureQuicklinksAsync( [TestQuicklink( )], default );
            await using var connection = await catalog.OpenAsync( default );
            await using var command = connection.CreateCommand( );
            await VerifyAsync( 0 );
            command.CommandText = """
                CREATE TRIGGER reject_move BEFORE INSERT ON catalog_items
                BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
                """;
            await command.ExecuteNonQueryAsync( );
            await ThrowsAsync<SqliteException>( async ( ) => await MoveAsync( 1 ) );
            await VerifyAsync( 0 );
            await VerifyEmptyStageAsync( );
            command.CommandText = "DROP TRIGGER reject_move;";
            await command.ExecuteNonQueryAsync( );
            for ( var i = 1; i <= 5; i++ )
            {
                await using ( var snapshot = connection.BeginTransaction( deferred: true ) )
                {
                    command.Transaction = snapshot;
                    await VerifyAsync( i - 1 );
                    await MoveAsync( i );
                    await VerifyAsync( i - 1 );
                }

                command.Transaction = null;
                await VerifyAsync( i );
            }

            await catalog.ReplaceAllAsync( Items( 5 ), null, default );
            await catalog.ConfigureQuicklinksAsync( [TestQuicklink( )], default );
            await VerifyAsync( 5 );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );

            ValueTask<long> MoveAsync( int step ) => store.ReplacePathsAsync( [
                new StagedPathChange( $"/batch/{step - 1}", true, AsyncEnumerable.Empty<IndexedItem>( ) ),
                new StagedPathChange( $"/batch/{step}", true, Items( step ) )
            ], default );

            async Task VerifyEmptyStageAsync( )
            {
                await using var pooled = await catalog.OpenAsync( default );
                await using var check = pooled.CreateCommand( );
                check.CommandText = "PRAGMA temp_store;";
                Equal( 1L, ( long ) (await check.ExecuteScalarAsync( ))! );
                check.CommandText = "PRAGMA temp.page_count;";
                Equal( 0L, ( long ) (await check.ExecuteScalarAsync( ))! );
            }

            async Task VerifyAsync( int step )
            {
                command.CommandText = $"""
                    WITH actual AS (SELECT source_id,kind,count(*) AS n FROM catalog_items GROUP BY +source_id,kind)
                    SELECT (SELECT count(*) FROM (SELECT * FROM actual EXCEPT SELECT source_id,kind,item_count FROM catalog_counts))
                         + (SELECT count(*) FROM (SELECT source_id,kind,item_count FROM catalog_counts EXCEPT SELECT * FROM actual))
                         + (SELECT count(*) FROM catalog_items i LEFT JOIN catalog_fts f ON i.fts_rowid=f.rowid
                            WHERE f.stable_id IS NOT i.stable_id OR i.path NOT LIKE '/batch/{step}/%')
                         + abs((SELECT count(*) FROM catalog_items INDEXED BY ix_catalog_items_quicklink_alias
                            WHERE kind='quicklink' AND json_extract(payload_json, '$.alias') = 'docs' COLLATE NOCASE) - 1)
                         + abs((SELECT count(*) FROM catalog_fts) - {1201 + step})
                         + abs((SELECT count(*) FROM catalog_items) - {1201 + step});
                    """;
                Equal( 0L, ( long ) (await command.ExecuteScalarAsync( ))! );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        static async IAsyncEnumerable<IndexedItem> Items( int step )
        {
            for ( var i = 0; i < 1200 + step; i++ )
            {
                var path = $"/batch/{step}/file{i}.txt";
                yield return new IndexedItem
                {
                    StableId = StableId.Create( ResultKinds.File, path ),
                    Kind = ResultKinds.File,
                    Title = Path.GetFileName( path ),
                    Path = path,
                    ProviderId = ProviderIds.Files,
                    SourceId = SourceIds.Files
                };
            }

            await Task.CompletedTask;
        }
    }

    private static async Task CommittedMoveBeforeAcknowledgementAsync( )
    {
        const int fileCount = 2048;
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
        var path = Path.Combine( root, "moved" );
        var options = CreateIncrementalIndexOptions( database, root );
        try
        {
            await using SqliteCatalog catalog = new( options.Storage );
            await catalog.InitializeAsync( default );
            IStagedPathChangeStore store = catalog;
            using CancellationTokenSource stop = new( );
            IncrementalEventJournal journal = new( database );
            True( journal.Initialize( ) );
            journal.Append( IncrementalEventKind.Upsert, path, null );
            await using ( var connection = await catalog.OpenAsync( default ) )
            await using ( var snapshot = connection.BeginTransaction( deferred: true ) )
            await using ( var read = connection.CreateCommand( ) )
            await using ( var first = Create( journal ) )
            {
                read.Transaction = snapshot;
                read.CommandText = "SELECT count(*) FROM catalog_items;";
                Equal( 0L, ( long ) (await read.ExecuteScalarAsync( ))! );
                await ThrowsAsync<OperationCanceledException>( async ( ) => await first.ProcessPendingAsync( first.CapturePendingBatch( )!, stop.Token ) );
                Equal( 0L, ( long ) (await read.ExecuteScalarAsync( ))! );
                Equal( ( long ) fileCount, (await catalog.GetStatsAsync( default )).FileCount );
                True( catalog.Publication.CheckpointFrames > catalog.Publication.CheckpointedFrames );
            }

            // The old reader released its snapshot. Catch up without
            // requiring a new write or a replay of the committed move.
            True( await WaitUntilAsync( ( ) => Task.FromResult( catalog.Publication.CheckpointedFrames > 0 ), TimeSpan.FromSeconds( 6 ) ) );
            IncrementalEventJournal replay = new( database );
            True( replay.Initialize( ) );
            await using var restarted = Create( replay );
            Equal( path, replay.ReadPending( ).Single( ).Path );
            await restarted.ProcessPendingAsync( restarted.CapturePendingBatch( )!, default );
            Equal( 0L, replay.PendingCount );
            Equal( ( long ) fileCount, catalog.Publication.Inserted );
            Equal( ( long ) fileCount, catalog.Publication.Unchanged );
            Equal( ( long ) fileCount, catalog.Publication.SearchMutations );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );

            IncrementalIndexEngine Create( IncrementalEventJournal events ) =>
                new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ), ApplyAsync,
                    static ( _, _, _ ) => ValueTask.FromResult( true ), events );

            async ValueTask<bool> ApplyAsync( IReadOnlyList<IncrementalPathRequest> requests, CancellationToken token )
            {
                var change = new StagedPathChange( requests.Single( ).Path, true, Items( ), ScanDirectory: true, Background: true );
                await store.ReplacePathsAsync( [change], token );
                // Simulate shutdown at the boundary between SQLite commit and
                // advancing the durable event sequence.
                await stop.CancelAsync( );
                token.ThrowIfCancellationRequested( );

                return true;
            }

            async IAsyncEnumerable<IndexedItem> Items( )
            {
                for ( var i = 0; i < fileCount; i++ )
                {
                    var file = Path.Combine( path, $"item{i}.txt" );
                    yield return new IndexedItem
                    {
                        StableId = StableId.Create( ResultKinds.File, file ),
                        Kind = ResultKinds.File,
                        Title = Path.GetFileName( file ),
                        Path = file,
                        ProviderId = ProviderIds.Files,
                        SourceId = SourceIds.Files
                    };
                }

                await Task.CompletedTask;
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
