namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // Read the small publication summary once for all providers. A source
    // appears and disappears in the transaction changing its items.
    public async ValueTask<IReadOnlySet<string>> GetPopulatedSourcesAsync( IReadOnlyList<string> sourceIds, CancellationToken cancellationToken )
    {
        HashSet<string> populated = new( StringComparer.Ordinal );

        if ( sourceIds.Count == 0 )
        {
            return populated;
        }

        await InitializeAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var connection = await OpenAsync( cancellationToken )
            .ConfigureAwait( false );

        await using var command = connection.CreateCommand( );
        command.CommandText = "SELECT DISTINCT source_id FROM catalog_counts;";
        await using var reader = await command.ExecuteReaderAsync( cancellationToken ).ConfigureAwait( false );
        while ( await reader.ReadAsync( cancellationToken ).ConfigureAwait( false ) )
        {
            populated.Add( reader.GetString( 0 ) );
        }

        populated.IntersectWith( sourceIds );
        return populated;
    }
}
