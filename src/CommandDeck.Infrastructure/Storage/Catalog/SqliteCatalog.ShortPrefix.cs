using Microsoft.Data.Sqlite;

namespace CommandDeck;

public sealed partial class SqliteCatalog
{
    // At this scale ranking a single broad token can exhaust the provider
    // budget even before the next keystroke. Keep field, negative, multi-term
    // and Unicode queries on the full unicode61 path.
    internal const int ShortPrefixCatalogSize = 50_000;
    private const int SmallSourceSize = 512;
    private const int MinimumPrefixCandidates = 64;

    private static bool IsShortPrefix( ParsedQuery query ) =>
        query.Expression.Clauses is [{ Field: null, Excluded: false, Text.Length: 1 or 2 }] &&
        query.Text.Length is 1 or 2 && query.Text.All( char.IsAsciiLetterOrDigit );

    private async ValueTask<List<SearchResult>?> ReadShortPrefixAsync( SqliteConnection connection, SqliteTransaction snapshot,
        ParsedQuery query, IReadOnlyList<string> sourceIds, int limit, CancellationToken cancellationToken )
    {
        var sources = await ReadSourceSizesAsync( connection, snapshot, cancellationToken ).ConfigureAwait( false );
        if ( sources.Values.Sum( ) < ShortPrefixCatalogSize )
        {
            return null;
        }

        var learn = _history.LearnFromUse && _rankingOptions.Adaptive.Enabled;
        var cutoff = learn ? AdaptiveCutoffUnixMilliseconds( ) : long.MaxValue;
        Dictionary<string, PrefixCandidate> matches = new( StringComparer.Ordinal );
        foreach ( var (source, size) in sources )
        {
            if ( sourceIds.Count != 0 && !sourceIds.Contains( source, StringComparer.Ordinal ) )
            {
                continue;
            }

            // Small sources (especially installed applications) can offer word
            // prefixes anywhere in a title without walking the file catalog.
            var small = size <= SmallSourceSize;
            await using var command = CreatePrefixCommand( connection, source, query.Text, small, limit );
            var last = await CollectAsync( command, small ).ConfigureAwait( false );
            if ( small )
            {
                continue;
            }

            // Seek past a page ending in a run of identical filenames.
            if ( last is not null )
            {
                await using var more = CreatePrefixCommand( connection, source, query.Text, false, limit, last );
                await CollectAsync( more, false ).ConfigureAwait( false );
            }

            await using var favorites = PersonalPrefixCommand( connection, source, query.Text, favorites: true );
            await CollectAsync( favorites, false ).ConfigureAwait( false );
            if ( learn )
            {
                await using var recent = PersonalPrefixCommand( connection, source, query.Text, favorites: false );
                recent.Parameters.AddWithValue( "$cutoff", cutoff );
                await CollectAsync( recent, false ).ConfigureAwait( false );
            }
        }

        var page = SelectPrefixPage( matches.Values, query.Text, limit );

        return (await ReadRankedItemsAsync( connection, snapshot, query, page, limit, cancellationToken ).ConfigureAwait( false )).Results;

        async ValueTask<string?> CollectAsync( SqliteCommand command, bool small )
        {
            command.Transaction = snapshot;
            await using var reader = await command.ExecuteReaderAsync( cancellationToken ).ConfigureAwait( false );
            string? last = null;
            var distinct = 0;
            var rows = 0;
            while ( await reader.ReadAsync( cancellationToken ).ConfigureAwait( false ) )
            {
                var title = reader.GetString( 1 );
                if ( small && !FuzzyMatcher.IsStrongPrefix( query.Text, title ) )
                {
                    continue;
                }

                rows++;
                if ( !string.Equals( last, title, StringComparison.OrdinalIgnoreCase ) )
                {
                    distinct++;
                }

                last = title;
                var id = reader.GetString( 0 );
                if ( matches.ContainsKey( id ) )
                {
                    continue;
                }

                var used = reader.GetInt64( 2 );
                var eligible = learn && used >= cutoff;
                var match = new RankedMatch( id, FuzzyMatcher.ScorePhrase( query.Text, title ), eligible ? used : 0,
                    eligible ? reader.GetInt64( 3 ) : 0, [MarkPrefix( query.Text, title ), string.Empty, string.Empty, string.Empty, string.Empty] );
                matches.Add( id, new PrefixCandidate( title, reader.GetBoolean( 4 ), match ) );
            }

            return rows >= Math.Max( MinimumPrefixCandidates, limit ) && distinct < limit ? last : null;
        }
    }

    private sealed record PrefixCandidate( string Title, bool Favorite, RankedMatch Match );

    private static List<RankedMatch> SelectPrefixPage( IEnumerable<PrefixCandidate> matches, string prefix, int limit )
    {
        var ranked = matches
            .OrderByDescending( item => string.Equals( item.Title, prefix, StringComparison.OrdinalIgnoreCase ) )
            .ThenByDescending( static item => item.Favorite )
            .ThenByDescending( static item => item.Match.UseCount > 0 )
            .ThenByDescending( static item => item.Match.LexicalScore )
            .ThenByDescending( static item => item.Match.LastUsedUnixMilliseconds )
            .ThenBy( static item => item.Match.StableId, StringComparer.Ordinal );

        HashSet<string> titles = new( StringComparer.OrdinalIgnoreCase );
        List<RankedMatch> first = [], duplicates = [];
        foreach ( var item in ranked )
        {
            if ( titles.Add( item.Title ) || item.Favorite || item.Match.UseCount > 0 )
            {
                first.Add( item.Match );
            }
            else
            {
                duplicates.Add( item.Match );
            }
        }

        return first.Concat( duplicates ).Take( limit ).ToList( );
    }

    private static SqliteCommand PersonalPrefixCommand( SqliteConnection connection, string source, string prefix, bool favorites )
    {
        // Drive the join from the smaller personalization tables. Apply
        // visibility and source restrictions before consuming any slots.
        var table = favorites ? "favorites" : "usage";
        var order = favorites ? "p.position" : "p.last_used_unix_ms DESC";
        var history = favorites ? string.Empty : "AND p.last_used_unix_ms >= $cutoff";
        var command = connection.CreateCommand( );
        command.CommandText = $"""
            SELECT {PrefixColumns}
            FROM {table} p CROSS JOIN catalog_items i ON i.stable_id = p.stable_id
            LEFT JOIN usage u ON u.stable_id = i.stable_id
            WHERE i.source_id = $source AND i.title_in_search = 1 AND i.title LIKE $prefix COLLATE NOCASE
              {history}
              {HomeSearchClause( "i" )}
            ORDER BY {order} LIMIT {MinimumPrefixCandidates};
            """;
        AddHomeSearchParameters( command );
        command.Parameters.AddWithValue( "$source", source );
        command.Parameters.AddWithValue( "$prefix", prefix + "%" );

        return command;
    }

    private const string PrefixColumns = """
        i.stable_id, i.title, COALESCE(u.last_used_unix_ms, 0), COALESCE(u.use_count, 0),
        EXISTS(SELECT 1 FROM favorites f WHERE f.stable_id = i.stable_id)
        """;

    private static async ValueTask<Dictionary<string, long>> ReadSourceSizesAsync( SqliteConnection connection, SqliteTransaction snapshot,
        CancellationToken cancellationToken )
    {
        await using var command = connection.CreateCommand( );
        command.Transaction = snapshot;
        command.CommandText = "SELECT source_id, SUM(item_count) FROM catalog_counts GROUP BY source_id;";
        Dictionary<string, long> sources = new( StringComparer.Ordinal );
        await using var reader = await command.ExecuteReaderAsync( cancellationToken ).ConfigureAwait( false );
        while ( await reader.ReadAsync( cancellationToken ).ConfigureAwait( false ) )
        {
            sources.Add( reader.GetString( 0 ), reader.GetInt64( 1 ) );
        }

        return sources;
    }

    internal static SqliteCommand CreatePrefixCommand( SqliteConnection connection, string source, string prefix, bool small, int limit,
        string? after = null )
    {
        var command = connection.CreateCommand( );
        var seek = after is null ? string.Empty : "AND i.title COLLATE NOCASE > $after";
        if ( after is not null )
        {
            command.Parameters.AddWithValue( "$after", after );
        }

        var range = small ? string.Empty : "AND i.title LIKE $prefix COLLATE NOCASE";
        command.CommandText = $"""
                               SELECT {PrefixColumns}
                               FROM catalog_items i INDEXED BY ix_catalog_items_source_title_nocase
                               LEFT JOIN usage u ON u.stable_id = i.stable_id
                               WHERE i.source_id = $source AND i.title_in_search = 1
                                 {range} {seek}
                                 {HomeSearchClause( "i" )}
                               ORDER BY i.title COLLATE NOCASE
                               LIMIT $limit;
                               """;
        AddHomeSearchParameters( command );
        command.Parameters.AddWithValue( "$source", source );
        if ( !small )
        {
            command.Parameters.AddWithValue( "$prefix", prefix + "%" );
        }

        command.Parameters.AddWithValue( "$limit", small ? SmallSourceSize : Math.Max( MinimumPrefixCandidates, limit ) );
        return command;
    }

    private static string MarkPrefix( string prefix, string title )
    {
        if ( title.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
        {
            return string.Concat( "\u0001", title.AsSpan( 0, prefix.Length ), "\u0002", title.AsSpan( prefix.Length ) );
        }

        var ranges = FuzzyMatcher.FindRanges( prefix, title );
        if ( ranges.Count == 0 )
        {
            return title;
        }

        var first = ranges[0];
        return title.Insert( first.Start + first.Length, "\u0002" ).Insert( first.Start, "\u0001" );
    }
}
