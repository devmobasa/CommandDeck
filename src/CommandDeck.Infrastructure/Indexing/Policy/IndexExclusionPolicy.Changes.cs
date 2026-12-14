using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

internal sealed partial class IndexExclusionPolicy
{
    private const string RepositoryExcludeSuffix = "/.git/info/exclude";

    private readonly object _externalControlLock = new( );
    private string[] _externalControlRoots = [];
    private string[] _externalControlFiles = [];
    private long _externalControlVersion = -1;

    public bool ShouldObserve( string path )
    {
        var root = FindRoot( path );
        if ( root is null )
        {
            return false;
        }

        if ( !root.Value.Boundary.TryMapPath( path, root.Value.Options.FollowSymbolicLinks, out var canonicalPath ) )
        {
            return false;
        }

        // A deleted directory has no attributes. Its surviving ancestors still
        // enforce subtree exclusions; retaining the leaf event removes stale rows.
        return Match( root.Value.Boundary, root.Value.Options, path, canonicalPath, Directory.Exists( canonicalPath ) ) is null;
    }

    public string[] RuleChangeScopes( string path )
    {
        var registered = _inputs
            .ControlScopes( path )
            .ToArray( );

        var name = Path.GetFileName( path );
        if ( IsUnrelatedControlFile( path, registered, name ) )
        {
            return [];
        }

        _inputs.Invalidate( path );
        List<string> scopes = [.. registered];
        var root = FindRoot( path );
        var parent = Path.GetDirectoryName( path );

        if ( root is not null )
        {
            if ( parent is not null )
            {
                var options = root.Value.Options;
                string? scope = null;

                if ( IsRepositoryRuleChange( name, options ) )
                {
                    scope = parent;
                }
                else if ( name == IndexingConstants.CacheDirectoryTag )
                {
                    // The tagged folder itself comes and goes, so its parent rescans.
                    scope = Path.GetDirectoryName( parent );
                }
                else if ( IsGeneratedMarkerChange( name, options ) )
                {
                    scope = name == IndexingConstants.PythonEnvironmentMarker ? Path.GetDirectoryName( parent ) : parent;
                }
                else if ( IsRepositoryExcludeChange( path, options ) )
                {
                    scope = Path.GetDirectoryName( Path.GetDirectoryName( parent ) );
                }

                if ( IsObservableScope( scope ) )
                {
                    scopes.Add( scope );
                }
            }
        }

        return scopes
            .SelectMany( AffectedScopes )
            .Distinct( StringComparer.Ordinal )
            .ToArray( );
    }

    // The folders to rescan for inputs that changed while CommandDeck was
    // stopped, or null when a full scan is required or cheaper: a rule file
    // with no known scope, a change at or above a root, or too many folders.
    // It reads only paths, so judging a restore observes nothing.
    public string[]? OfflineChangeScopes( IReadOnlyList<PolicyInputChange> inputs, int maximumScopes )
    {
        HashSet<string> scopes = new( StringComparer.Ordinal );
        var roots = ResolveRoots( );

        foreach ( var input in inputs )
        {
            foreach ( var scope in InputScopes( input ) ?? [null] )
            {
                if ( scope is null || roots.Any( root => ContainsRoot( scope, root.Boundary ) ) )
                {
                    return null;
                }

                if ( roots.Any( root => root.Boundary.Contains( scope ) ) )
                {
                    scopes.Add( Path.TrimEndingDirectorySeparator( scope ) );
                }
            }
        }

        // A repository rule names every folder below it; the outermost cover the rest.
        var outermost = scopes
            .Where( scope => !HasAncestorIn( scope, scopes ) )
            .ToArray( );

        return outermost.Length > maximumScopes ? null : outermost;
    }

    // The folders of built-in rules added since a snapshot of the given
    // configuration, as an upgrade adds one or two. A candidate leaves those
    // rules out and must reproduce the saved fingerprint exactly. Null when
    // none does, or when a folder lies at or above a root.
    public string[]? FoldersAddedSince( string fingerprint )
    {
        foreach ( var ids in _folders.AddedRuleCandidates( ) )
        {
            if ( !string.Equals( HashConfiguration( _folders.FingerprintWithout( ids ) ), fingerprint, StringComparison.Ordinal ) )
            {
                continue;
            }

            var folders = ExcludedFolderRules.ChangedFolders( _folders.Without( ids ), _folders );
            var roots = ResolveRoots( );

            return folders.Any( folder => roots.Any( root => ContainsRoot( folder, root.Boundary ) ) ) ? null : [.. folders];
        }

        return null;
    }

    // The folders a rescan can reach: those inside a root.
    public string[] FoldersInsideRoots( IEnumerable<string> folders )
    {
        var roots = ResolveRoots( );

        return folders
            .Where( folder => roots.Any( root => root.Boundary.Contains( folder ) ) )
            .ToArray( );
    }

    // An input at or below a newly excluded folder governs nothing that stays
    // indexed, unless it is a rule file for a folder outside them.
    internal static bool IsRetiredBy( PolicyInputStamp input, string[] excluded ) =>
        IsInsideAny( input.Path, excluded ) && (input.Directory || input.Scopes.All( scope => IsInsideAny( scope, excluded ) ));

    private static bool IsInsideAny( string path, string[] folders ) =>
        folders.Any( folder => ExcludedFolderPaths.IsSameOrDescendant( folder, path ) );

    private static bool HasAncestorIn( string path, HashSet<string> scopes )
    {
        for ( var parent = Path.GetDirectoryName( path ); !string.IsNullOrEmpty( parent ); parent = Path.GetDirectoryName( parent ) )
        {
            if ( scopes.Contains( parent ) )
            {
                return true;
            }
        }

        return false;
    }

    // The same folders a live change to the input rescans.
    private static string?[]? InputScopes( PolicyInputChange change )
    {
        var input = change.Current;
        if ( input.Directory )
        {
            // A cache tag or a Python environment excludes the folder itself, so
            // its parent rescans; other markers govern only what lies below.
            return change.ChangedMarkers is { } names && !names.Any( ExcludesOwnFolder )
                ? [input.Path]
                : [Path.GetDirectoryName( input.Path )];
        }

        if ( input.Scopes.Length > 0 )
        {
            return input.Scopes;
        }

        // A cache tag registers no scope; its tagged folder's parent rescans.
        return ExcludesOwnFolder( Path.GetFileName( input.Path ) )
            ? [Path.GetDirectoryName( Path.GetDirectoryName( input.Path ) )]
            : null;
    }

    private static bool ExcludesOwnFolder( string name ) =>
        name is IndexingConstants.CacheDirectoryTag or IndexingConstants.PythonEnvironmentMarker;

    public string[] ExternalControlDirectories( )
    {
        return ExternalControlFiles( )
            .Select( static path => ExistingParent( path ) )
            .Where( static path => path is not null )
            .Cast<string>( )
            .Distinct( StringComparer.Ordinal )
            .ToArray( );
    }

    // Pruning and filtering walk every registered control file, tens of thousands
    // under a home-folder root, and every event batch asks. The result changes only
    // when a control file, a scope, or a root does, so it is reused until then.
    internal string[] ExternalControlFiles( )
    {
        var roots = GetCanonicalRoots( );

        lock ( _externalControlLock )
        {
            if ( _externalControlVersion == _inputs.ControlVersion && roots.SequenceEqual( _externalControlRoots, StringComparer.Ordinal ) )
            {
                return _externalControlFiles;
            }

            _inputs.PruneControlScopes( roots );

            // Read before the files: a registration after this read changes the
            // version again, so the next call computes the list again.
            var version = _inputs.ControlVersion;

            _externalControlFiles = _inputs
                .ControlFiles( )
                .Where( path => !roots.Any( root => IsWithin( path, root ) ) )
                .ToArray( );

            _externalControlVersion = version;
            _externalControlRoots = roots;

            return _externalControlFiles;
        }
    }

    private IEnumerable<string> AffectedScopes( string scope )
    {
        foreach ( (var boundary, _) in ResolveRoots( ) )
        {
            if ( ContainsRoot( scope, boundary ) )
            {
                yield return boundary.LexicalRoot;
            }
            else if ( boundary.Contains( scope ) )
            {
                yield return scope;
            }
        }
    }

    private static string? ExistingParent( string path )
    {
        var parent = Path.GetDirectoryName( path );
        while ( parent is not null && !Directory.Exists( parent ) )
        {
            parent = Path.GetDirectoryName( parent );
        }

        return parent;
    }

    internal static bool IsWithin( string path, string root ) => path == root ||
                                                                 path.StartsWith(
                                                                     Path.EndsInDirectorySeparator( root ) ? root : root + Path.DirectorySeparatorChar,
                                                                     StringComparison.Ordinal );

    private static bool IsUnrelatedControlFile( string path, string[] registered, string name )
    {
        return registered.Length == 0 && !IndexPolicyInputs.IsMarkerName( name ) && !path.EndsWith( RepositoryExcludeSuffix, StringComparison.Ordinal );
    }

    private static bool IsRepositoryRuleChange( string name, IndexRootOptions options )
    {
        return options.RespectGitIgnore && name is RepositoryFileNames.GitIgnoreFileName or IndexingConstants.GitDirectoryName;
    }

    private static bool IsGeneratedMarkerChange( string name, IndexRootOptions options )
    {
        return options.ExcludeGeneratedDirectories && IndexPolicyInputs.IsMarkerName( name );
    }

    private static bool IsRepositoryExcludeChange( string path, IndexRootOptions options )
    {
        return options.RespectGitIgnore && path.EndsWith( RepositoryExcludeSuffix, StringComparison.Ordinal );
    }

    private bool IsObservableScope( [NotNullWhen( true )] string? scope )
    {
        return scope is not null && ShouldObserve( scope );
    }

    private static bool ContainsRoot( string scope, CanonicalPathBoundary boundary )
    {
        return IsWithin( boundary.LexicalRoot, scope ) || IsWithin( boundary.CanonicalRoot, scope );
    }

    private string[] GetCanonicalRoots( )
    {
        return ResolveRoots( )
            .Select( static root => root.Boundary.CanonicalRoot )
            .ToArray( );
    }
}
