using System.Globalization;
using System.Text;

namespace CommandDeck;

// Persist only policy inputs, not source-file contents. This detects ignore and
// project-marker changes made while the watcher was stopped, including additions.
internal sealed class IndexPolicyStateStore( string databasePath )
{
    private const string IncompleteFingerprint = "incomplete";

    private const string DirectoryRecordKind = "d";
    private const string VersionedDirectoryRecordKind = "D";
    private const string FileRecordKind = "f";

    // A home-folder root records every folder it walks. Each record costs about
    // 200 bytes on disk, and startup checks a folder with one status call.
    private const int MaximumInputs = 500_000;
    private const int MaximumStateBytes = 160 * ByteUnits.BytesPerMebibyte;

    // A full snapshot of a home folder is tens of megabytes. During a burst of new
    // folders every batch observes new inputs, so rewrites wait this long and a
    // durable stale marker covers the inputs not yet written.
    private static readonly TimeSpan MinimumRewriteInterval = TimeSpan.FromSeconds( 30 );

    private readonly string _path = PathExpansion.Expand( databasePath ) + ".index-policy";
    private readonly string _stalePath = PathExpansion.Expand( databasePath ) + ".index-policy-stale";
    private readonly object _writeLock = new( );
    private long _lastWriteTimestamp;
    private bool _staleMarked;
    private IndexExclusionPolicy? _savedPolicy;
    private long _savedRevision;
    private bool _savedIncomplete;

    public bool TryRestoreCurrent( IndexExclusionPolicy policy )
    {
        try
        {
            if ( IsStateUnavailable( ) || File.Exists( _stalePath ) )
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

                if ( fields[0] == VersionedDirectoryRecordKind )
                {
                    var stamp = ReadVersionedDirectory( fields );
                    if ( stamp is null )
                    {
                        return false;
                    }

                    inputs.Add( stamp );

                    continue;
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

    // force writes now: after a full scan, and on shutdown through Flush.
    public void Write( IndexExclusionPolicy policy, bool force = false )
    {
        lock ( _writeLock )
        {
            if ( IsAlreadySaved( policy ) )
            {
                return;
            }

            if ( !force && IsRewriteTooSoon( policy ) )
            {
                MarkStale( );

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

            ClearStale( );
            _lastWriteTimestamp = Environment.TickCount64;

            // Record only the captured revision after durable publication. Inputs
            // observed during the write remain dirty for the next event batch.
            _savedPolicy = policy;
            _savedRevision = revision;
        }
    }

    // Writes inputs a throttled save left behind; called once the engine stops.
    public void Flush( IndexExclusionPolicy policy )
    {
        lock ( _writeLock )
        {
            if ( _staleMarked )
            {
                Write( policy, force: true );
            }
        }
    }

    // Only a complete snapshot of this policy is throttled: anything else is
    // small, or must replace a snapshot of another configuration.
    private bool IsRewriteTooSoon( IndexExclusionPolicy policy )
    {
        return ReferenceEquals( _savedPolicy, policy ) && !_savedIncomplete && policy.InputCount <= MaximumInputs &&
               Environment.TickCount64 - _lastWriteTimestamp < ( long ) MinimumRewriteInterval.TotalMilliseconds;
    }

    // The marker is durable before the batch that observed the unsaved inputs
    // advances the journal: a crash then reconciles instead of trusting them.
    private void MarkStale( )
    {
        if ( _staleMarked )
        {
            return;
        }

        using ( var stream = new FileStream( _stalePath, FileMode.Create, FileAccess.Write, FileShare.None ) )
        {
            stream.Flush( flushToDisk: true );
        }

        LinuxDirectoryDurability.FlushParent( _stalePath );
        _staleMarked = true;
    }

    private void ClearStale( )
    {
        if ( !_staleMarked && !File.Exists( _stalePath ) )
        {
            return;
        }

        File.Delete( _stalePath );
        LinuxDirectoryDurability.FlushParent( _stalePath );
        _staleMarked = false;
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
                    if ( TryFormatVersionedDirectory( input ) is { } versioned )
                    {
                        writer.WriteLine( versioned );

                        continue;
                    }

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

    // D|path|fingerprint, empty when the folder has no marker|status|marker names joined by '/'
    private static string? TryFormatVersionedDirectory( PolicyInputStamp input )
    {
        if ( input is not { Directory: true, Version: { } version, MarkerNames: { } names } || input.Scopes.Length > 0 )
        {
            return null;
        }

        var fingerprint = ReferenceEquals( input.Fingerprint, IndexPolicyInputs.EmptyMarkerFingerprint ) ||
                          input.Fingerprint == IndexPolicyInputs.EmptyMarkerFingerprint
            ? ""
            : input.Fingerprint;

        var status = string.Join( ',', version.Exists ? "1" : "0", version.Mode.ToString( CultureInfo.InvariantCulture ),
            version.Inode.ToString( CultureInfo.InvariantCulture ), version.Size.ToString( CultureInfo.InvariantCulture ),
            version.ModificationSeconds.ToString( CultureInfo.InvariantCulture ), version.ModificationNanoseconds.ToString( CultureInfo.InvariantCulture ),
            version.ChangeSeconds.ToString( CultureInfo.InvariantCulture ), version.ChangeNanoseconds.ToString( CultureInfo.InvariantCulture ) );

        return string.Join( '|', VersionedDirectoryRecordKind, IndexStateEncoding.Encode( input.Path ), fingerprint, status,
            names.Length == 0 ? "" : IndexStateEncoding.Encode( string.Join( '/', names ) ) );
    }

    private static PolicyInputStamp? ReadVersionedDirectory( string[] fields )
    {
        if ( fields.Length != 5 )
        {
            return null;
        }

        var path = Decode( fields[1] );
        var status = fields[3].Split( ',' );
        if ( !Path.IsPathFullyQualified( path ) || status.Length != 8 ||
             !ushort.TryParse( status[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mode ) ||
             !ulong.TryParse( status[2], NumberStyles.None, CultureInfo.InvariantCulture, out var inode ) ||
             !ulong.TryParse( status[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size ) ||
             !long.TryParse( status[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var modified ) ||
             !uint.TryParse( status[5], NumberStyles.None, CultureInfo.InvariantCulture, out var modifiedNanoseconds ) ||
             !long.TryParse( status[6], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var changed ) ||
             !uint.TryParse( status[7], NumberStyles.None, CultureInfo.InvariantCulture, out var changedNanoseconds ) )
        {
            return null;
        }

        string[] names = fields[4].Length == 0 ? [] : Decode( fields[4] ).Split( '/' );

        return new PolicyInputStamp( path, Directory: true, fields[2].Length == 0 ? IndexPolicyInputs.EmptyMarkerFingerprint : fields[2] )
        {
            Version = new LinuxPathVersion( status[0] == "1", mode, inode, size, modified, modifiedNanoseconds, changed, changedNanoseconds ),
            MarkerNames = names
        };
    }

    private static string Decode( string value ) => Encoding.UTF8.GetString( Convert.FromBase64String( value ) );

    private bool IsStateUnavailable( )
    {
        return !File.Exists( _path ) || new FileInfo( _path ).Length > MaximumStateBytes;
    }

    private static bool IsInvalidInputRecord( List<PolicyInputStamp> inputs, string[] fields )
    {
        return fields.Length < 3 || fields[0] is not (DirectoryRecordKind or VersionedDirectoryRecordKind or FileRecordKind) ||
               inputs.Count >= MaximumInputs;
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
