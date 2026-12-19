using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // One pass over the catalog probes each linked search row by rowid, and one
    // count reads the projection size. A catalog row whose link finds no search
    // row is missing; a search row that no catalog row links is an orphan. The
    // CROSS JOIN keeps catalog_items as the outer loop, because catalog_fts
    // cannot be probed by fts_rowid. When every catalog item maps one-to-one to
    // a search row with matching stable_id, primary-key uniqueness on
    // catalog_items guarantees zero duplicate stable_ids without sorting FTS.
    internal static SqliteCommand CreateProjectionConsistencyCommand( SqliteConnection connection )
    {
        var command = connection.CreateCommand( );

        command.CommandText = $"""
                               WITH
                                   items AS (SELECT COUNT(*) AS row_count FROM catalog_items),
                                   search AS (SELECT COUNT(*) AS row_count FROM catalog_fts),
                                   linked AS (
                                       SELECT COUNT(*) AS row_count,
                                              COUNT(DISTINCT i.fts_rowid) AS search_row_count,
                                              COALESCE(SUM(
                                                  i.stable_id IS NOT f.stable_id
                                                  OR i.kind IS NOT f.kind
                                                  OR i.source_id IS NOT f.source_id
                                                  OR f.title IS NOT ({SearchTitleSql})
                                                  OR f.subtitle IS NOT ({SearchSubtitleSql})
                                                  OR f.path IS NOT ({SearchPathSql})), 0)
                                                  AS mismatched_count
                                         FROM catalog_items i
                                        CROSS JOIN catalog_fts f
                                        WHERE f.rowid = i.fts_rowid)
                               SELECT items.row_count,
                                      search.row_count,
                                      items.row_count - linked.row_count,
                                      search.row_count - linked.search_row_count,
                                      linked.mismatched_count,
                                      0
                                 FROM items, search, linked;
                               """;

        return command;
    }

    // The check scans every catalog and search row, which can take seconds on a
    // home-sized catalog; shutdown interrupts it. Duplicate stable_ids are
    // counted only when the fast pass detects an anomaly.
    private static async ValueTask<ProjectionConsistency> ReadProjectionConsistencyAsync( SqliteConnection connection, CancellationToken cancellationToken )
    {
        using var interrupt = InterruptOnCancellation( connection, cancellationToken );

        try
        {
            ProjectionConsistency consistency;

            await using ( var command = CreateProjectionConsistencyCommand( connection ) )
            await using ( var reader = await command
                             .ExecuteReaderAsync( cancellationToken )
                             .ConfigureAwait( false ) )
            {
                await reader
                    .ReadAsync( cancellationToken )
                    .ConfigureAwait( false );

                consistency = ReadProjectionConsistency( reader );
            }

            if ( !consistency.IsConsistent )
            {
                var duplicates = await ReadDuplicateProjectionCountAsync( connection, cancellationToken )
                    .ConfigureAwait( false );

                consistency = consistency with { Duplicate = duplicates };
            }

            return consistency;
        }
        catch ( SqliteException exception ) when ( WasInterrupted( exception, cancellationToken ) )
        {
            throw new OperationCanceledException( "The catalog consistency check was cancelled.", exception, cancellationToken );
        }
    }

    private static async ValueTask<long> ReadDuplicateProjectionCountAsync( SqliteConnection connection, CancellationToken cancellationToken )
    {
        await using var command = connection.CreateCommand( );

        command.CommandText = """
                              SELECT COALESCE(SUM(row_count - 1), 0)
                                FROM (SELECT COUNT(*) AS row_count
                                        FROM catalog_fts
                                       GROUP BY stable_id);
                              """;

        return Convert.ToInt64( await command
            .ExecuteScalarAsync( cancellationToken )
            .ConfigureAwait( false ), System.Globalization.CultureInfo.InvariantCulture );
    }

    private static ProjectionConsistency ReadProjectionConsistency( SqliteDataReader reader )
    {
        return new ProjectionConsistency( CatalogItems: reader.GetInt64( 0 ), SearchRows: reader.GetInt64( 1 ), Missing: reader.GetInt64( 2 ),
            Orphan: reader.GetInt64( 3 ), Mismatched: reader.GetInt64( 4 ), Duplicate: reader.GetInt64( 5 ) );
    }

    private readonly record struct ProjectionConsistency( long CatalogItems, long SearchRows, long Missing, long Orphan, long Mismatched, long Duplicate )
    {
        public long AnomalyCount => Missing + Orphan + Mismatched + Duplicate;

        public bool IsConsistent => CatalogItems == SearchRows && AnomalyCount == 0;
    }
}
