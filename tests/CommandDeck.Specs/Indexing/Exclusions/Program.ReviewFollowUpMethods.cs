using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    // Republishing unchanged diagnostics is skipped, and only an identical list
    // counts as unchanged: a null rule and an empty one are different rows.
    private static async Task UnchangedExclusionDiagnosticsAreNotRewrittenAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        Directory.CreateDirectory( sandbox );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), sandbox );

        try
        {
            await using SqliteCatalog catalog = new( options.Storage );
            await catalog.ReplaceExclusionDiagnosticsAsync( [Diagnostic( rule: null )], CancellationToken.None );
            await catalog.ReplaceExclusionDiagnosticsAsync( [Diagnostic( rule: "" )], CancellationToken.None );
            Equal( "1:", await ReadDiagnosticRulesAsync( options.Storage.DatabasePath ) );

            await DeleteDiagnosticRowsAsync( options.Storage.DatabasePath );
            await catalog.ReplaceExclusionDiagnosticsAsync( [Diagnostic( rule: "" )], CancellationToken.None );
            Equal( "0:", await ReadDiagnosticRulesAsync( options.Storage.DatabasePath ) );

            await catalog.ReplaceExclusionDiagnosticsAsync( [Diagnostic( rule: null )], CancellationToken.None );
            Equal( "1:null", await ReadDiagnosticRulesAsync( options.Storage.DatabasePath ) );

            await catalog.PurgeProjectionAsync( CancellationToken.None );
            await catalog.ReplaceExclusionDiagnosticsAsync( [Diagnostic( rule: null )], CancellationToken.None );
            Equal( "1:null", await ReadDiagnosticRulesAsync( options.Storage.DatabasePath ) );
        }
        finally
        {
            SqliteConnection.ClearAllPools( );
            DeleteIncrementalSpecRoot( sandbox );
        }

        IndexExclusionDiagnostic Diagnostic( string? rule ) => new( )
        {
            Root = sandbox,
            RelativePath = "skipped",
            Reason = "hidden",
            Rule = rule
        };

        static async Task DeleteDiagnosticRowsAsync( string database )
        {
            await using SqliteConnection connection = new( $"Data Source={database}" );
            await connection.OpenAsync( );
            await using var delete = connection.CreateCommand( );
            delete.CommandText = "DELETE FROM index_exclusion_diagnostics;";
            await delete.ExecuteNonQueryAsync( );
        }

        // The row count and the rules, with a null rule written as "null".
        static async Task<string> ReadDiagnosticRulesAsync( string database )
        {
            await using SqliteConnection connection = new( $"Data Source={database}" );
            await connection.OpenAsync( );
            await using var read = connection.CreateCommand( );
            read.CommandText = "SELECT COUNT(*), COALESCE(group_concat(COALESCE(rule, 'null')), '') FROM index_exclusion_diagnostics;";
            await using var reader = await read.ExecuteReaderAsync( );
            await reader.ReadAsync( );

            return $"{reader.GetInt64( 0 )}:{reader.GetString( 1 )}";
        }
    }

    // A root reached through a symbolic link holds its folders under both paths;
    // neither registers the ignore files those folders do not have.
    private static async Task SymlinkedRootDoesNotRegisterMissingIgnoreFilesAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var target = Path.Combine( sandbox, "repository" );
        var link = Path.Combine( sandbox, "linked" );
        Directory.CreateDirectory( Path.Combine( target, "a", "b" ) );
        Directory.CreateSymbolicLink( link, target );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), link );

        try
        {
            Equal( 0, (await RunIgnoreGitAsync( target, ["init", "--quiet"], null )).ExitCode );
            await File.WriteAllTextAsync( Path.Combine( target, "a", "b", "file.txt" ), "linked" );

            IndexExclusionPolicy policy = new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
            True( policy.ShouldObserve( Path.Combine( link, "a", "b", "file.txt" ) ) );
            True( policy.ShouldObserve( Path.Combine( target, "a", "b", "file.txt" ) ) );

            var inside = policy
                .ControlFiles( )
                .Where( path => path.EndsWith( "/" + RepositoryFileNames.GitIgnoreFileName, StringComparison.Ordinal ) )
                .Where( path => path.StartsWith( link + "/", StringComparison.Ordinal ) || path.StartsWith( target + "/", StringComparison.Ordinal ) )
                .ToArray( );

            Equal( 0, inside.Length );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static void SqliteTemporaryFilesAreStorage( )
    {
        IndexStoragePaths storage = new( "/state/commanddeck/commanddeck.db" );

        True( storage.Contains( "/state/commanddeck/etilqs_3f9a1c" ) );
        True( storage.Contains( "/home/user/etilqs_x" ) );
        True( !storage.Contains( "/state/commanddeck/notes-etilqs_x" ) );
        True( !storage.Contains( "/state/commanddeck/etilqs" ) );
    }
}
