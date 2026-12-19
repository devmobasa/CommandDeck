using System.Globalization;
using System.Text;

namespace CommandDeck;

internal sealed class IndexRootStateStore
{
    internal long FileFlushes { get; private set; }
    internal long Replacements { get; private set; }
    internal long DirectoryFlushes { get; private set; }

    private const int StateFieldCount = 7;

    private const string PausedStateValue = "1";
    private const string RunningStateValue = "0";

    private readonly string _path;
    private readonly object _gate = new( );
    private string? _lastContent;

    public IndexRootStateStore( string databasePath ) =>
        _path = PathExpansion.Expand( databasePath ) + ".index-roots";

    public IReadOnlyDictionary<string, PersistedIndexRootState> Read( )
    {
        lock ( _gate )
        {
            if ( !File.Exists( _path ) )
            {
                return new Dictionary<string, PersistedIndexRootState>( StringComparer.Ordinal );
            }

            try
            {
                var text = File.ReadAllText( _path, Encoding.UTF8 );
                _lastContent = text;

                return text
                    .Split( '\n', StringSplitOptions.RemoveEmptyEntries )
                    .Select( static line => line.TrimEnd( '\r' ) )
                    .Select( Deserialize )
                    .Where( static value => value is not null )
                    .Cast<PersistedIndexRootState>( )
                    .GroupBy( static value => value.Id, StringComparer.Ordinal )
                    .ToDictionary( static group => group.Key, static group => group.Last( ), StringComparer.Ordinal );
            }
            catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or FormatException )
            {
                return new Dictionary<string, PersistedIndexRootState>( StringComparer.Ordinal );
            }
        }
    }

    public void Write( IEnumerable<PersistedIndexRootState> states )
    {
        lock ( _gate )
        {
            StringBuilder builder = new( );

            foreach ( var state in states.OrderBy( static value => value.Id, StringComparer.Ordinal ) )
            {
                builder.AppendLine( Serialize( state ) );
            }

            var content = builder.ToString( );
            if ( string.Equals( content, _lastContent, StringComparison.Ordinal ) && File.Exists( _path ) )
            {
                return;
            }

            var directory = Path.GetDirectoryName( _path )!;
            Directory.CreateDirectory( directory );
            var temporary = _path + AtomicFileNames.TemporarySuffix;

            FileStreamOptions options = new( )
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.SequentialScan
            };

            if ( OperatingSystem.IsLinux( ) )
            {
                options.UnixCreateMode = FilePermissions.PrivateFile;
            }

            using ( FileStream stream = new( temporary, options ) )
            {
                using ( StreamWriter writer = new( stream, Encoding.UTF8, leaveOpen: true ) )
                {
                    writer.Write( content );
                    writer.Flush( );
                    stream.Flush( flushToDisk: true );
                    FileFlushes++;
                }
            }

            File.Move( temporary, _path, overwrite: true );
            Replacements++;

            LinuxDirectoryDurability.FlushParent( _path );
            DirectoryFlushes++;
            _lastContent = content;
        }
    }

    private static string Serialize( PersistedIndexRootState state ) =>
        string.Join( '|', IndexStateEncoding.Encode( state.Id ), IndexStateEncoding.Encode( state.Path ), state.Paused ? PausedStateValue : RunningStateValue,
            state.PendingEventCount.ToString( CultureInfo.InvariantCulture ), state.IndexedItemCount.ToString( CultureInfo.InvariantCulture ),
            state.LastSuccessUnixMilliseconds?.ToString( CultureInfo.InvariantCulture ) ?? string.Empty, IndexStateEncoding.Encode( state.LastError ) );

    private static PersistedIndexRootState? Deserialize( string line )
    {
        var fields = line.Split( '|' );
        if ( CannotReadStateFields( fields, out var pending, out var indexed ) )
        {
            return null;
        }

        return new PersistedIndexRootState( IndexStateEncoding.Decode( fields[0] ) ?? string.Empty, IndexStateEncoding.Decode( fields[1] ) ?? string.Empty,
            fields[2] == PausedStateValue, pending, indexed, ParseLastSuccessTime( fields ), IndexStateEncoding.Decode( fields[6] ) );
    }

    private static bool CannotReadStateFields( string[] fields, out long pending, out long indexed )
    {
        pending = default;
        indexed = default;

        return fields.Length != StateFieldCount ||
               !long.TryParse( fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out pending ) ||
               !long.TryParse( fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out indexed ) ||
               fields[5].Length > 0 && !long.TryParse( fields[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _ );
    }

    private static long? ParseLastSuccessTime( string[] fields )
    {
        if ( fields[5].Length == 0 )
        {
            return null;
        }

        return long.Parse( fields[5], CultureInfo.InvariantCulture );
    }
}

internal sealed record PersistedIndexRootState(
    string Id,
    string Path,
    bool Paused,
    long PendingEventCount,
    long IndexedItemCount,
    long? LastSuccessUnixMilliseconds,
    string? LastError );
