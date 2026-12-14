using System.Diagnostics;

namespace CommandDeck;

internal sealed partial class IndexPolicyInputs
{
    private HashSet<string>? _dirty;

    public int PendingCount
    {
        get
        {
            lock ( _observationLock )
            {
                return _dirty?.Count ?? ObservedCount;
            }
        }
    }

    private void Changed( string path )
    {
        _dirty?.Add( path );
        Interlocked.Increment( ref _revision );
    }

    // Only the store that owns the snapshot starts tracking changes. A
    // concurrent observation during serialization must survive acknowledgement.
    public void Acknowledge( long revision )
    {
        lock ( _observationLock )
        {
            if ( revision == _revision )
            {
                _dirty = new( StringComparer.Ordinal );
            }
        }
    }

    public Dictionary<string, PolicyInputStamp?>? Changes( out long revision )
    {
        lock ( _observationLock )
        {
            revision = _revision;
            if ( _dirty is null || _dirty.Count > Math.Max( 64, _observed.Count / 4 ) )
            {
                return null;
            }

            return _dirty.ToDictionary( static path => path,
                path => _observed.TryGetValue( path, out var stamp ) ? WithSavedState( stamp ) : null, StringComparer.Ordinal );
        }
    }

    public bool ObservedDirectory( string path ) => _observed.TryGetValue( path, out var stamp ) && stamp.Directory;

    // Index both observations and the owning scopes of shared Git controls.
    // The control file itself may be outside the subtree being retired.
    private readonly SortedSet<(string Path, string? Control)> _pruneOrder = new(
        Comparer<(string Path, string? Control)>.Create( static ( left, right ) =>
        {
            var order = string.CompareOrdinal( left.Path, right.Path );

            return order != 0 ? order : string.CompareOrdinal( left.Control, right.Control );
        } ) );

    internal long LastPruneLockTicks { get; private set; }

    private HashSet<string> PruneCandidates( string[] scopes, CancellationToken token )
    {
        HashSet<string> candidates = new( StringComparer.Ordinal );
        foreach ( var scope in IncrementalIndexEngine.CollapseNestedScopes( scopes ) )
        {
            var directory = Path.TrimEndingDirectorySeparator( scope );
            var prefix = directory.TrimEnd( '/' ) + "/";
            lock ( _observationLock )
            {
                var started = Stopwatch.GetTimestamp( );
                // Keep the exact key separate so deleting "work" never walks all
                // its "work-*" siblings. Paths cannot contain a NUL character.
                foreach ( var (path, control) in _pruneOrder.GetViewBetween( (directory, null), (directory + '\0', null) ) )
                {
                    token.ThrowIfCancellationRequested( );
                    candidates.Add( control ?? path );
                }

                // '0' immediately follows '/' in ordinal order.
                var range = _pruneOrder.GetViewBetween( (prefix, null), (directory.TrimEnd( '/' ) + "0", null) );
                foreach ( var (path, control) in range )
                {
                    token.ThrowIfCancellationRequested( );
                    if ( path.StartsWith( prefix, StringComparison.Ordinal ) )
                    {
                        candidates.Add( control ?? path );
                    }
                }

                LastPruneLockTicks += Stopwatch.GetTimestamp( ) - started;
            }
        }

        return candidates;
    }

    public void Prune( string[] scopes, Func<string, bool> obsolete, Func<string, string, bool> retired,
        Action<string> forget, CancellationToken token )
    {
        LastPruneLockTicks = 0;
        foreach ( var path in PruneCandidates( scopes, token ) )
        {
            token.ThrowIfCancellationRequested( );
            if ( !_observed.ContainsKey( path ) || (!_controlScopes.ContainsKey( path ) && !obsolete( path )) )
            {
                continue;
            }

            lock ( _observationLock )
            {
                var started = Stopwatch.GetTimestamp( );
                PruneUnderLock( path, obsolete, retired, forget );
                LastPruneLockTicks += Stopwatch.GetTimestamp( ) - started;
            }
        }
    }

    private void PruneUnderLock( string path, Func<string, bool> obsolete, Func<string, string, bool> retired, Action<string> forget )
    {
        if ( _controlScopes.TryGetValue( path, out var scopes ) )
        {
            foreach ( var scope in scopes.Keys.Where( scope => obsolete( scope ) || retired( path, scope ) ) )
            {
                scopes.TryRemove( scope, out _ );
                _pruneOrder.Remove( (scope, path) );
                Changed( path );
                Interlocked.Increment( ref _controlVersion );
            }

            if ( !scopes.IsEmpty )
            {
                return;
            }

            _controlScopes.TryRemove( path, out _ );
            _controlFileOrder.Remove( path );
        }
        else if ( !obsolete( path ) )
        {
            // A checkout recreated the directory after the first probe.
            return;
        }

        _directories.TryRemove( path, out _ );
        _files.TryRemove( path, out _ );
        _observed.TryRemove( path, out _ );
        _pruneOrder.Remove( (path, null) );
        forget( path );
        Changed( path );
    }
}

internal sealed partial class IndexExclusionPolicy
{
    internal IndexPolicyInputs Inputs => _inputs;

    // Cache-tag checks can observe a directory before a hidden-name or glob
    // rule rejects it. Retire that observation without journaling a private path.
    internal void ForgetRejectedDirectory( string path )
    {
        if ( _inputs.ObservedDirectory( path ) && IndexPathProbe.Missing( path ) )
        {
            PruneInputs( [path], [], CancellationToken.None );
        }
    }

    // A missing control file can still be an input of another live worktree.
    // Its scope, rather than the location of the file, owns that registration.
    public void PruneInputs( HashSet<string> scopes, HashSet<string> excluded, CancellationToken token )
    {
        if ( scopes.Count == 0 && excluded.Count == 0 )
        {
            return;
        }

        var roots = excluded.Count == 0 ? [] : GetCanonicalRoots( );
        _inputs.Prune( [.. scopes, .. excluded], Obsolete, Retired, _repository.Forget, token );

        bool Retired( string file, string scope )
        {
            if ( !WithinScope( scope, scopes ) )
            {
                return false;
            }

            // Above a root, missing ignore files must stay registered. Inside
            // the scope, creation is covered by the directory watch and markers.
            if ( file == Path.Combine( scope, RepositoryFileNames.GitIgnoreFileName ) )
            {
                return IndexPathProbe.Missing( file );
            }

            return IndexPathProbe.Missing( Path.Combine( scope, IndexingConstants.GitDirectoryName ) );
        }

        bool Obsolete( string path )
        {
            if ( WithinScope( path, scopes ) && IndexPathProbe.Missing( path, directory: _inputs.ObservedDirectory( path ) ) )
            {
                return true;
            }

            if ( excluded.Count == 0 || roots.Contains( path, StringComparer.Ordinal ) ||
                 Path.GetFileName( path ) == IndexingConstants.CacheDirectoryTag )
            {
                return false;
            }

            // Keep the marker of an excluded directory and any nested root.
            for ( var parent = Path.GetDirectoryName( path ); parent is not null; parent = Path.GetDirectoryName( parent ) )
            {
                if ( roots.Contains( parent, StringComparer.Ordinal ) )
                {
                    break;
                }

                if ( excluded.Contains( parent ) )
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static bool WithinScope( string path, HashSet<string> scopes )
    {
        if ( scopes.Count < 8 )
        {
            foreach ( var scope in scopes )
            {
                if ( IsWithin( path, scope ) )
                {
                    return true;
                }
            }

            return false;
        }

        for ( var parent = path; parent is not null; parent = Path.GetDirectoryName( parent ) )
        {
            if ( scopes.Contains( parent ) )
            {
                return true;
            }
        }

        return false;
    }
}
