using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

internal interface IDirectoryWatchSink
{
    void OnChange( IncrementalEventKind kind, string path, string? oldPath );

    // Events were lost; the root must be reconciled.
    void OnOverflow( string rootPath );
    void OnHandlerFailure( string rootPath ) => OnOverflow( rootPath );
    void OnReaderElapsed( long elapsed ) { }

    void OnRootUnavailable( string rootPath, string message );
}

// Watches, in one inotify instance, only the directories that indexing
// traversal admits below one root, so excluded, hidden, generated, ignored,
// and privacy-denied trees and nested roots cost no watches. Changes are
// reported with paths under the configured root. When the kernel refuses a
// watch because the user's watch limit is reached, that directory and its
// subtree are counted as unwatched: nothing was lost from the event queue, so
// it is not an overflow and starts no reconcile.
internal sealed partial class InotifyTreeWatcher
{
    private const int NoSpace = InotifyNative.NoSpaceError;
    private const int TooManyInstances = 24;

    private readonly IInotifySystem _system;
    private IndexExclusionPolicy _policy;
    private readonly CanonicalPathBoundary _boundary;
    private readonly IndexRootOptions _options;
    private readonly bool _namesOnly;
    private readonly IReadOnlySet<string> _nestedRoots;
    private readonly IDirectoryWatchSink _sink;
    private readonly object _gate = new( );
    private readonly Dictionary<int, WatchNode> _nodes = [];
    private AuthorizedDirectory? _rootDirectory;
    private WatchNode? _root;
    private long _unwatchedDirectories;

    public InotifyTreeWatcher( IInotifySystem system, IndexExclusionPolicy policy, CanonicalPathBoundary boundary, IndexRootOptions options, string rootPath,
        IReadOnlySet<string> nestedRoots, IDirectoryWatchSink sink )
    {
        _system = system;
        _policy = policy;
        _boundary = boundary;
        _options = options;
        _namesOnly = FileIndexPolicyResolver.IndexesNamesOnly( options );
        _nestedRoots = nestedRoots;
        _sink = sink;
        RootPath = rootPath;
    }

    // The configured root path that reported changes start with.
    public string RootPath
    {
        get;
    }

    public string CanonicalRoot => _boundary.CanonicalRoot;
    public int Descriptor { get; private set; } = -1;

    // Why the root itself is not watched, when it is not.
    public string? Error
    {
        get;
        private set;
    }

    public bool InitialTraversalComplete { get; private set; }

    public bool IsWatching
    {
        get
        {
            lock ( _gate )
            {
                return _root is not null;
            }
        }
    }

    public int WatchedDirectoryCount
    {
        get
        {
            lock ( _gate )
            {
                return _nodes.Count;
            }
        }
    }

    // Directories the kernel refused to watch; their subtrees are unwatched.
    public long UnwatchedDirectoryCount => Interlocked.Read( ref _unwatchedDirectories );

    // Watches the root directory itself; WatchTree adds the rest.
    public bool Start( )
    {
        var descriptor = _system.CreateInstance( );
        if ( descriptor < 0 )
        {
            Error = GetInstanceFailureMessage( descriptor );

            return false;
        }

        Descriptor = descriptor;
        var rootDirectory = Volatile.Read( ref _policy ).EnterRoot( _boundary, _options, out var rootExclusion );
        Volatile.Write( ref _rootDirectory, rootDirectory );

        if ( rootDirectory is null )
        {
            _system.Close( descriptor );
            Descriptor = -1;

            if ( rootExclusion?.Reason == IndexExclusionReasons.ExcludedFolder )
            {
                Error = "An excluded folder contains the root, so nothing below it is watched.";
            }
            else
            {
                Error = "A privacy rule excludes the root, so nothing below it is watched.";
            }

            return false;
        }

        lock ( _gate )
        {
            var watch = _system.AddWatch( Descriptor, _boundary.CanonicalRoot, WatchMask );
            if ( watch < 0 )
            {
                _system.Close( descriptor );
                Descriptor = -1;
                Error = GetRootWatchFailureMessage( watch );

                return false;
            }

            _root = new WatchNode( watch, null, RootPath, _boundary.CanonicalRoot );
            _nodes.Add( watch, _root );
        }

        return true;
    }

    // Adds every admitted directory below the root. Event handling continues
    // between directories, so a large tree can be walked in the background.
    public void WatchTree( CancellationToken cancellationToken )
    {
        if ( Volatile.Read( ref _rootDirectory ) is { } rootDirectory )
        {
            InitialTraversalComplete = false;
            AddTree( rootDirectory, parent: null, RootPath, _boundary.CanonicalRoot, cancellationToken );
            cancellationToken.ThrowIfCancellationRequested( );
            InitialTraversalComplete = true;
        }
    }

    // Re-walks the root to add watches the kernel refused earlier, for example
    // after the limit was raised.
    public void RetryUnwatched( CancellationToken cancellationToken )
    {
        cancellationToken.ThrowIfCancellationRequested( );

        if ( !IsWatching || Interlocked.Exchange( ref _unwatchedDirectories, 0 ) == 0 )
        {
            return;
        }

        try
        {
            WatchTree( cancellationToken );
            cancellationToken.ThrowIfCancellationRequested( );
        }
        catch ( OperationCanceledException )
        {
            Interlocked.Increment( ref _unwatchedDirectories );

            throw;
        }
    }

    // An excluded folder change keeps the watches; a refresh of each changed
    // folder's parent then adds or removes the ones below it.
    internal void ReplacePolicy( IndexExclusionPolicy policy )
    {
        Volatile.Write( ref _policy, policy );
        Volatile.Write( ref _rootDirectory, policy.EnterRoot( _boundary, _options, out _ ) );
    }

    // Adds watches for directories a policy change admitted below a path, and
    // removes those it excluded among the children of each walked directory.
    public void Refresh( string path, CancellationToken token = default )
    {
        WatchNode? node;
        string canonicalPath;

        lock ( _gate )
        {
            node = FindDeepestNode( path );

            if ( node is null )
            {
                return;
            }

            canonicalPath = CanonicalPath( node );
        }

        var directory = _policy.EnterDirectory( _boundary, _options, canonicalPath, out _ );
        if ( directory is not null )
        {
            AddTree( directory, node.Parent, node.Name, node.CanonicalOverride, token );
        }
    }

    public void Close( )
    {
        lock ( _gate )
        {
            if ( Descriptor >= 0 )
            {
                _system.Close( Descriptor );
                Descriptor = -1;
            }

            _nodes.Clear( );
            _root = null;
        }
    }

    // Events were read but could not be applied; the root must be reconciled.
    public void ReportLostEvents( ) => _sink.OnHandlerFailure( RootPath );

    public void ReportReaderElapsed( long elapsed ) => _sink.OnReaderElapsed( elapsed );

    internal IReadOnlyList<string> SnapshotWatchedPaths( )
    {
        lock ( _gate )
        {
            return
            [
                .. _nodes
                    .Values.Select( ReportedPath )
                    .Order( StringComparer.Ordinal )
            ];
        }
    }

    // Watches a directory and every admitted directory below it, one
    // directory per lock so events keep flowing. A directory that is already
    // watched is walked again, so a retry or refresh finds what is missing
    // below it. A refused watch leaves that subtree unwalked.
    private void AddTree( AuthorizedDirectory start, WatchNode? parent, string name, string? canonicalOverride, CancellationToken cancellationToken )
    {
        HashSet<int> visited = [];
        Stack<PendingWatch> pending = new( );
        pending.Push( new PendingWatch( start, parent, name, canonicalOverride ) );

        while ( pending.TryPop( out var next ) && !cancellationToken.IsCancellationRequested )
        {
            var node = WatchDirectory( next, visited );
            if ( node is null )
            {
                continue;
            }

            WatchNode[] previousChildren;

            lock ( _gate )
            {
                previousChildren = [.. node.Children];
            }

            var children = AdmittedChildren( next.Directory, cancellationToken );
            if ( children is null )
            {
                continue;
            }

            RemoveExcludedChildren( previousChildren, children );

            foreach ( var child in children )
            {
                pending.Push( new PendingWatch( child.Directory, node, child.Name, child.CanonicalOverride ) );
            }
        }
    }

    private WatchNode? WatchDirectory( PendingWatch next, HashSet<int> visited )
    {
        lock ( _gate )
        {
            if ( CannotWatchChild( next ) )
            {
                return null;
            }

            // Pending children were authorized before they reached this walk.
            // A parent replaced in the meantime must not redirect a kernel watch.
            if ( !IsCurrentDirectory( next.Directory.Path ) )
            {
                return null;
            }

            var watch = _system.AddWatch( Descriptor, next.Directory.Path, WatchMask );
            if ( watch == -NoSpace )
            {
                Interlocked.Increment( ref _unwatchedDirectories );

                return null;
            }

            if ( watch < 0 || !visited.Add( watch ) )
            {
                return null;
            }

            if ( _nodes.TryGetValue( watch, out var existing ) )
            {
                return existing;
            }

            WatchNode node = new( watch, next.Parent, next.Name, next.CanonicalOverride );
            _nodes.Add( watch, node );

            if ( next.Parent is null )
            {
                _root = node;
            }
            else
            {
                next.Parent.SetChild( node );
            }

            return node;
        }
    }

    // A parent removed while the walk was below it (moved or deleted) takes
    // its unwalked children with it.
    private bool IsRegistered( WatchNode node ) =>
        _nodes.TryGetValue( node.Watch, out var registered ) && ReferenceEquals( registered, node );

    private List<AdmittedChild>? AdmittedChildren( AuthorizedDirectory directory, CancellationToken cancellationToken )
    {
        if ( !IsCurrentDirectory( directory.Path ) )
        {
            return null;
        }

        List<AdmittedChild> children = [];

        try
        {
            foreach ( var entry in Directory.EnumerateDirectories( directory.Path ) )
            {
                cancellationToken.ThrowIfCancellationRequested( );
                var child = AdmitChild( directory, entry );
                if ( child is not null )
                {
                    children.Add( child.Value );
                }
            }
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            // An unavailable enumeration cannot show which existing children
            // became excluded, so keep their watches until a later refresh.
            return null;
        }

        return children;
    }

    private bool IsCurrentDirectory( string path ) =>
        _boundary.IsCurrent( ) &&
        _boundary.TryResolve( path, _options.FollowSymbolicLinks, out var verifiedPath ) &&
        string.Equals( path, verifiedPath, StringComparison.Ordinal );

    // Policy refreshes both acquire newly admitted watches and release trees
    // that became ignored or generated. Keep the directory itself watched so
    // another rule change can admit those trees again.
    private void RemoveExcludedChildren( WatchNode[] previousChildren, List<AdmittedChild> admitted )
    {
        var names = admitted
            .Select( static child => child.Name )
            .ToHashSet( StringComparer.Ordinal );

        lock ( _gate )
        {
            // A child created while the directory was enumerated is handled by
            // its own event; only inspect watches present before enumeration.
            foreach ( var child in previousChildren )
            {
                if ( IsMissingRegisteredChild( names, child ) )
                {
                    RemoveSubtree( child, removeWatches: true );
                }
            }
        }
    }

    // The traversal's own decision for a child directory. Nested roots are
    // watched by their own root, once.
    private AdmittedChild? AdmitChild( AuthorizedDirectory parent, string path )
    {
        var name = Path.GetFileName( path );

        if ( !LinuxMountIdentity.TryGetEntry( path, out var status ) )
        {
            return null;
        }

        if ( status.SymbolicLink )
        {
            return AdmitLinkedChild( path, name );
        }

        if ( CannotAdmitDirectory( parent, path, status, out var child ) )
        {
            return null;
        }

        return new AdmittedChild( child, name, null );
    }

    private AdmittedChild? AdmitLinkedChild( string path, string name )
    {
        if ( CannotResolveDirectoryLink( path, out var target ) )
        {
            return null;
        }

        var linked = _policy.EnterDirectory( _boundary, _options, target, out _ );

        return linked is null ? null : new AdmittedChild( linked, name, target );
    }

    private string ReportedPath( WatchNode node ) =>
        node.Parent is null ? RootPath : Path.Join( ReportedPath( node.Parent ), node.Name );

    private static string CanonicalPath( WatchNode node ) =>
        node.CanonicalOverride ?? Path.Join( CanonicalPath( node.Parent! ), node.Name );

    // A folder the policy now excludes takes the watches below it. Everything
    // below an excluded folder is excluded too, so nothing is walked.
    internal void RemoveWatchedSubtree( string path )
    {
        lock ( _gate )
        {
            var node = FindDeepestNode( path );
            if ( node?.Parent is not null && string.Equals( ReportedPath( node ), path, StringComparison.Ordinal ) )
            {
                RemoveSubtree( node, removeWatches: true );
            }
        }
    }

    private WatchNode? FindDeepestNode( string path )
    {
        var node = _root;
        if ( IsOutsideWatchedRoot( path, node ) )
        {
            return null;
        }

        var relative = Path.GetRelativePath( RootPath, path );
        if ( relative == "." )
        {
            return node;
        }

        foreach ( var segment in relative.Split( Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries ) )
        {
            var child = node.GetChild( segment );
            if ( child is null )
            {
                break;
            }

            node = child;
        }

        return node;
    }

    private void RemoveSubtree( WatchNode node, bool removeWatches )
    {
        node.Parent?.RemoveChild( node );
        Stack<WatchNode> pending = new( );
        pending.Push( node );

        while ( pending.TryPop( out var current ) )
        {
            _nodes.Remove( current.Watch );

            if ( removeWatches )
            {
                _system.RemoveWatch( Descriptor, current.Watch );
            }

            foreach ( var child in current.Children )
            {
                pending.Push( child );
            }
        }

        if ( ReferenceEquals( node, _root ) )
        {
            _root = null;
        }
    }

    private readonly record struct PendingWatch( AuthorizedDirectory Directory, WatchNode? Parent, string Name, string? CanonicalOverride );

    private readonly record struct AdmittedChild( AuthorizedDirectory Directory, string Name, string? CanonicalOverride );

    private bool CannotWatchChild( PendingWatch next )
    {
        return Descriptor < 0 || (next.Parent is not null && !IsRegistered( next.Parent ));
    }

    private bool IsMissingRegisteredChild( HashSet<string> names, WatchNode child )
    {
        return IsRegistered( child ) && !names.Contains( child.Name );
    }

    private bool IsOutsideWatchedRoot( string path, [NotNullWhen( false )] WatchNode? node )
    {
        return node is null || !IndexExclusionPolicy.IsWithin( path, RootPath );
    }

    private bool CannotAdmitDirectory( AuthorizedDirectory parent, string path, LinuxEntryStatus status, [NotNullWhen( false )] out AuthorizedDirectory? child )
    {
        child = default;

        return !status.Directory ||
               !_boundary.IsOnRootMount( status.MountId ) ||
               _policy.MatchChild( parent, path, directory: true, out child ) is not null ||
               child is null ||
               _nestedRoots.Contains( path );
    }

    private bool CannotResolveDirectoryLink( string path, [NotNullWhen( false )] out string? target )
    {
        target = default;

        return !_options.FollowSymbolicLinks ||
               !_boundary.TryResolve( path, followSymbolicLinks: true, out target ) ||
               !Directory.Exists( target ) ||
               _nestedRoots.Contains( target ) ||
               _policy.Match( _boundary, _options, path, target, directory: true ) is not null;
    }

    private static string GetInstanceFailureMessage( int descriptor )
    {
        if ( descriptor == -TooManyInstances )
        {
            return "The inotify instance limit (fs.inotify.max_user_instances) is reached.";
        }

        return $"Could not create an inotify instance (errno {-descriptor}).";
    }

    private static string GetRootWatchFailureMessage( int watch )
    {
        if ( watch == -NoSpace )
        {
            return "The inotify watch limit (fs.inotify.max_user_watches) is reached.";
        }

        return "The root directory could not be watched.";
    }
}
