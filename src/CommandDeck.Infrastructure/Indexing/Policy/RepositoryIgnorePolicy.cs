using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

internal sealed class RepositoryIgnorePolicy( IndexPolicyInputs inputs )
{
    private const string RuleFileLimitReason = "rule-file-limit-exceeded";
    private const string CommonDirectoryFileName = "commondir";

    private const int MaximumPatterns = 16_384;
    private const int MaximumPatternCharacters = 1024;
    private readonly ConcurrentDictionary<string, CachedRules> _rules = new( StringComparer.Ordinal );
    public void Forget( string file ) => _rules.TryRemove( file, out _ );

    // root is the indexed root that holds path, when there is one: the folders
    // above it are not watched, so their missing ignore files stay registered.
    public IndexExclusion? Match( string path, bool directory, CanonicalPathBoundary? root = null )
    {
        var context = RepositoryContext.Outside;

        foreach ( var ancestor in Ancestors( path, directory ) )
        {
            var exclusion = EnterDirectory( context, ancestor, markers: null, out context, IsAboveRoot( ancestor, root ) );
            if ( exclusion is not null )
            {
                return exclusion;
            }
        }

        return directory ? null : MatchScopes( context.Scopes, path, directory: false );
    }

    // Applies the rules in force at the parent to a directory, then adds the
    // rules that directory contributes for its own descendants.
    // aboveRoot marks a folder above the indexed root, where no watch reports
    // an ignore file created later.
    public IndexExclusion? EnterDirectory( RepositoryContext parent, string directory, IReadOnlySet<string>? markers, out RepositoryContext context,
        bool aboveRoot = false )
    {
        context = parent;

        // A nested ignore file cannot resurrect an excluded parent. Check the
        // directory before reading its rules or crossing a nested repository.
        var exclusion = MatchScopes( parent.Scopes, directory, directory: true );
        if ( exclusion is not null )
        {
            return exclusion;
        }

        markers ??= inputs.Markers( directory );
        var repository = markers.Contains( IndexingConstants.GitDirectoryName );
        if ( IsOutsideRepository( parent, repository ) )
        {
            return null;
        }

        List<ScopedRules> scopes = repository ? [] : [.. parent.Scopes];

        if ( repository )
        {
            var excludes = RepositoryExcludes( directory );
            if ( excludes.Error is not null )
            {
                return excludes.Error;
            }

            if ( excludes.Path is not null )
            {
                scopes.Add( ReadRules( directory, excludes.Path ) );
            }
        }

        // Inside a root, only a directory that has an ignore file gets a rule
        // scope. Registering the missing ones made every folder of every repository
        // a control file, which filled the policy snapshot past its limit, so each
        // start rescanned every root. A file created later is still seen: the
        // directory's marker fingerprint records whether it has one, and a watcher
        // event for the name rescans the directory. Above the root nothing watches
        // the name, so the registered file is what gets its folder watched.
        if ( aboveRoot || markers.Contains( RepositoryFileNames.GitIgnoreFileName ) )
        {
            scopes.Add( ReadRules( directory, Path.Combine( directory, RepositoryFileNames.GitIgnoreFileName ) ) );
        }

        context = new RepositoryContext( [.. scopes], InRepository: true );

        return null;
    }

    public IndexExclusion? MatchFile( RepositoryContext parent, string path, CanonicalPathBoundary root )
    {
        IndexExclusion? match = null;

        foreach ( var scope in parent.Scopes )
        {
            var current = ReadRules( scope.Directory, scope.Source );
            if ( current.Fingerprint != scope.Fingerprint )
            {
                // A changed rule can exclude a directory that this traversal
                // already entered. Recheck ancestry until a fresh context is
                // built, rather than testing a directory-only rule as a file.
                return Match( path, directory: false, root );
            }

            if ( current.Error is not null )
            {
                return new IndexExclusion( IndexExclusionReasons.IgnoreRulesUnavailable, $"{current.Source}: {current.Error}" );
            }

            match = MatchScopePatterns( current, path, directory: false, match );
        }

        return match;
    }

    // A root reached through a symbolic link holds paths under both its
    // configured and its resolved path.
    internal static bool IsAboveRoot( string directory, CanonicalPathBoundary? root )
    {
        return root is null || !root.Contains( directory );
    }

    internal static string[] Ancestors( string path, bool includeLeaf )
    {
        List<string> ancestors = [];
        var current = includeLeaf ? path : Path.GetDirectoryName( path );
        while ( current is not null )
        {
            ancestors.Add( current );
            current = Path.GetDirectoryName( current );
        }

        ancestors.Reverse( );

        return ancestors.ToArray( );
    }

    private IndexExclusion? MatchScopes( ScopedRules[] scopes, string path, bool directory )
    {
        IndexExclusion? match = null;

        foreach ( var scope in scopes )
        {
            // Keep the ancestry, but refresh a rule file changed since that
            // directory was entered. Unchanged files use the metadata cache.
            var current = ReadRules( scope.Directory, scope.Source );
            if ( current.Error is not null )
            {
                return new IndexExclusion( IndexExclusionReasons.IgnoreRulesUnavailable, $"{current.Source}: {current.Error}" );
            }

            match = MatchScopePatterns( current, path, directory, match );
        }

        return match;
    }

    private static IndexExclusion? MatchScopePatterns( ScopedRules current, string path, bool directory, IndexExclusion? match )
    {
        if ( current.Patterns.Length == 0 )
        {
            return match;
        }

        var relative = Path.GetRelativePath( current.Directory, path );

        foreach ( var pattern in current.Patterns )
        {
            if ( pattern.Matches( relative, directory ) )
            {
                match = GetPatternExclusion( current, pattern );
            }
        }

        return match;
    }

    private ScopedRules ReadRules( string directory, string file )
    {
        inputs.RegisterControlFile( file, directory );
        var text = inputs.ReadText( file );
        if ( NeedsRuleRefresh( file, text, out var cached ) )
        {
            cached = ParseRules( text );
            _rules[file] = cached;
        }

        return new ScopedRules( directory, file, cached.Patterns, cached.Error, cached.Fingerprint );
    }

    private static CachedRules ParseRules( PolicyText text )
    {
        if ( text.Error is not null )
        {
            return new CachedRules( text.Fingerprint, [], text.Error );
        }

        List<GitIgnorePattern> rules = [];
        using StringReader reader = new( text.Text.TrimStart( '\uFEFF' ) );
        var line = 0;

        while ( reader.ReadLine( ) is { } value )
        {
            line++;

            if ( ExceedsRuleBudget( rules, value ) )
            {
                return new CachedRules( text.Fingerprint, [], RuleFileLimitReason );
            }

            var pattern = GitIgnorePattern.Parse( value, line );
            if ( pattern is not null )
            {
                rules.Add( pattern );
            }
        }

        return new CachedRules( text.Fingerprint, rules.ToArray( ), null );
    }

    private (string? Path, IndexExclusion? Error) RepositoryExcludes( string root )
    {
        var gitDirectory = Path.Combine( root, IndexingConstants.GitDirectoryName );
        if ( !Directory.Exists( gitDirectory ) )
        {
            inputs.RegisterControlFile( gitDirectory, root );
            var pointer = inputs.ReadText( gitDirectory );
            if ( pointer.Error is not null )
            {
                return (null, new IndexExclusion( IndexExclusionReasons.IgnoreRulesUnavailable, $"{gitDirectory}: {pointer.Error}" ));
            }

            if ( !pointer.Text.StartsWith( "gitdir: ", StringComparison.Ordinal ) )
            {
                return (null, null);
            }

            gitDirectory = ResolvePointer( root, pointer
                .Text[8..]
                .TrimEnd( '\r', '\n' ) );

            if ( gitDirectory is null )
            {
                return (null, null);
            }
        }

        inputs.RegisterControlFile( Path.Combine( gitDirectory, CommonDirectoryFileName ), root );
        var common = inputs.ReadText( Path.Combine( gitDirectory, CommonDirectoryFileName ) );
        if ( common.Error is not null )
        {
            return (null, new IndexExclusion( IndexExclusionReasons.IgnoreRulesUnavailable, $"{gitDirectory}/commondir: {common.Error}" ));
        }

        if ( common.Text.Length > 0 )
        {
            gitDirectory = ResolvePointer( gitDirectory, common.Text.TrimEnd( '\r', '\n' ) );
        }

        return (gitDirectory is null ? null : Path.Combine( gitDirectory, "info", "exclude" ), null);
    }

    private static string? ResolvePointer( string directory, string value )
    {
        try
        {
            return Path.GetFullPath( value, directory );
        }
        catch ( Exception exception ) when ( exception is ArgumentException or NotSupportedException )
        {
            return null;
        }
    }

    private sealed record CachedRules( string Fingerprint, GitIgnorePattern[] Patterns, string? Error );

    internal sealed record ScopedRules( string Directory, string Source, GitIgnorePattern[] Patterns, string? Error, string Fingerprint );

    private static bool IsOutsideRepository( RepositoryContext parent, bool repository )
    {
        return !repository && !parent.InRepository;
    }

    private static bool ExceedsRuleBudget( List<GitIgnorePattern> rules, string value )
    {
        return value.Length > MaximumPatternCharacters || rules.Count >= MaximumPatterns;
    }

    private bool NeedsRuleRefresh( string file, PolicyText text, [NotNullWhen( false )] out CachedRules? cached )
    {
        cached = default;

        return !_rules.TryGetValue( file, out cached ) || cached.Fingerprint != text.Fingerprint;
    }

    private static IndexExclusion? GetPatternExclusion( ScopedRules scope, GitIgnorePattern pattern )
    {
        if ( pattern.Negated )
        {
            return null;
        }

        return new IndexExclusion( IndexExclusionReasons.RepositoryIgnore, $"{scope.Source}:{pattern.Line}: {pattern.Text}" );
    }
}

// The ignore rules in force below one directory, outermost first.
internal sealed record RepositoryContext( RepositoryIgnorePolicy.ScopedRules[] Scopes, bool InRepository )
{
    public static RepositoryContext Outside { get; } = new( [], false );
}

internal sealed record IndexExclusion( string Reason, string? Rule );
