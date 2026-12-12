using System.Text.Json;

namespace CommandDeck;

// Schema 27 codes 0..7 represent exactly the five default provenance rows.
// Store any other field, reason, rule or field order as the original JSON.
// Keep decoding independent of future configuration defaults.
internal static class CatalogPolicyStorage
{
    private static readonly string[] Defaults = Enumerable.Range( 0, 8 ).Select( DefaultJson ).ToArray( );

    internal static string Encode( List<IndexFieldPolicy> policies )
    {
        var json = JsonSerializer.Serialize( policies, CommandDeckJsonContext.Default.ListIndexFieldPolicy );
        var code = Array.IndexOf( Defaults, json );

        return code < 0 ? json : Code( code );
    }

    internal static string Expand( string value ) =>
        value.Length == 1 && value[0] is >= '0' and <= '7' ? Defaults[value[0] - '0'] : value;

    internal static string MigrationExpression => "CASE index_policy_json " +
        string.Join( " ", Defaults.Select( ( json, index ) => $"WHEN '{json.Replace( "'", "''", StringComparison.Ordinal )}' THEN '{Code( index )}'" ) ) +
        " ELSE index_policy_json END";

    private static string Code( int code ) => code.ToString( System.Globalization.CultureInfo.InvariantCulture );

    private static string DefaultJson( int code )
    {
        IndexFieldPolicy Field( string name, int flag ) => new( ) { Field = name, Included = (code & flag) != 0, Reason = "root-default" };

        return JsonSerializer.Serialize( [
            Field( RankingFieldNames.Title, 1 ), Field( RankingFieldNames.Path, 2 ), Field( RankingFieldNames.Metadata, 2 ),
            Field( RankingFieldNames.Content, 4 ), Field( RankingFieldNames.Config, 4 )
        ], CommandDeckJsonContext.Default.ListIndexFieldPolicy );
    }
}
