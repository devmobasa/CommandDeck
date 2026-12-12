namespace CommandDeck;

public sealed partial class FileIndexSource
{
    private readonly HashSet<string> _incomplete = new( StringComparer.Ordinal );
    private readonly HashSet<string> _excludedDirectories = new( StringComparer.Ordinal );

    internal void BeginPathBatch( )
    {
        _incomplete.Clear( );
        _excludedDirectories.Clear( );
    }

    internal bool PreserveUninspected( string path )
    {
        if ( !_incomplete.Any( scope => IndexExclusionPolicy.IsWithin( path, scope ) ) &&
             !IndexPathProbe.Unavailable( path ) )
        {
            return false;
        }

        // An access failure must not undo an explicit privacy or policy revocation.
        var root = Exclusions.FindRoot( path );

        return root is not null && Exclusions.Match( root.Value.Boundary, root.Value.Options, path, path, directory: false ) is null;
    }

    internal void PruneInputs( IEnumerable<string> scopes, CancellationToken token )
    {
        Exclusions.PruneInputs( scopes.ToHashSet( StringComparer.Ordinal ), _excludedDirectories, token );
        _excludedDirectories.Clear( );
    }
}
