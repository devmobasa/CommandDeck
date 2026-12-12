using System.Diagnostics;
using System.Text.Json;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task RepeatedDirectoryChurnAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
        var outside = Directory.CreateDirectory( Path.Combine( sandbox, "tree" ) ).FullName;
        var inside = Path.Combine( root, "tree" );
        var files = int.TryParse( Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_FILES" ), out var size ) ? Math.Max( size, 100 ) : 100;
        try
        {
            var bodies = Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_BODIES" ) == "1";
            if ( bodies )
            {
                files = 900;
            }

            var words = bodies ? string.Concat( Enumerable.Repeat( "amber basalt zephyr lantern orchard meadow compass stream ", 1200 ) ) : "";
            var longNames = Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_LONG_NAMES" ) == "1";
            var suffix = longNames ? string.Concat( Enumerable.Repeat( "-long-generated-file-name", 4 ) ) : "";
            for ( var i = 0; i < files; i++ )
            {
                File.WriteAllText( Path.Combine( outside, $"file{i}{suffix}.txt" ), bodies ? ($"document {i}\n" + words)[..65536] : $"sample {i}\n" );
            }

            var options = CreateIndexOperationsOptions( sandbox, [root], enableScheduledMaintenance: false );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            await using ReplayCounters counters = new( "churn" );
            counters.Attach( catalog );
            List<double> timings = [];
            for ( var i = 0; i < 4; i++ )
            {
                var insert = i % 2 == 0;
                var expected = insert ? files : 0;
                var watch = Stopwatch.StartNew( );
                long age = 0;
                Directory.Move( insert ? outside : inside, insert ? inside : outside );
                True( await WaitUntilAsync( async ( ) =>
                {
                    var started = Stopwatch.GetTimestamp( );
                    var results = await SearchAsync( catalog, "file99" );
                    timings.Add( Stopwatch.GetElapsedTime( started ).TotalMilliseconds );
                    var status = await indexer.GetIncrementalStatusAsync( default );
                    age = Math.Max( age, status.Activity.OldestPendingMilliseconds );
                    Equal( 0L, status.Activity.LostSignals );
                    var rows = (await catalog.GetStatsAsync( default )).FileCount;
                    True( rows == 0 || rows == files, "partial move was visible" );

                    return rows == expected && (results.Count > 0) == insert && status.PendingEventCount == 0 && !status.Reconciling;
                }, TimeSpan.FromSeconds( 180 ) ) );

                Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );
                Equal( 0L, catalog.Publication.RecoveryBatches );
                Equal( ( long ) (i + 1) * files, catalog.Publication.SearchMutations );
                Console.WriteLine( $"insert={insert} files={files} drain-ms={watch.ElapsedMilliseconds} oldest-ms={age} {catalog.Publication}" );
            }

            await counters.ReportAsync( timings, 5, 2 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    // Enabled only on a controlled runner. Keep samples in memory until the
    // post-drain interval ends so telemetry does not inflate write counters.
    private sealed class ReplayCounters : IAsyncDisposable
    {
        private readonly string? _output = Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_IO" );
        private readonly string? _device = Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_DEVICE" );
        private readonly List<Sample> _samples = [];
        private readonly List<string> _phases = [];

        internal void Attach( SqliteCatalog catalog )
        {
            if ( !string.IsNullOrEmpty( _output ) )
            {
                catalog.PublicationObserver = ( name, writes, spills ) =>
                {
                    var timestamp = Stopwatch.GetTimestamp( );
                    var io = File.ReadLines( "/proc/self/io" ).ToArray( );
                    _phases.Add( $"{timestamp} {name} pages={writes} spills={spills} {io[1]} {io[5]} {io[6]}" );
                };
            }
        }

        private readonly CancellationTokenSource _stop = new( );
        private readonly Task _sampler;
        private readonly string _name;

        internal ReplayCounters( string name )
        {
            _name = name;
            _sampler = string.IsNullOrEmpty( _output ) ? Task.CompletedTask : SampleAsync( );
        }

        public async ValueTask DisposeAsync( )
        {
            await _stop.CancelAsync( );
            await _sampler;
            _stop.Dispose( );
        }

        private sealed record Sample( long Timestamp, DateTimeOffset Utc, int Pid, long Rss, long Logical, long Written, long Cancelled,
            string IoPressure, string MemoryPressure, string? Disk );

        private async Task SampleAsync( )
        {
            using PeriodicTimer timer = new( TimeSpan.FromMilliseconds( 100 ) );
            try
            {
                do
                {
                    var io = File.ReadLines( "/proc/self/io" )
                        .Select( static line => line.Split( ": " ) )
                        .ToDictionary( static pair => pair[0], static pair => long.Parse( pair[1] ), StringComparer.Ordinal );
                    var disk = _device is null ? null : File.ReadAllText( Path.Combine( "/sys/block", Path.GetFileName( _device ), "stat" ) ).Trim( );
                    _samples.Add( new Sample( Stopwatch.GetTimestamp( ), DateTimeOffset.UtcNow, Environment.ProcessId, Environment.WorkingSet,
                        io["wchar"], io["write_bytes"], io["cancelled_write_bytes"], File.ReadLines( "/proc/pressure/io" ).First( ),
                        File.ReadLines( "/proc/pressure/memory" ).First( ), disk ) );
                }
                while ( await timer.WaitForNextTickAsync( _stop.Token ) );
            }
            catch ( OperationCanceledException ) when ( _stop.IsCancellationRequested )
            {
                // Normal completion.
            }
        }

        internal async Task ReportAsync( List<double> times, int rate, int cycles )
        {
            if ( string.IsNullOrEmpty( _output ) )
            {
                return;
            }

            var drained = Stopwatch.GetTimestamp( );
            await Task.Delay( TimeSpan.FromSeconds( 60.5 ) );
            await _stop.CancelAsync( );
            await _sampler;
            Directory.CreateDirectory( _output );
            var path = Path.Combine( _output, $"{_name}-{Guid.NewGuid( ):N}.jsonl" );
            await File.WriteAllLinesAsync( path + ".phases", _phases );
            await File.WriteAllLinesAsync( path, _samples.Select( static sample => JsonSerializer.Serialize( sample ) ) );
            True( Stopwatch.GetElapsedTime( drained, _samples[^1].Timestamp ).TotalSeconds >= 60 );
            times.Sort( );
            var p95 = times[( int ) Math.Ceiling( times.Count * 0.95 ) - 1];
            Console.WriteLine( $"samples={path} p50={times[times.Count / 2]:F2} p95={p95:F2} max={times[^1]:F2} peak-rss={_samples.Max( s => s.Rss )}" );
            Report( "wchar", static s => s.Logical );
            Report( "cancelled_write_bytes", static s => s.Cancelled );
            var writes = Report( "write_bytes", static s => s.Written );

            if ( Environment.GetEnvironmentVariable( "COMMANDDECK_REPLAY_ENFORCE" ) == "1" )
            {
                True( writes.Total < 500 * cycles && writes.Peak <= 50 && writes.Sustained <= rate && p95 < 100 );
            }
        }

        private (double Total, double Peak, double Sustained) Report( string name, Func<Sample, long> bytes )
        {
            var total = (bytes( _samples[^1] ) - bytes( _samples[0] )) / 1e6;
            var peak = Peak( 1 );
            var sustained = Peak( 60 );
            Console.WriteLine( $"{name} MB={total:F3} max1s={peak:F3} max60s={sustained:F3}" );

            return (total, peak, sustained);

            double Peak( int seconds )
            {
                var start = 0;
                double max = 0;
                foreach ( var end in _samples )
                {
                    while ( Stopwatch.GetElapsedTime( _samples[start + 1].Timestamp, end.Timestamp ).TotalSeconds >= seconds )
                    {
                        start++;
                    }

                    var elapsed = Stopwatch.GetElapsedTime( _samples[start].Timestamp, end.Timestamp ).TotalSeconds;
                    if ( elapsed >= seconds )
                    {
                        max = Math.Max( max, (bytes( end ) - bytes( _samples[start] )) / elapsed / 1e6 );
                    }
                }

                return max;
            }
        }
    }
}
