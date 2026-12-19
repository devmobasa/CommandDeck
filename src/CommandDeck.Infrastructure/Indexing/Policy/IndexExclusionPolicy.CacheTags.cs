namespace CommandDeck;

// Folders a tool tagged as a cache with CACHEDIR.TAG are skipped below an
// indexed folder, never the indexed folder itself. The tag is read through the
// policy inputs, so a tag that appears or goes away rescans its folder.
internal sealed partial class IndexExclusionPolicy
{
    // Traversal: a folder reached through folders already checked. Returns any
    // loaded directory markers so later policy checks do not enumerate them twice.
    private IndexExclusion? MatchCacheDirectory( string path, bool directory, out IReadOnlySet<string>? markers )
    {
        markers = null;
        if ( !directory || _folders.CacheDirectoryTagsId is null )
        {
            return null;
        }

        markers = _inputs.Markers( path );

        return IsTaggedCache( path, markers ) ? CacheDirectoryExclusion( ) : null;
    }

    // Any path inside a tagged folder that lies below the indexed folder.
    private IndexExclusion? MatchInCacheDirectory( CanonicalPathBoundary boundary, string path, bool directory )
    {
        if ( _folders.CacheDirectoryTagsId is null )
        {
            return null;
        }

        foreach ( var ancestor in RepositoryIgnorePolicy.Ancestors( path, directory ) )
        {
            if ( !IsOutsideAncestorTraversal( boundary, ancestor ) && IsTaggedCache( ancestor, _inputs.Markers( ancestor ) ) )
            {
                return CacheDirectoryExclusion( );
            }
        }

        return null;
    }

    private bool IsTaggedCache( string directory, IReadOnlySet<string> markers ) =>
        markers.Contains( IndexingConstants.CacheDirectoryTag )
        && _inputs
            .ReadText( Path.Join( directory, IndexingConstants.CacheDirectoryTag ) )
            .Text.StartsWith( IndexingConstants.CacheDirectoryTagSignature, StringComparison.Ordinal );

    private static IndexExclusion CacheDirectoryExclusion( ) =>
        new( IndexExclusionReasons.ExcludedFolder, IndexingConstants.CacheDirectoryTag );
}
