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
    // durable stale marker covers the inputs not yet written. Each save costs a
    // few disk flushes; a crash inside the interval costs one reconcile.
    private static readonly TimeSpan MinimumRewriteInterval = TimeSpan.FromMinutes( 2 );

    // The marker is one small record rewritten in place: marking and clearing it
    // never creates or deletes a file, so neither flushes the directory.
    private const string StaleMarker = "stale";
    private const string CleanMarker = "clean";

    private readonly string _path = PathExpansion.Expand( databasePath ) + ".index-policy";
    private readonly string _stalePath = PathExpansion.Expand( databasePath ) + ".index-policy-stale";
    private readonly object _writeLock = new( );
    private long _lastWriteTimestamp;
    private bool _staleMarked;
    private IndexExclusionPolicy? _savedPolicy;
    private long _savedRevision;
    private bool _savedIncomplete;
    private bool _appendInterrupted;
    private int _records;
    private long _bytesWritten;

    public long BytesWritten => Interlocked.Read( ref _bytesWritten );

    // Why the last restore failed, for the startup log; no paths.
    public string? RestoreFailure { get; private set; }

    // Folders whose rules changed while CommandDeck was stopped. A restore that
    // allows rescans leaves them for the caller to journal before it saves.
    public string[] ChangedScopes { get; private set; } = [];

    // Paths of built-in folders an upgrade added; their rescans are among ChangedScopes.
    public int AddedFolders { get; private set; }

    // More folders than this cost about as much as one full scan.
    internal const int MaximumChangedScopes = 64;

    public bool TryRestoreCurrent( IndexExclusionPolicy policy, bool allowRescans = false )
    {
        RestoreFailure = null;
        ChangedScopes = [];
        AddedFolders = 0;

        try
        {
            if ( IsStateUnavailable( ) )
            {
                RestoreFailure = "unavailable";

                return false;
            }

            if ( IsMarkedStale( ) )
            {
                RestoreFailure = "stale";

                return false;
            }

            using StreamReader reader = new( _path, Encoding.UTF8 );
            var header = reader.ReadLine( );
            string[] added = [];
            if ( header != policy.ConfigurationFingerprint )
            {
                // Built-in folders an upgrade added rescan alone, as a live change
                // does, instead of costing a full reconcile.
                if ( !allowRescans || header is null or IncompleteFingerprint || policy.FoldersAddedSince( header ) is not { } folders )
                {
                    RestoreFailure = header == IncompleteFingerprint ? "incomplete" : "configuration-changed";

                    return false;
                }

                added = folders;
            }

            Dictionary<string, PolicyInputStamp> inputs = new( StringComparer.Ordinal );
            _records = 0;
            while ( reader.ReadLine( ) is { } line )
            {
                if ( !ReadInput( line, inputs ) )
                {
                    RestoreFailure = "invalid-record";

                    return false;
                }
            }

            if ( inputs.Count > MaximumInputs )
            {
                RestoreFailure = "incomplete";

                return false;
            }

            foreach ( var retired in inputs.Values.Where( input => IndexExclusionPolicy.IsRetiredBy( input, added ) ).ToArray( ) )
            {
                inputs.Remove( retired.Path );
            }

            var repaired = RemoveMissingTrees( inputs );
            string[]? scopes = null;
            if ( !policy.RestoreInputs( [.. inputs.Values],
                    changed => allowRescans && (scopes = policy.OfflineChangeScopes( changed, MaximumChangedScopes )) is not null, out var changed ) )
            {
                RestoreFailure = "input-changed";

                return false;
            }

            ChangedScopes = [.. (scopes ?? []).Concat( policy.FoldersInsideRoots( added ) ).Distinct( StringComparer.Ordinal )];
            AddedFolders = added.Length;

            // A changed input or an added folder is saved only after its rescan
            // is journaled, so this start must not write; the next save does.
            if ( repaired && changed.Length == 0 && added.Length == 0 )
            {
                reader.Dispose( );
                Write( policy, force: true );

                return true;
            }

            // With added folders the file still names the previous configuration.
            if ( !repaired && added.Length == 0 )
            {
                policy.Inputs.Acknowledge( policy.InputRevision );
                _savedPolicy = policy;
                _savedRevision = policy.InputRevision;
            }

            _lastWriteTimestamp = Environment.TickCount64;
            policy.Inputs.ObserveChanged( changed.Select( static change => change.Current ) );

            return true;
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or FormatException )
        {
            RestoreFailure = exception.GetType( ).Name;

            return false;
        }
    }

    private bool ReadInput( string line, Dictionary<string, PolicyInputStamp> inputs )
    {
        var fields = line.Split( '|' );
        if ( fields.Length < 3 || ++_records > MaximumInputs * 2 )
        {
            return false;
        }

        var path = Decode( fields[1] );
        if ( !Path.IsPathFullyQualified( path ) )
        {
            return false;
        }

        if ( fields[0] == "x" )
        {
            inputs.Remove( path );

            return fields.Length == 3 && fields[2].Length == 0;
        }

        PolicyInputStamp? stamp = fields[0] switch
        {
            VersionedDirectoryRecordKind => ReadVersionedDirectory( fields ),
            DirectoryRecordKind or FileRecordKind => new PolicyInputStamp( path, fields[0] == DirectoryRecordKind, fields[2] )
            {
                Scopes = fields.Skip( 3 ).Select( Decode ).ToArray( )
            },
            _ => null
        };

        if ( stamp is null )
        {
            return false;
        }

        inputs[path] = stamp;

        return true;
    }

    // Old snapshots can retain a removed worktree including its non-empty
    // markers. Never discard the fingerprint of a live or inaccessible tree.
    private static bool RemoveMissingTrees( Dictionary<string, PolicyInputStamp> inputs )
    {
        HashSet<string> missing = new( StringComparer.Ordinal );
        foreach ( var input in inputs.Values )
        {
            if ( input.Directory && !LinuxMountIdentity.GetVersion( input.Path ).Exists )
            {
                if ( !IndexPathProbe.Missing( input.Path ) )
                {
                    throw new IOException( "A saved policy directory is unavailable." );
                }

                missing.Add( input.Path );
            }
        }

        if ( missing.Count == 0 )
        {
            return false;
        }

        foreach ( var path in missing )
        {
            inputs.Remove( path );
        }

        foreach ( var input in inputs.Values.Where( static input => !input.Directory ).ToArray( ) )
        {
            var scopes = input.Scopes.Where( scope => !missing.Contains( scope ) ).ToArray( );
            if ( scopes.Length > 0 )
            {
                inputs[input.Path] = input with { Scopes = scopes };
            }
            else if ( input.Scopes.Length > 0 || missing.Contains( Path.GetDirectoryName( input.Path )! ) )
            {
                inputs.Remove( input.Path );
            }
        }

        return true;
    }

    public long EstimateWriteBytes( IndexExclusionPolicy policy )
    {
        lock ( _writeLock )
        {
            if ( IsAlreadySaved( policy ) || IsRewriteTooSoon( policy ) )
            {
                return 0;
            }

            var count = MustCompact( policy ) ? policy.InputCount : policy.Inputs.PendingCount;

            return 200L * count;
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
            else if ( !TryAppend( policy, out revision ) )
            {
                inputs = policy.SnapshotInputs( out revision );
                WriteSnapshot( policy.ConfigurationFingerprint, inputs );
                _savedIncomplete = inputs.Length > MaximumInputs;
            }

            policy.Inputs.Acknowledge( revision );
            _appendInterrupted = false;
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
            if ( _staleMarked || !IsAlreadySaved( policy ) )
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

        var created = !File.Exists( _stalePath );
        WriteMarker( StaleMarker, durable: true );
        if ( created )
        {
            LinuxDirectoryDurability.FlushParent( _stalePath );
        }

        _staleMarked = true;
    }

    // A clean record lost in a crash only costs one reconcile, so it is not flushed.
    private void ClearStale( )
    {
        if ( !_staleMarked && !IsMarkedStale( ) )
        {
            return;
        }

        WriteMarker( CleanMarker, durable: false );
        _staleMarked = false;
    }

    // Any content other than the clean record, including the empty file older
    // versions created, means stale.
    private bool IsMarkedStale( )
    {
        try
        {
            return File.Exists( _stalePath ) && File.ReadAllText( _stalePath, Encoding.ASCII ).Trim( ) != CleanMarker;
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            return true;
        }
    }

    private void WriteMarker( string text, bool durable )
    {
        var bytes = Encoding.ASCII.GetBytes( text );
        using var stream = new FileStream( _stalePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None );
        stream.Write( bytes );
        if ( stream.Length != bytes.Length )
        {
            stream.SetLength( bytes.Length );
        }

        if ( durable )
        {
            stream.Flush( flushToDisk: true );
        }
    }

    private bool MustCompact( IndexExclusionPolicy policy ) =>
        !ReferenceEquals( _savedPolicy, policy ) || _appendInterrupted || _savedIncomplete || IsStateUnavailable( ) ||
        _records > Math.Max( 128, policy.InputCount * 3 / 2 ) || policy.Inputs.PendingCount > Math.Max( 64, policy.InputCount / 4 );

    // A durable stale marker brackets the append. A crash or torn record
    // forces reconciliation. Compact atomically once the tail approaches the
    // size of its base, including across restarts.
    private bool TryAppend( IndexExclusionPolicy policy, out long revision )
    {
        revision = 0;
        if ( MustCompact( policy ) )
        {
            return false;
        }

        var changes = policy.Inputs.Changes( out revision );
        if ( changes is null )
        {
            return false;
        }

        MarkStale( );
        _appendInterrupted = true;
        using FileStream stream = new( _path, FileMode.Append, FileAccess.Write, FileShare.None );
        var start = stream.Position;
        using StreamWriter writer = new( stream, Encoding.UTF8, leaveOpen: true );
        foreach ( var (path, stamp) in changes )
        {
            writer.WriteLine( stamp is null ? $"x|{IndexStateEncoding.Encode( path )}|" : FormatInput( stamp ) );
        }

        writer.Flush( );
        stream.Flush( flushToDisk: true );
        _records += changes.Count;
        Interlocked.Add( ref _bytesWritten, stream.Position - start );

        return stream.Position <= MaximumStateBytes;
    }

    private static string FormatInput( PolicyInputStamp input ) =>
        TryFormatVersionedDirectory( input ) ?? string.Join( '|',
            new[] { input.Directory ? DirectoryRecordKind : FileRecordKind, IndexStateEncoding.Encode( input.Path ), input.Fingerprint }.Concat(
                input.Scopes.Select( IndexStateEncoding.Encode ) ) );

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
                    writer.WriteLine( FormatInput( input ) );
                }

                writer.Flush( );
                stream.Flush( flushToDisk: true );
            }
        }

        _records = inputs.Length;
        Interlocked.Add( ref _bytesWritten, new FileInfo( temporary ).Length );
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

    private bool IsIncompleteAlreadySaved( IndexExclusionPolicy policy )
    {
        return _savedIncomplete && ReferenceEquals( _savedPolicy, policy ) && policy.InputCount > MaximumInputs;
    }

    private bool IsAlreadySaved( IndexExclusionPolicy policy )
    {
        return ReferenceEquals( _savedPolicy, policy ) && _savedRevision == policy.InputRevision;
    }
}
