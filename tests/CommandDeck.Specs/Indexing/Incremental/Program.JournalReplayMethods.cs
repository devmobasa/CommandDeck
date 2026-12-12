using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static void BoundedJournalReplay( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            using ( IncrementalEventJournal journal = new( database, static stream => stream.Flush( ), "boot", capacity: 4 ) )
            {
                True( journal.Initialize( ) );
                for ( var i = 1; i <= 12; i++ )
                {
                    journal.Append( IncrementalEventKind.Upsert, $"/file{i}", null );
                }

                Equal( 4, journal.ReadPending( ).Count );
                Equal( 12L, journal.PendingCount );
                journal.AdvanceCheckpoint( 2, null );
                Equal( 6L, journal.ReadPending( )[^1].Sequence );
                journal.Append( IncrementalEventKind.Overflow, "/root", null );
                journal.AdvanceCheckpoint( 5, null );
                Equal( 8L, journal.PendingCount );
            }

            using IncrementalEventJournal replay = new( database, static stream => stream.Flush( ), "boot", capacity: 4 );
            True( replay.Initialize( ) );
            Equal( 8L, replay.PendingCount );
            Equal( 6L, replay.ReadPending( )[0].Sequence );
            replay.AdvanceCheckpoint( 10, null );
            var pending = replay.CaptureRecovery( 4, out var end );
            Equal( 13L, end );
            Equal( 3, pending.Length );
            Equal( IncrementalEventKind.Overflow, pending[^1].Kind );
            replay.AdvanceCheckpoint( end, null );
            Equal( 0L, replay.PendingCount );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    // Seed a durable backlog without depending on kernel timing. The restart
    // must drain the journal without republishing the unchanged files.
    private static async Task ReplayOrdinaryJournalAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "documents" );
        var database = Path.Combine( sandbox, "catalog.db" );
        var count = int.TryParse( Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_FILES" ), out var size ) ? size : 512;
        var events = int.TryParse( Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_EVENTS" ), out var requested ) ? requested : 256;
        var options = CreateIncrementalIndexOptions( database, root );
        try
        {
            SeedReplayFiles( root, options, count );

            await using SqliteCatalog catalog = new( options.Storage );
            await using ( IndexCoordinator seed = new( catalog, catalog, options ) )
            {
                await seed.ReindexAsync( null, CancellationToken.None );
            }

            await using SqliteConnection audit = new( $"Data Source={database};Pooling=False" );
            await audit.OpenAsync( );
            await using var command = audit.CreateCommand( );
            command.CommandText = """
                CREATE TABLE audit(items INTEGER, search INTEGER);
                INSERT INTO audit VALUES(0,0);
                CREATE TRIGGER items_d AFTER DELETE ON catalog_items BEGIN UPDATE audit SET items=items+1; END;
                CREATE TRIGGER search_d AFTER DELETE ON catalog_fts_content BEGIN UPDATE audit SET search=search+1; END;
                """;
            await command.ExecuteNonQueryAsync( );

            var written = WriteChars( );
            var watch = Stopwatch.StartNew( );
            using ( IncrementalEventJournal journal = new( database ) )
            {
                True( journal.Initialize( ) );
                for ( var i = 0; i < events; i++ )
                {
                    var file = i % count;
                    journal.Append( IncrementalEventKind.Upsert, Path.Combine( root, $"group{file / 1000}", $"note{file}.txt" ), null );
                }

                journal.Commit( );
            }

            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.StartAsync( CancellationToken.None );
            List<double> timings = [];
            True( await WaitUntilAsync( async ( ) =>
            {
                var started = Stopwatch.GetTimestamp( );
                Equal( 3, (await SearchAsync( catalog, "replayneedle" )).Count );
                timings.Add( Stopwatch.GetElapsedTime( started ).TotalMilliseconds );
                var status = await indexer.GetIncrementalStatusAsync( CancellationToken.None );
                True( status.LastError is null, status.LastError ?? "" );

                return status is { ReconciliationRequired: false, PendingEventCount: 0 };
            }, TimeSpan.FromMinutes( 10 ) ) );

            var completed = await indexer.GetIncrementalStatusAsync( CancellationToken.None );
            command.CommandText = "SELECT items, search FROM audit";
            await using var reader = await command.ExecuteReaderAsync( );
            True( await reader.ReadAsync( ) );
            timings.Sort( );
            ReportReplay( $"files={count} events={events} deletes={reader.GetInt64( 0 )},{reader.GetInt64( 1 )} roots={completed.LastReconciledRootCount}",
                watch, written, timings );
            Equal( 0, completed.LastReconciledRootCount );
            True( completed.MaximumObservedBatchCount <= options.Indexing.IncrementalEventBatchLimit );
            Equal( 0L, reader.GetInt64( 0 ) );
            Equal( 0L, reader.GetInt64( 1 ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
