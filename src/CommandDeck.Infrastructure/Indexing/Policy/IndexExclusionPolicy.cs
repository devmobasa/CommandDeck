using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CommandDeck;

internal sealed partial class IndexExclusionPolicy
{
    private readonly IndexingOptions _options;
    private readonly PathPolicy _privacy;
    private readonly IndexStoragePaths? _storage;
    private readonly IndexPolicyInputs _inputs = new( );
    private readonly GeneratedDirectoryPolicy _generated;
    private readonly RepositoryIgnorePolicy _repository;
    private readonly CanonicalPathBoundary?[]? _rootBoundaries;
    private readonly ExcludedFolderRules _folders;

    // A root's include and exclude globs, prepared once: every watcher event
    // matches them against each ancestor of its path. Root options are not
    // changed after construction; a changed count prepares the list again.
    private readonly ConditionalWeakTable<List<string>, string[]> _preparedGlobs = new( );

    // Indexing caches each root's boundary and revalidates it on every use;
    // on-demand previews resolve roots afresh.
    public IndexExclusionPolicy( IndexingOptions options, PrivacyOptions privacy, string? databasePath = null, bool cacheRootBoundaries = false,
        ExcludedFolderRules? folders = null )
    {
        _options = options;
        _privacy = new PathPolicy( privacy );
        _storage = databasePath is null ? null : new IndexStoragePaths( databasePath );
        _generated = new GeneratedDirectoryPolicy( _inputs );
        _repository = new RepositoryIgnorePolicy( _inputs );
        _rootBoundaries = cacheRootBoundaries ? new CanonicalPathBoundary?[options.Roots.Count] : null;
        _folders = folders ?? ExcludedFolderRules.Empty;

        _configurationPrefix = "index-exclusions-v2\n" +

                               // Scheduler and watcher tuning do not change which paths are allowed.
                               JsonSerializer.Serialize( new IndexingOptions { Roots = options.Roots }, CommandDeckJsonContext.Default.IndexingOptions ) +
                               "\n" +
                               JsonSerializer.Serialize( privacy, CommandDeckJsonContext.Default.PrivacyOptions ) +
                               "\n";

        ConfigurationFingerprint = HashConfiguration( _folders.Fingerprint );
    }

    // Roots and privacy rules; the excluded folders' fingerprint completes it.
    private readonly string _configurationPrefix;

    private string HashConfiguration( string foldersFingerprint ) =>
        Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( _configurationPrefix + foldersFingerprint ) ) );

    public string ConfigurationFingerprint { get; }

    public ExcludedFolderRules Folders => _folders;
    public long InputRevision => _inputs.Revision;
    public int InputCount => _inputs.ObservedCount;

    internal string[] ControlFiles( ) => _inputs.ControlFiles( );
    public PolicyInputStamp[] SnapshotInputs( out long revision ) => _inputs.Snapshot( out revision );

    public bool RestoreInputs( IReadOnlyList<PolicyInputStamp> inputs, Func<IReadOnlyList<PolicyInputChange>, bool> accept,
        out PolicyInputChange[] changed, CancellationToken cancellationToken = default ) =>
        _inputs.RestoreCurrent( inputs, accept, out changed, cancellationToken );

    public IndexExclusion? Match( CanonicalPathBoundary boundary, IndexRootOptions options, string requestedPath, string canonicalPath, bool directory )
    {
        var requested = MatchOnePath( boundary, options, requestedPath, directory );

        // Storage and privacy on the canonical form outrank an excluded folder
        // on the requested form, so a private target stays redacted.
        if ( IsFolderExclusionOfAlias( requested, requestedPath, canonicalPath ) )
        {
            return MatchStorageOrPrivacy( canonicalPath ) ?? requested;
        }

        return requested ?? MatchCanonicalPath( boundary, options, requestedPath, canonicalPath, directory );
    }

    private static bool IsFolderExclusionOfAlias( IndexExclusion? requested, string requestedPath, string canonicalPath )
    {
        return requested?.Reason == IndexExclusionReasons.ExcludedFolder && !string.Equals( requestedPath, canonicalPath, StringComparison.Ordinal );
    }

    private IndexExclusion? MatchStorageOrPrivacy( string path )
    {
        if ( _storage?.Contains( path ) == true )
        {
            return new IndexExclusion( IndexExclusionReasons.IndexStorage, null );
        }

        foreach ( var ancestor in RepositoryIgnorePolicy.Ancestors( path, includeLeaf: true ) )
        {
            if ( _privacy.TryGetDenial( ancestor, out var privacyRule ) )
            {
                return new IndexExclusion( IndexExclusionReasons.PrivacyRule, privacyRule );
            }
        }

        return null;
    }

    // A user exclusion around the indexed folder hides every path in it, also
    // when the path arrives in its resolved form through a linked root.
    private IndexExclusion? MatchExcludedFolder( CanonicalPathBoundary boundary, string path, bool directory )
    {
        var rule = _folders.MatchUser( boundary.LexicalRoot ) ?? _folders.MatchUser( boundary.CanonicalRoot )
            ?? _folders.Match( path, boundary.LexicalRoot, boundary.CanonicalRoot, directory );

        if ( rule is not null )
        {
            return new IndexExclusion( IndexExclusionReasons.ExcludedFolder, rule.LexicalPath );
        }

        var pattern = _folders.MatchPattern( path, boundary.LexicalRoot, boundary.CanonicalRoot, directory );

        return pattern is null ? null : new IndexExclusion( IndexExclusionReasons.ExcludedFolder, pattern );
    }

    public (CanonicalPathBoundary Boundary, IndexRootOptions Options)? FindRoot( string path )
    {
        var options = _options.Roots;
        List<(CanonicalPathBoundary Boundary, IndexRootOptions Options)> candidates = [];

        for ( var index = 0; index < options.Count; index++ )
        {
            var boundary = GetRootBoundary( index, options[index] );
            if ( ContainsRequestedPath( path, boundary ) )
            {
                candidates.Add( (boundary, options[index]) );
            }
        }

        if ( candidates.Count == 0 )
        {
            return null;
        }

        var maximum = candidates.Max( static candidate => candidate.Boundary.CanonicalRoot.Length );
        var mostSpecific = FindMostSpecificRoots( candidates, maximum );

        return mostSpecific.Length == 1 ? mostSpecific[0] : null;
    }

    // Every configured root that currently exists, in configuration order.
    public IReadOnlyList<(CanonicalPathBoundary Boundary, IndexRootOptions Options)> ResolveRoots( )
    {
        var options = _options.Roots;
        List<(CanonicalPathBoundary Boundary, IndexRootOptions Options)> roots = new( options.Count );

        for ( var index = 0; index < options.Count; index++ )
        {
            var boundary = GetRootBoundary( index, options[index] );
            if ( boundary is not null )
            {
                roots.Add( (boundary, options[index]) );
            }
        }

        return roots;
    }

    private CanonicalPathBoundary? GetRootBoundary( int index, IndexRootOptions options )
    {
        if ( _rootBoundaries is not null )
        {
            var cached = Volatile.Read( ref _rootBoundaries[index] );
            if ( IsCurrentBoundary( cached ) )
            {
                return cached;
            }
        }

        if ( !CanonicalPathBoundary.TryCreate( options.Path, out var boundary ) )
        {
            boundary = null;
        }

        if ( _rootBoundaries is not null )
        {
            Volatile.Write( ref _rootBoundaries[index], boundary );
        }

        return boundary;
    }

    private IndexExclusion? MatchOnePath( CanonicalPathBoundary boundary, IndexRootOptions options, string path, bool directory )
    {
        var denied = MatchStorageOrPrivacy( path ) ?? MatchExcludedFolder( boundary, path, directory ) ?? MatchInCacheDirectory( boundary, path, directory );
        if ( denied is not null )
        {
            return denied;
        }

        var relative = boundary.GetRelativePath( path );
        if ( IsHiddenPathExcluded( options, relative ) )
        {
            return new IndexExclusion( IndexExclusionReasons.Hidden, "includeHidden=false" );
        }

        if ( TryMatchRootPatterns( boundary, path, options.ExcludeGlobs, out var explicitRule ) )
        {
            return new IndexExclusion( IndexExclusionReasons.RootGlob, explicitRule );
        }

        if ( IsIncludedByRootPatterns( boundary, options, path, directory ) )
        {
            return null;
        }

        if ( options.ExcludeGeneratedDirectories )
        {
            var generated = MatchGeneratedDirectory( boundary, path, directory );
            if ( generated is not null )
            {
                return generated;
            }
        }

        return options.RespectGitIgnore ? _repository.Match( path, directory, boundary ) : null;
    }

    private IndexExclusion? MatchGeneratedDirectory( CanonicalPathBoundary boundary, string path, bool directory )
    {
        foreach ( var ancestor in RepositoryIgnorePolicy.Ancestors( path, directory ) )
        {
            // An explicitly configured root is not suppressed merely for being
            // named bin/target/node_modules. Defaults apply to its descendants.
            if ( IsOutsideAncestorTraversal( boundary, ancestor ) )
            {
                continue;
            }

            var rule = _generated.Match( ancestor );
            if ( rule is not null )
            {
                return new IndexExclusion( IndexExclusionReasons.GeneratedDirectory, rule );
            }
        }

        return null;
    }

    private bool TryMatchRootPatterns( CanonicalPathBoundary boundary, string path, List<string> patterns, out string matched )
    {
        // Most roots have no globs; every watcher event would walk its ancestors for nothing.
        if ( patterns.Count == 0 )
        {
            matched = string.Empty;

            return false;
        }

        var prepared = PreparedGlobs( patterns );

        for ( string? current = path; current is not null && boundary.Contains( current ); current = Path.GetDirectoryName( current ) )
        {
            if ( PathPolicy.TryMatchPrepared( current, patterns, prepared, out matched ) )
            {
                return true;
            }

            if ( PathPolicy.TryMatchPrepared( boundary.GetRelativePath( current ), patterns, prepared, out matched ) )
            {
                return true;
            }
        }

        matched = string.Empty;

        return false;
    }

    private string[] PreparedGlobs( List<string> patterns )
    {
        var prepared = _preparedGlobs.GetValue( patterns, static value => PathPolicy.PrepareGlobs( value ) );
        if ( prepared.Length == patterns.Count )
        {
            return prepared;
        }

        prepared = PathPolicy.PrepareGlobs( patterns );
        _preparedGlobs.AddOrUpdate( patterns, prepared );

        return prepared;
    }

    private static bool CouldIncludeDescendant( CanonicalPathBoundary boundary, string directory, List<string> patterns )
    {
        foreach ( var raw in patterns )
        {
            var pattern = raw.Replace( '\\', '/' );
            if ( pattern.StartsWith( '~' ) || pattern.StartsWith( '$' ) )
            {
                pattern = PathExpansion.Expand( pattern );
            }

            if ( !pattern.Contains( '/' ) )
            {
                return true;
            }

            var wildcard = pattern.IndexOfAny( ['*', '?'] );
            var prefix = wildcard < 0 ? pattern : pattern[..wildcard];
            var candidate = Path.IsPathRooted( pattern ) ? directory : boundary.GetRelativePath( directory );
            candidate = candidate == "." ? "" : candidate.TrimEnd( '/' ) + "/";

            if ( CouldMatchDescendant( wildcard, prefix, candidate ) )
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsRequestedPath( string path, [NotNullWhen( true )] CanonicalPathBoundary? boundary )
    {
        return boundary is not null && boundary.Contains( path );
    }

    private static bool IsCurrentBoundary( [NotNullWhen( true )] CanonicalPathBoundary? cached )
    {
        return cached is not null && cached.IsCurrent( );
    }

    private static bool IsHiddenPathExcluded( IndexRootOptions options, string relative )
    {
        return !options.IncludeHidden &&
               relative
                   .Split( Path.DirectorySeparatorChar )
                   .Any( static segment => segment.Length > 1 && segment[0] == '.' && segment != ".." );
    }

    private bool IsIncludedByRootPatterns( CanonicalPathBoundary boundary, IndexRootOptions options, string path, bool directory )
    {
        return TryMatchRootPatterns( boundary, path, options.IncludeGlobs, out _ ) ||
               directory && CouldIncludeDescendant( boundary, path, options.IncludeGlobs );
    }

    private static bool IsOutsideAncestorTraversal( CanonicalPathBoundary boundary, string ancestor )
    {
        return !boundary.Contains( ancestor ) || ancestor == boundary.LexicalRoot || ancestor == boundary.CanonicalRoot;
    }

    private static bool CouldMatchDescendant( int wildcard, string prefix, string candidate )
    {
        return prefix.StartsWith( candidate, StringComparison.Ordinal ) || wildcard >= 0 && candidate.StartsWith( prefix, StringComparison.Ordinal );
    }

    private static (CanonicalPathBoundary Boundary, IndexRootOptions Options)[] FindMostSpecificRoots(
        List<(CanonicalPathBoundary Boundary, IndexRootOptions Options)> candidates, int maximum )
    {
        return candidates
            .Where( candidate => candidate.Boundary.CanonicalRoot.Length == maximum )
            .ToArray( );
    }

    private IndexExclusion? MatchCanonicalPath( CanonicalPathBoundary boundary, IndexRootOptions options, string requestedPath, string canonicalPath,
        bool directory )
    {
        if ( string.Equals( requestedPath, canonicalPath, StringComparison.Ordinal ) )
        {
            return null;
        }

        return MatchOnePath( boundary, options, canonicalPath, directory );
    }
}
