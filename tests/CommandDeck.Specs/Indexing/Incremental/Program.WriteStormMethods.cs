using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task UnchangedOverflowAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "documents" );
        var database = Path.Combine( sandbox, "catalog.db" );
        var count = int.TryParse( Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_FILES" ), out var size ) ? Math.Max( size, 100 ) : 256;
        var options = CreateIncrementalIndexOptions( database, root );
        try
        {
            SeedReplayFiles( root, options, count );

            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.StartAsync( CancellationToken.None );
            await indexer.ReindexAsync( null, CancellationToken.None );
            await using SqliteConnection audit = new( $"Data Source={database};Pooling=False" );
            await audit.OpenAsync( );
            await using var command = audit.CreateCommand( );
            command.CommandText = "CREATE TABLE audit(items INTEGER, search INTEGER); INSERT INTO audit VALUES(0,0);";
            foreach ( var verb in new[] { "INSERT", "UPDATE", "DELETE" } )
            {
                command.CommandText += $"""
                                         CREATE TRIGGER items_{verb} AFTER {verb} ON catalog_items BEGIN UPDATE audit SET items=items+1; END;
                                         CREATE TRIGGER search_{verb} AFTER {verb} ON catalog_fts_content BEGIN UPDATE audit SET search=search+1; END;
                                         """;
            }

            await command.ExecuteNonQueryAsync( );
            await using ReplayCounters counters = new( "overflow" );
            List<double> searches = [];
            var before = await ReplayOverflowAsync( 0 );
            Equal( 0L, catalog.Publication.StagedItems );
            var status = await indexer.GetIncrementalStatusAsync( CancellationToken.None );
            Equal( 4, status.Activity.LastRecoveryRootIds.Length );
            Equal( ( long ) count, status.Roots.Single( current => current.Path == root ).IndexedItemCount );
            Equal( 3, status.Roots.Count( current => current.IndexedItemCount == 1 ) );
            var delta = await ReplayOverflowAsync( 100 );
            Equal( 0L, before.Items );
            Equal( 0L, before.Search );
            Equal( 0L, before.Stage );
            Equal( 1L, before.Scans );
            Equal( 100L, delta.Items );
            Equal( 200L, delta.Search );
            Equal( 100L, catalog.Publication.StagedItems );
            Equal( 1L, delta.Scans );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
            await counters.ReportAsync( searches, 20, 1 );

            async Task<(long Items, long Search, long Stage, long Scans)> ReplayOverflowAsync( int edits )
            {
                command.CommandText = "UPDATE audit SET items=0, search=0;";
                await command.ExecuteNonQueryAsync( );
                var stage = catalog.Publication.StageBytes;
                var scans = catalog.Publication.DirectoryScans;
                var written = WriteChars( );
                var watch = Stopwatch.StartNew( );
                List<double> timings = [];
                for ( var i = 0; i < edits; i++ )
                {
                    var path = Path.Combine( root, "group0", $"note{i}.txt" );
                    await RewritePreservingMetadataAsync( path, "replaced" );
                }

                indexer.ReportWatcherOverflow( root );
                True( await WaitUntilAsync( async ( ) =>
                {
                    var started = Stopwatch.GetTimestamp( );
                    True( (await SearchAsync( catalog, "replayneedle" )).Count == 3 );
                    timings.Add( Stopwatch.GetElapsedTime( started ).TotalMilliseconds );
                    var status = await indexer.GetIncrementalStatusAsync( CancellationToken.None );
                    True( status.LastError is null, status.LastError ?? "" );

                    return status is { ReconciliationRequired: false, PendingEventCount: 0, LastReconciledRootCount: 4 };
                }, TimeSpan.FromMinutes( 10 ) ) );

                command.CommandText = "SELECT items, search FROM audit";
                await using var reader = await command.ExecuteReaderAsync( );
                True( await reader.ReadAsync( ) );
                timings.Sort( );
                searches.AddRange( timings );
                var result = (reader.GetInt64( 0 ), reader.GetInt64( 1 ), catalog.Publication.StageBytes - stage, catalog.Publication.DirectoryScans - scans);
                ReportReplay( $"files={count} edits={edits} (items,fts,stage,scans)={result}", watch, written, timings );

                return result;
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static void SeedReplayFiles( string root, CommandDeckOptions options, int count )
    {
        for ( var i = 0; i < 3; i++ )
        {
            var nested = Directory.CreateDirectory( Path.Combine( root, $"content{i}" ) ).FullName;
            options.Indexing.Roots.Add( new IndexRootOptions { Path = nested, IncludeContentInSearch = true } );
            File.WriteAllText( Path.Combine( nested, "nested.txt" ), "replayneedle" );
        }
        for ( var i = 0; i < count; i++ )
        {
            var directory = Directory.CreateDirectory( Path.Combine( root, $"group{i / 1000}" ) );
            File.WriteAllText( Path.Combine( directory.FullName, $"note{i}.txt" ), "original" );
        }
    }

    private static long WriteChars( ) => long.Parse( File.ReadLines( "/proc/self/io" )
        .First( line => line.StartsWith( "wchar:", StringComparison.Ordinal ) ).Split( ' ' )[^1] );

    private static void ReportReplay( string details, Stopwatch watch, long written, List<double> timings )
    {
        Console.WriteLine( $"{details} ms={watch.ElapsedMilliseconds} wchar={WriteChars( ) - written} searches={timings.Count} " +
                           $"p95={timings[(timings.Count - 1) * 95 / 100]:F2} over350={timings.Count( t => t > 350 )} rss={Environment.WorkingSet}" );
    }
}
