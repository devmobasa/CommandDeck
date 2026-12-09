using System.Text;

namespace CommandDeck;

// Persist only policy inputs, not source-file contents. This detects ignore and
// project-marker changes made while the watcher was stopped, including additions.
internal sealed class IndexPolicyStateStore( string databasePath )
{
    private const string IncompleteFingerprint = "incomplete";

    private const string DirectoryRecordKind = "d";
    private const string FileRecordKind = "f";

    private const int MaximumInputs = 100_000;
    private const int MaximumStateBytes = 32 * ByteUnits.BytesPerMebibyte;
    private readonly string _path = PathExpansion.Expand( databasePath ) + ".index-policy";
    private readonly object _writeLock = new( );
    private IndexExclusionPolicy? _savedPolicy;
    private long _savedRevision;
    private bool _savedIncomplete;

    public bool TryRestoreCurrent( IndexExclusionPolicy policy )
    {
        try
        {
            if ( IsStateUnavailable( ) )
            {
                return false;
            }

            using StreamReader reader = new( _path, Encoding.UTF8 );
            if ( reader.ReadLine( ) != policy.ConfigurationFingerprint )
            {
                return false;
            }

            List<PolicyInputStamp> inputs = [];

            while ( reader.ReadLine( ) is { } line )
            {
                var fields = line.Split( '|' );
                if ( IsInvalidInputRecord( inputs, fields ) )
                {
                    return false;
                }

                var path = Decode( fields[1] );
                if ( !Path.IsPathFullyQualified( path ) )
                {
                    return false;
                }

                inputs.Add( new PolicyInputStamp( path, fields[0] == DirectoryRecordKind, fields[2] )
                {
                    Scopes = fields
                        .Skip( 3 )
                        .Select( Decode )
                        .ToArray( )
                } );
            }

            if ( !policy.RestoreInputsIfCurrent( inputs ) )
            {
                return false;
            }

            _savedPolicy = policy;
            _savedRevision = policy.InputRevision;

            return true;
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or FormatException )
        {
            return false;
        }
    }

    public void Write( IndexExclusionPolicy policy )
    {
        lock ( _writeLock )
        {
            if ( IsAlreadySaved( policy ) )
            {
                return;
            }

            // Startup never restores an incomplete snapshot; it reconciles. Once
            // one is on disk for this policy, rewriting it repeats a large write
            // and disk flush after every event batch and records nothing new.
            if ( IsIncompleteAlreadySaved( policy ) )
            {
                _savedRevision = policy.InputRevision;

                return;
            }

            // Startup reads no record of an incomplete snapshot, so one over the
            // limit is written as its marker alone, without copying the inputs.
            long revision;
            PolicyInputStamp[] inputs;

            if ( policy.InputCount > MaximumInputs )
            {
                revision = policy.InputRevision;
                inputs = [];
                WriteSnapshot( IncompleteFingerprint, inputs );
                _savedIncomplete = true;
            }
            else
            {
                inputs = policy.SnapshotInputs( out revision );
                WriteSnapshot( policy.ConfigurationFingerprint, inputs );
                _savedIncomplete = inputs.Length > MaximumInputs;
            }

            // Record only the captured revision after durable publication. Inputs
            // observed during the write remain dirty for the next event batch.
            _savedPolicy = policy;
            _savedRevision = revision;
        }
    }

    private void WriteSnapshot( string configurationFingerprint, PolicyInputStamp[] inputs )
    {
        var temporary = _path + AtomicFileNames.TemporarySuffix;
        Directory.CreateDirectory( Path.GetDirectoryName( _path )! );

        FileStreamOptions options = new( )
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.SequentialScan
        };

        if ( OperatingSystem.IsLinux( ) )
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using ( FileStream stream = new( temporary, options ) )
        {
            using ( StreamWriter writer = new( stream, Encoding.UTF8, leaveOpen: true ) )
            {
                // An oversized snapshot deliberately stays stale: startup reconciles
                // again instead of claiming that unrecorded ignore inputs are current.
                writer.WriteLine( inputs.Length > MaximumInputs ? IncompleteFingerprint : configurationFingerprint );

                foreach ( var input in inputs.Take( MaximumInputs ) )
                {
                    writer.WriteLine( string.Join( '|',
                        new[] { input.Directory ? DirectoryRecordKind : FileRecordKind, IndexStateEncoding.Encode( input.Path ), input.Fingerprint }.Concat(
                            input.Scopes.Select( IndexStateEncoding.Encode ) ) ) );
                }

                writer.Flush( );
                stream.Flush( flushToDisk: true );
            }
        }

        File.Move( temporary, _path, overwrite: true );

        if ( OperatingSystem.IsLinux( ) )
        {
            File.SetUnixFileMode( _path, UnixFileMode.UserRead | UnixFileMode.UserWrite );
        }

        LinuxDirectoryDurability.FlushParent( _path );
    }

    private static string Decode( string value ) => Encoding.UTF8.GetString( Convert.FromBase64String( value ) );

    private bool IsStateUnavailable( )
    {
        return !File.Exists( _path ) || new FileInfo( _path ).Length > MaximumStateBytes;
    }

    private static bool IsInvalidInputRecord( List<PolicyInputStamp> inputs, string[] fields )
    {
        return fields.Length < 3 || fields[0] is not (DirectoryRecordKind or FileRecordKind) || inputs.Count >= MaximumInputs;
    }

    private bool IsIncompleteAlreadySaved( IndexExclusionPolicy policy )
    {
        return _savedIncomplete && ReferenceEquals( _savedPolicy, policy ) && policy.InputCount > MaximumInputs;
    }

    private bool IsAlreadySaved( IndexExclusionPolicy policy )
    {
        return ReferenceEquals( _savedPolicy, policy ) && _savedRevision == policy.InputRevision;
    }
}
