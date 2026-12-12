using System.Diagnostics;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static void LocalizedPolicyPruningScales( )
    {
        var profile = Environment.GetEnvironmentVariable( "COMMANDDECK_PROFILE_PRUNING" ) == "1";
        foreach ( var size in profile ? new[] { 1000, 10000, 66500, 250000 } : new[] { 1000 } )
        {
            IndexPolicyInputs inputs = new( );
            for ( var i = 0; i < size; i++ )
            {
                inputs.Observe( "/stable/" + i, true, IndexPolicyInputs.EmptyMarkerFingerprint );
            }

            var probes = 0;
            long elapsed = 0, allocated = 0, held = 0;
            for ( var repeat = 0; repeat < 11; repeat++ )
            {
                inputs.Observe( "/moving/child", true, IndexPolicyInputs.EmptyMarkerFingerprint );
                var before = GC.GetAllocatedBytesForCurrentThread( );
                var started = Stopwatch.GetTimestamp( );
                inputs.Prune( ["/moving", "/moving/child"], Obsolete, static ( _, _ ) => false, static _ => { }, default );
                if ( repeat != 0 )
                {
                    elapsed += Stopwatch.GetTimestamp( ) - started;
                    allocated += GC.GetAllocatedBytesForCurrentThread( ) - before;
                    held += inputs.LastPruneLockTicks;
                }

                Equal( size, inputs.ObservedCount );
                True( !inputs.ObservedDirectory( "/moving/child" ) );
            }

            Equal( 22, probes );
            if ( profile )
            {
                Console.WriteLine( $"prune size={size} us={elapsed * 100000.0 / Stopwatch.Frequency:F2} bytes={allocated / 10} " +
                                   $"checks={probes / 11} lock-us={held * 100000.0 / Stopwatch.Frequency:F2}" );
            }

            bool Obsolete( string path )
            {
                probes++;
                return IndexExclusionPolicy.IsWithin( path, "/moving" );
            }
        }
    }
}
