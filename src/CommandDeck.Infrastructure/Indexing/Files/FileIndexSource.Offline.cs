using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

public sealed partial class FileIndexSource
{
    // Yields the file entries a scoped scan of one root's directory visits,
    // pruning directories exactly as that scan does, without reading content.
    internal IEnumerable<string> EnumerateDirectoryFiles( string path, CancellationToken cancellationToken )
    {
        string requestedPath;

        try
        {
            requestedPath = Path.GetFullPath( path );
            ClearScopeDiagnostics( requestedPath );
        }
        catch ( Exception exception ) when ( exception is ArgumentException or NotSupportedException )
        {
            yield break;
        }

        var owningRoot = Exclusions.FindRoot( requestedPath );
        if ( owningRoot is null )
        {
            yield break;
        }

        if ( !TryResolveAuthorizedDirectory( owningRoot.Value, requestedPath, out var fullPath ) )
        {
            yield break;
        }

        try
        {
            if ( IsDisallowedDirectoryLink( owningRoot.Value, fullPath ) )
            {
                yield break;
            }
        }
        catch ( Exception exception ) when ( exception is UnauthorizedAccessException or IOException )
        {
            yield break;
        }

        var rootDirectory = Exclusions.EnterDirectory( owningRoot.Value.Boundary, owningRoot.Value.Options, fullPath, out _ );
        if ( rootDirectory is null )
        {
            yield break;
        }

        Stack<AuthorizedDirectory> directories = new( );
        HashSet<string> visitedDirectories = new( StringComparer.Ordinal );
        directories.Push( rootDirectory );

        while ( directories.Count > 0 )
        {
            cancellationToken.ThrowIfCancellationRequested( );
            var directory = directories.Pop( );
            if ( !visitedDirectories.Add( directory.Path ) )
            {
                continue;
            }

            IEnumerable<string> entries;

            try
            {
                entries = Directory.EnumerateFileSystemEntries( directory.Path );
            }
            catch ( Exception exception ) when ( exception is UnauthorizedAccessException or IOException )
            {
                continue;
            }

            foreach ( var entry in entries )
            {
                cancellationToken.ThrowIfCancellationRequested( );
                FileAttributes attributes;

                try
                {
                    attributes = File.GetAttributes( entry );
                }
                catch ( Exception exception ) when ( exception is UnauthorizedAccessException or IOException )
                {
                    continue;
                }

                var isLink = (attributes & FileAttributes.ReparsePoint) != 0;

                if ( (attributes & FileAttributes.Directory) != 0 )
                {
                    var entryRoot = Exclusions.FindRoot( entry );
                    if ( IsOutsideOwningRoot( owningRoot.Value, entryRoot ) )
                    {
                        continue;
                    }

                    var childDirectory = AuthorizeOfflineChildDirectory( owningRoot.Value, directory, entry, isLink );
                    if ( childDirectory is not null )
                    {
                        directories.Push( childDirectory );
                    }

                    continue;
                }

                if ( IsOfflineFileExcluded( owningRoot.Value, directory, entry, isLink ) )
                {
                    continue;
                }

                yield return entry;
            }
        }
    }

    private AuthorizedDirectory? AuthorizeOfflineChildDirectory( (CanonicalPathBoundary Boundary, IndexRootOptions Options) owningRoot,
        AuthorizedDirectory parent, string entry, bool isLink )
    {
        if ( isLink )
        {
            if ( !TryAuthorizeOfflineDirectory( owningRoot, entry, out var canonicalDirectory, out var reason, out var rule ) )
            {
                RecordDiagnostic( owningRoot.Boundary, entry, reason, rule );

                return null;
            }

            return Exclusions.EnterDirectory( owningRoot.Boundary, owningRoot.Options, canonicalDirectory, out _ );
        }

        var exclusion = Exclusions.MatchChild( parent, entry, directory: true, out var child );
        if ( exclusion is not null || child is null )
        {
            RecordDiagnostic( owningRoot.Boundary, entry, exclusion?.Reason ?? IndexExclusionReasons.PathBoundary, exclusion?.Rule );

            return null;
        }

        return child;
    }

    private bool IsOfflineFileExcluded( (CanonicalPathBoundary Boundary, IndexRootOptions Options) owningRoot, AuthorizedDirectory parent, string entry,
        bool isLink )
    {
        if ( isLink )
        {
            return !owningRoot.Options.FollowSymbolicLinks;
        }

        var exclusion = Exclusions.MatchChild( parent, entry, directory: false, out _ );
        if ( exclusion is not null )
        {
            RecordDiagnostic( owningRoot.Boundary, entry, exclusion.Reason, exclusion.Rule );

            return true;
        }

        return false;
    }

    private static bool ContainsHiddenSegment( string relativePath ) =>
        relativePath
            .Split( [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries )
            .Any( static segment => segment is not ("." or "..") && segment.StartsWith( '.', StringComparison.Ordinal ) );

    private static bool IsDisallowedDirectoryLink( (CanonicalPathBoundary Boundary, IndexRootOptions Options) owningRoot, string fullPath )
    {
        return (File.GetAttributes( fullPath ) & FileAttributes.ReparsePoint) != 0 && !owningRoot.Options.FollowSymbolicLinks;
    }

    private static bool IsOutsideOwningRoot( (CanonicalPathBoundary Boundary, IndexRootOptions Options) owningRoot,
        (CanonicalPathBoundary Boundary, IndexRootOptions Options)? entryRoot )
    {
        return entryRoot is null || entryRoot.Value.Boundary.CanonicalRoot != owningRoot.Boundary.CanonicalRoot;
    }

    private bool TryAuthorizeOfflineDirectory( (CanonicalPathBoundary Boundary, IndexRootOptions Options) owningRoot, string entry,
        [NotNullWhen( true )] out string? canonicalDirectory, out string reason, out string? rule )
    {
        canonicalDirectory = default;
        reason = string.Empty;
        rule = default;

        return TryAuthorizeEntry( owningRoot.Boundary, owningRoot.Options, entry, out canonicalDirectory, out reason, out rule ) &&
               (owningRoot.Options.IncludeHidden || !ContainsHiddenSegment( owningRoot.Boundary.GetRelativePath( entry ) ));
    }

    private bool TryResolveAuthorizedDirectory( (CanonicalPathBoundary Boundary, IndexRootOptions Options) root, string requestedPath, out string fullPath )
    {
        return root.Boundary.TryResolve( requestedPath, root.Options.FollowSymbolicLinks, out fullPath ) &&
               Directory.Exists( fullPath ) &&
               TryAuthorizePath( root.Boundary, root.Options, requestedPath, fullPath );
    }
}
