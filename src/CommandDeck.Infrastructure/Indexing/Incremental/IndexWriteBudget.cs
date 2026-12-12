using System.Globalization;

namespace CommandDeck;

// A shared schedule for the indexing worker. Reserve before staging and
// publication, then charge any unpredicted WAL and checkpoint work to the
// next batch. A single atomic publication can still exceed the target rate.
internal sealed class IndexWriteBudget
{
    private const int MaximumEstimatedBatchBytes = 8_000_000;
    private const int NormalBytesPerMillisecond = 5_000;
    private const int RecoveryBytesPerMillisecond = 20_000;
    private const int BurstMilliseconds = 200;
    private readonly object _gate = new( );
    private long _next;
    private long _sampleAt;
    private bool _pressure;
    private long _waited;
    private int _searches;

    private long _insertCost = 2048;
    private long _updateCost = 4096;
    private long _deleteCost = 2048;

    // A rename stays one journal record. Limit the number of independent
    // records admitted together as their measured WAL cost rises.
    internal int BatchLimit => ( int ) Math.Clamp( MaximumEstimatedBatchBytes / Math.Max( _insertCost, Math.Max( _updateCost, _deleteCost ) ), 32, 16_384 );

    // Use a no-follow size probe only for admission. Actual extraction still
    // enforces file policy and revalidates the path. Never split a rename.
    internal static IReadOnlyList<IncrementalJournalEvent> LimitPayload( IReadOnlyList<IncrementalJournalEvent> entries, int maximumExtractedBytes )
    {
        if ( entries.Count < 2 )
        {
            return entries;
        }

        long bytes = 0;
        for ( var i = 0; i < entries.Count; i++ )
        {
            var entry = entries[i];
            if ( entry.Kind is not (IncrementalEventKind.Upsert or IncrementalEventKind.Rename) ||
                 !LinuxMountIdentity.TryGetEntry( entry.Path, out var file ) || file.SymbolicLink || file.Directory )
            {
                continue;
            }

            bytes += Math.Min( file.Size, maximumExtractedBytes ) + 1024L;
            if ( bytes > MaximumEstimatedBatchBytes )
            {
                return entries.Take( Math.Max( 1, i ) ).ToArray( );
            }
        }

        return entries;
    }

    internal long Estimate( long inserted, long updated, long removed ) =>
        inserted * _insertCost + updated * _updateCost + removed * _deleteCost;

    internal void Observe( long inserted, long updated, long removed, long bytes )
    {
        var count = inserted + updated + removed;
        if ( count < 32 )
        {
            return;
        }

        // Tiny changes touch a fixed set of index pages. Do not extrapolate
        // their per-row overhead to an entire moved directory.
        var cost = Math.Clamp( bytes / count, 512, 262144 );
        if ( inserted > count / 2 )
        {
            _insertCost = (_insertCost + cost) / 2;
        }
        else if ( removed > count / 2 )
        {
            _deleteCost = (_deleteCost + cost) / 2;
        }
        else
        {
            _updateCost = (_updateCost + cost) / 2;
        }
    }

    internal bool Searching => Volatile.Read( ref _searches ) > 0;
    public long Waited => Interlocked.Read( ref _waited );
    public void BeginSearch( ) => Interlocked.Increment( ref _searches );
    public void EndSearch( ) => Interlocked.Decrement( ref _searches );

    public async ValueTask PaceAsync( long bytes, bool recovery, CancellationToken token )
    {
        token.ThrowIfCancellationRequested( );
        var now = Environment.TickCount64;
        if ( now >= _sampleAt )
        {
            _pressure = UnderPressure( );
            _sampleAt = now + 1000;
        }

        var busy = Searching;
        var delay = Reserve( now, bytes, recovery, _pressure || busy );
        if ( busy || _pressure )
        {
            delay = Math.Max( delay, 2 );
        }

        if ( delay > 0 )
        {
            try
            {
                await Task.Delay( TimeSpan.FromMilliseconds( delay ), token ).ConfigureAwait( false );
                Interlocked.Add( ref _waited, Environment.TickCount64 - now );
            }
            catch ( OperationCanceledException )
            {
                lock ( _gate )
                {
                    _next = Environment.TickCount64;
                }

                throw;
            }
        }
    }

    internal long Reserve( long now, long bytes, bool recovery, bool busy )
    {
        var rate = recovery ? RecoveryBytesPerMillisecond : NormalBytesPerMillisecond;
        if ( busy )
        {
            rate /= 2;
        }

        lock ( _gate )
        {
            _next = Math.Max( now - BurstMilliseconds, _next ) + (bytes + rate - 1) / rate;

            return Math.Max( 0, _next - now );
        }
    }

    internal static bool UnderPressure( )
    {
        // A burst of page reclaim can evict search pages well before the
        // device itself stalls. Back off during either kind of pressure.
        return OperatingSystem.IsLinux( ) &&
               (PressureAbove( "/proc/pressure/io", 5 ) || PressureAbove( "/proc/pressure/memory", 1 ));
    }

    private static bool PressureAbove( string path, double threshold )
    {
        try
        {
            using var reader = File.OpenText( path );
            return ShouldBackOff( reader.ReadLine( ), threshold );
        }
        catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
        {
            return false;
        }
    }

    internal static bool ShouldBackOff( string? line, double threshold )
    {
        const string prefix = "some avg10=";
        return line is not null && line.StartsWith( prefix, StringComparison.Ordinal ) &&
               double.TryParse( line[prefix.Length..].Split( ' ' )[0], CultureInfo.InvariantCulture, out var pressure ) &&
               pressure >= threshold;
    }
}
