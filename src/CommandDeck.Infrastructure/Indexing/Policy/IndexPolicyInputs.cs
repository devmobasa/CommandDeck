using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace CommandDeck;

internal sealed partial class IndexPolicyInputs
{
    private const string SymlinkFingerprint = "symlink";
    private const string OversizedFingerprint = "too-large";
    private const string OversizedRuleReason = "rule-file-too-large";
    private const string ChangedFingerprint = "changed";
    private const string ChangedRuleReason = "rule-file-changed-during-read";
    private const string MissingFingerprint = "missing";
    private const string UnreadableFingerprint = "unreadable";
    private const string UnreadableRuleReason = "rule-file-unreadable";

    // Most folders hold no marker; they share one fingerprint string.
    internal static readonly string EmptyMarkerFingerprint = Hash( "" );

    internal const int MaximumRuleBytes = ByteUnits.BytesPerMebibyte;
    private readonly ConcurrentDictionary<string, CachedMarkers> _directories = new( StringComparer.Ordinal );
    private readonly ConcurrentDictionary<string, CachedText> _files = new( StringComparer.Ordinal );
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _controlScopes = new( StringComparer.Ordinal );
    private readonly ConcurrentDictionary<string, PolicyInputStamp> _observed = new( StringComparer.Ordinal );

    // The control files in ordinal order, so ControlScopes finds the ones at or
    // below a changed path by a range lookup. A home-folder root registers tens of
    // thousands, and every watcher event asks. Guarded by _observationLock.
    private readonly SortedSet<string> _controlFileOrder = new( StringComparer.Ordinal );
    private readonly object _observationLock = new( );
    private long _revision;
    private long _controlVersion;

    public long Revision => Interlocked.Read( ref _revision );

    // Changes whenever a control file or one of its scopes is added or removed.
    public long ControlVersion => Interlocked.Read( ref _controlVersion );

    public int ObservedCount => _observed.Count;

    public IReadOnlySet<string> Markers( string directory )
    {
        // Traversal asks once per directory, so the version is one status call.
        var version = LinuxMountIdentity.GetVersion( directory );
        if ( NeedsMarkerRefresh( directory, version, out var cached ) )
        {
            var names = ReadMarkers( directory );
            cached = new CachedMarkers( version, names, MarkerFingerprint( names ) );
            _directories[directory] = cached;
        }

        Observe( directory, directory: true, cached.Fingerprint );

        return cached.Names;
    }

    internal bool ControlChangedSinceObservation( string path ) =>
        _observed.TryGetValue( path, out var stamp ) && !stamp.Directory && ReadBoundedText( path ).Fingerprint != stamp.Fingerprint;

    public PolicyText ReadText( string path )
    {
        var version = LinuxMountIdentity.GetVersion( path );
        if ( NeedsTextRefresh( path, version, out var cached ) )
        {
            cached = new CachedText( version, ReadBoundedText( path ) );
            _files[path] = cached;
        }

        Observe( path, directory: false, cached.Text.Fingerprint );

        return cached.Text;
    }

    public void Invalidate( string path )
    {
        _files.TryRemove( path, out _ );
        _directories.TryRemove( path, out _ );
        var parent = Path.GetDirectoryName( path );
        if ( parent is not null )
        {
            _directories.TryRemove( parent, out _ );
        }
    }

    public void RegisterControlFile( string path, string scope )
    {
        lock ( _observationLock )
        {
            if ( _controlScopes
                .GetOrAdd( path, static _ => new ConcurrentDictionary<string, byte>( StringComparer.Ordinal ) )
                .TryAdd( scope, 0 ) )
            {
                _pruneOrder.Add( (scope, path) );
                Changed( path );
                Interlocked.Increment( ref _controlVersion );
            }

            _controlFileOrder.Add( path );
        }
    }

    public void PruneControlScopes( IReadOnlyList<string> roots )
    {
        lock ( _observationLock )
        {
            foreach ( var entry in _controlScopes )
            {
                foreach ( var scope in entry.Value.Keys )
                {
                    if ( IsOutsideRegisteredRoots( roots, scope ) && entry.Value.TryRemove( scope, out _ ) )
                    {
                        _pruneOrder.Remove( (scope, entry.Key) );
                        Changed( entry.Key );
                        Interlocked.Increment( ref _controlVersion );
                    }
                }

                if ( entry.Value.IsEmpty )
                {
                    _controlScopes.TryRemove( entry.Key, out _ );
                    _controlFileOrder.Remove( entry.Key );
                    Interlocked.Increment( ref _controlVersion );
                    _observed.TryRemove( entry.Key, out _ );
                    _pruneOrder.Remove( (entry.Key, null) );
                    _files.TryRemove( entry.Key, out _ );
                    Changed( entry.Key );
                }
            }
        }
    }

    public string[] ControlFiles( ) => _controlScopes.Keys.ToArray( );

    // The scopes of the control file at changedPath and of every control file below it.
    public IEnumerable<string> ControlScopes( string changedPath )
    {
        var directory = changedPath.TrimEnd( '/' );
        var prefix = directory + "/";
        List<string> scopes = [];

        lock ( _observationLock )
        {
            if ( !prefix.Equals( changedPath, StringComparison.Ordinal ) )
            {
                AddControlScopes( changedPath, scopes );
            }

            // '0' follows '/' in ordinal order, so the view holds every path that
            // starts with the prefix, and at most one more: the bound itself.
            foreach ( var path in _controlFileOrder.GetViewBetween( prefix, directory + "0" ) )
            {
                if ( path.StartsWith( prefix, StringComparison.Ordinal ) )
                {
                    AddControlScopes( path, scopes );
                }
            }
        }

        return scopes;
    }

    // A folder's stat version and marker names let startup trust its record
    // after one status call instead of listing the folder again.
    private PolicyInputStamp WithSavedState( PolicyInputStamp stamp )
    {
        var scopes = _controlScopes.TryGetValue( stamp.Path, out var registered ) ? registered.Keys.ToArray( ) : [];
        if ( stamp.Directory && _directories.TryGetValue( stamp.Path, out var cached ) &&
             string.Equals( cached.Fingerprint, stamp.Fingerprint, StringComparison.Ordinal ) && cached.Version.Exists )
        {
            return stamp with { Scopes = scopes, Version = cached.Version, MarkerNames = cached.Names.Order( StringComparer.Ordinal ).ToArray( ) };
        }

        return stamp with { Scopes = scopes };
    }

    private void AddControlScopes( string path, List<string> scopes )
    {
        if ( _controlScopes.TryGetValue( path, out var registered ) )
        {
            scopes.AddRange( registered.Keys );
        }
    }

    public PolicyInputStamp[] Snapshot( out long revision )
    {
        lock ( _observationLock )
        {
            revision = _revision;

            return _observed
                .Values.Select( stamp => WithSavedState( stamp ) )
                .ToArray( );
        }
    }

    public bool RestoreIfCurrent( IReadOnlyList<PolicyInputStamp> stamps, CancellationToken cancellationToken = default ) =>
        RestoreCurrent( stamps, static _ => false, out _, cancellationToken );

    // Inputs that changed since the snapshot come back in changed, with their
    // current fingerprints, and accept decides whether the rest is restored.
    // Only the unchanged inputs are observed here: the caller records the
    // changed ones once it has arranged to rescan what they govern.
    public bool RestoreCurrent( IReadOnlyList<PolicyInputStamp> stamps, Func<IReadOnlyList<PolicyInputChange>, bool> accept,
        out PolicyInputChange[] changed, CancellationToken cancellationToken = default )
    {
        Dictionary<string, CachedMarkers> markers = new( StringComparer.Ordinal );
        Dictionary<string, CachedText> texts = new( StringComparer.Ordinal );
        List<PolicyInputChange> different = [];

        foreach ( var stamp in stamps )
        {
            cancellationToken.ThrowIfCancellationRequested( );
            var current = ReadCurrentFingerprint( stamp, markers, texts );
            if ( !string.Equals( current, stamp.Fingerprint, StringComparison.Ordinal ) )
            {
                different.Add( new PolicyInputChange( stamp with { Fingerprint = current, Version = null, MarkerNames = null },
                    ChangedMarkerNames( stamp, markers ) ) );
            }
        }

        changed = [.. different];
        if ( changed.Length > 0 && !accept( changed ) )
        {
            changed = [];

            return false;
        }

        // Startup then walks the same directories and rule files, and all of
        // them were read just now, so the snapshot keeps what it read. A
        // rejected one keeps nothing: the full scan that follows reads it all.
        HashSet<string> skipped = changed.Select( static change => change.Current.Path ).ToHashSet( StringComparer.Ordinal );
        foreach ( (var path, var cached) in markers )
        {
            _directories[path] = cached;
        }

        foreach ( (var path, var cached) in texts )
        {
            _files[path] = cached;
        }

        foreach ( var stamp in stamps )
        {
            cancellationToken.ThrowIfCancellationRequested( );
            if ( !skipped.Contains( stamp.Path ) )
            {
                ObserveStamp( stamp );
            }
        }

        return true;
    }

    // The marker names a folder gained or lost, when its saved names are known.
    private static string[]? ChangedMarkerNames( PolicyInputStamp saved, Dictionary<string, CachedMarkers> markers )
    {
        if ( !saved.Directory || saved.MarkerNames is not { } before || !markers.TryGetValue( saved.Path, out var current ) )
        {
            return null;
        }

        return [.. before.Where( name => !current.Names.Contains( name ) ).Concat( current.Names.Where( name => !before.Contains( name ) ) )];
    }

    // Records inputs that changed while CommandDeck was stopped once the
    // snapshot is acknowledged, so the next save appends them.
    public void ObserveChanged( IEnumerable<PolicyInputStamp> stamps )
    {
        foreach ( var stamp in stamps )
        {
            ObserveStamp( stamp );
        }
    }

    private void ObserveStamp( PolicyInputStamp stamp )
    {
        Observe( stamp.Path, stamp.Directory, stamp.Fingerprint );

        foreach ( var scope in stamp.Scopes )
        {
            RegisterControlFile( stamp.Path, scope );
        }
    }

    internal static bool IsMarkerName( string name ) =>
        name is IndexingConstants.GitDirectoryName or RepositoryFileNames.GitIgnoreFileName or IndexingConstants.PythonEnvironmentMarker
            or IndexingConstants.CacheDirectoryTag ||
        ProjectMarkerNames.IsMarker( name ) ||
        IsDotNetProject( name );

    internal static bool IsDotNetProject( string name ) => Path.GetExtension( name ) is ".csproj" or ".fsproj" or ".vbproj";

    internal void Observe( string path, bool directory, string fingerprint )
    {
        lock ( _observationLock )
        {
            if ( IsUnchangedObservation( path, directory, fingerprint ) )
            {
                return;
            }

            _pruneOrder.Add( (path, null) );
            _observed[path] = new PolicyInputStamp( path, directory, fingerprint );
            Changed( path );
        }
    }

    private static HashSet<string> ReadMarkers( string directory, bool restoring = false )
    {
        HashSet<string> names = new( StringComparer.Ordinal );

        try
        {
            foreach ( var entry in Directory.EnumerateFileSystemEntries( directory ) )
            {
                var name = Path.GetFileName( entry );
                if ( !IsMarkerName( name ) )
                {
                    continue;
                }

                var attributes = File.GetAttributes( entry );
                if ( (attributes & FileAttributes.ReparsePoint) != 0 )
                {
                    continue;
                }

                if ( IsNotMarkerDirectory( name, attributes ) )
                {
                    names.Add( name );
                }
            }
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            if ( restoring )
            {
                throw;
            }

            // Traversal reports unavailable directories; incomplete marker discovery
            // never turns an ambiguous user directory into a generated directory.
            names.Clear( );
        }

        return names;
    }

    private static string MarkerFingerprint( IReadOnlyCollection<string> names ) =>
        names.Count == 0 ? EmptyMarkerFingerprint : Hash( string.Join( '\0', names.Order( StringComparer.Ordinal ) ) );

    private static PolicyText ReadBoundedText( string path )
    {
        try
        {
            var attributes = File.GetAttributes( path );
            if ( (attributes & FileAttributes.ReparsePoint) != 0 )
            {
                return new PolicyText( "", SymlinkFingerprint, null );
            }

            using var opened = SafeRegularFile.Open( path );
            if ( opened.Length > MaximumRuleBytes )
            {
                return new PolicyText( "", OversizedFingerprint, OversizedRuleReason );
            }

            var bytes = new byte[checked(( int ) opened.Length)];
            var total = 0;
            while ( total < bytes.Length )
            {
                var count = RandomAccess.Read( opened.Handle, bytes.AsSpan( total ), total );
                if ( count == 0 )
                {
                    break;
                }

                total += count;
            }

            if ( total != bytes.Length )
            {
                return new PolicyText( "", ChangedFingerprint, ChangedRuleReason );
            }

            var text = new UTF8Encoding( false, true ).GetString( bytes );

            return new PolicyText( text, Convert.ToHexString( SHA256.HashData( bytes ) ), null );
        }
        catch ( Exception exception ) when ( exception is FileNotFoundException or DirectoryNotFoundException )
        {
            return new PolicyText( "", MissingFingerprint, null );
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or InvalidOperationException or DecoderFallbackException )
        {
            return new PolicyText( "", UnreadableFingerprint, UnreadableRuleReason );
        }
    }

    private static string Hash( string value ) => Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( value ) ) );

    private sealed record CachedMarkers( LinuxPathVersion Version, HashSet<string> Names, string Fingerprint );

    private sealed record CachedText( LinuxPathVersion Version, PolicyText Text );

    private static bool IsOutsideRegisteredRoots( IReadOnlyList<string> roots, string scope )
    {
        return !roots.Any( root => Within( scope, root ) || Within( root, scope ) );
    }

    private bool IsUnchangedObservation( string path, bool directory, string fingerprint )
    {
        return _observed.TryGetValue( path, out var previous ) && previous.Directory == directory && previous.Fingerprint == fingerprint;
    }

    private static bool IsNotMarkerDirectory( string name, FileAttributes attributes )
    {
        return name == IndexingConstants.GitDirectoryName || (attributes & FileAttributes.Directory) == 0;
    }

    // Reads one input as Markers and ReadText would cache it: under the version
    // taken before the read, so a change made since is read again.
    private static string ReadCurrentFingerprint( PolicyInputStamp stamp, Dictionary<string, CachedMarkers> markers, Dictionary<string, CachedText> texts )
    {
        var version = LinuxMountIdentity.GetVersion( stamp.Path );

        // An unchanged folder status means no entry was added, removed or renamed,
        // so the saved marker names are still its names.
        if ( stamp is { Directory: true, Version: { } saved, MarkerNames: { } savedNames } && version.Exists && version == saved )
        {
            CachedMarkers restored = new( version, savedNames.ToHashSet( StringComparer.Ordinal ), MarkerFingerprint( savedNames ) );
            markers[stamp.Path] = restored;

            return restored.Fingerprint;
        }

        if ( stamp.Directory )
        {
            var names = ReadMarkers( stamp.Path, restoring: true );
            CachedMarkers cachedMarkers = new( version, names, MarkerFingerprint( names ) );
            markers[stamp.Path] = cachedMarkers;

            return cachedMarkers.Fingerprint;
        }

        CachedText cachedText = new( version, ReadBoundedText( stamp.Path ) );
        texts[stamp.Path] = cachedText;

        return cachedText.Text.Fingerprint;
    }

    private static bool Within( string path, string root ) =>
        string.Equals( path, root, StringComparison.Ordinal ) ||
        path.StartsWith( root.TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar, StringComparison.Ordinal );

    private bool NeedsMarkerRefresh( string directory, LinuxPathVersion version, [NotNullWhen( false )] out CachedMarkers? cached )
    {
        cached = default;

        return !_directories.TryGetValue( directory, out cached ) || cached.Version != version;
    }

    private bool NeedsTextRefresh( string path, LinuxPathVersion version, [NotNullWhen( false )] out CachedText? cached )
    {
        cached = default;

        return !_files.TryGetValue( path, out cached ) || cached.Version != version;
    }
}

internal sealed record PolicyText( string Text, string Fingerprint, string? Error );

// An input that changed while CommandDeck was stopped, with its current
// fingerprint and, for a folder whose saved names are known, the marker
// names it gained or lost.
internal sealed record PolicyInputChange( PolicyInputStamp Current, string[]? ChangedMarkers );

internal sealed record PolicyInputStamp( string Path, bool Directory, string Fingerprint )
{
    public string[] Scopes { get; init; } = [];

    // A folder's status and marker names when it was last listed.
    public LinuxPathVersion? Version { get; init; }
    public string[]? MarkerNames { get; init; }
}
