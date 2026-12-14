using System.Text.Json;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task AuditIndexDaemonControlsAsync( )
    {
        var root = CreateCliSpecRoot( );
        try
        {
            var documents = Directory.CreateDirectory( Path.Combine( root, "documents" ) ).FullName;
            var note = Path.Combine( documents, "note.txt" );
            await File.WriteAllTextAsync( note, "beforepausemarker" );
            var config = Path.Combine( root, "config.json" );
            var options = CreateIncrementalIndexOptions( Path.Combine( root, "catalog.db" ), documents );
            await File.WriteAllTextAsync( config, JsonSerializer.Serialize( options, CommandDeckJsonContext.Default.CommandDeckOptions ) );
            var localConfig = Directory.CreateDirectory( Path.Combine( root, "local-config", "commanddeck" ) ).FullName;
            File.Copy( config, Path.Combine( localConfig, "commanddeck.jsonc" ) );
            var socketDirectory = Path.GetDirectoryName( SpecTemporaryFiles.SocketPath( root, "daemon.sock" ) )!;
            var localEnvironment = new Dictionary<string, string?>
            {
                ["XDG_CONFIG_HOME"] = Path.GetDirectoryName( localConfig ),
                ["XDG_RUNTIME_DIR"] = socketDirectory
            };
            var localPause = await RunCommandDeckWithEnvironmentAsync( localEnvironment, "index", "pause" );
            True( localPause.ExitCode == 0, localPause.StandardError );
            CheckControlOutput( localPause.StandardOutput, paused: true );
            var localResume = await RunCommandDeckWithEnvironmentAsync( localEnvironment, "index", "resume" );
            Equal( 0, localResume.ExitCode );
            CheckControlOutput( localResume.StandardOutput, paused: false );
            var local = await RunCommandDeckWithEnvironmentAsync( localEnvironment, "index", "status", "--json" );
            True( local.ExitCode == 0, local.StandardError );
            CheckStatusJson( local.StandardOutput, null );
            var missing = Path.Combine( socketDirectory, "missing.sock" );
            var unavailable = await RunCommandDeckProcessAsync( "index", "status", "--json", "--socket", missing );
            True( unavailable.ExitCode != 0 && !string.IsNullOrWhiteSpace( unavailable.StandardError ) );
            Equal( "", unavailable.StandardOutput );
            await using var runtime = await CommandDeckRuntime.CreateAsync( config, default );
            await runtime.Indexer.ReindexAsync( null, default );
            using CancellationTokenSource stop = new( TimeSpan.FromSeconds( 30 ) );
            var socket = Path.Combine( socketDirectory, "commanddeck.sock" );
            UnixProtocolServer server = new( runtime, socket );
            var serving = server.RunAsync( stop.Token );
            try
            {
                await using ( await ConnectWithRetryAsync( socket ) )
                {
                }

                var paused = await RunCommandDeckProcessAsync( "index", "pause", "--config", config, "--socket", socket );
                Equal( 0, paused.ExitCode );
                CheckControlOutput( paused.StandardOutput, paused: true );
                True( (await runtime.Indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).Paused );
                var daemonEnvironment = new Dictionary<string, string?> { ["XDG_RUNTIME_DIR"] = socketDirectory };
                var status = await RunCommandDeckWithEnvironmentAsync( daemonEnvironment, "index", "status" );
                Equal( 0, status.ExitCode );
                True( status.StandardOutput.Contains( "paused=True watched=True", StringComparison.Ordinal ) );
                True( !status.StandardOutput.Contains( "owned by another", StringComparison.Ordinal ) );
                True( status.StandardOutput.Contains( "items at last root scan=", StringComparison.Ordinal ) );
                True( status.StandardOutput.Contains( "activity received=", StringComparison.Ordinal ) );
                True( status.StandardOutput.Contains( "publication inserted=", StringComparison.Ordinal ) );
                var serverStatus = await runtime.GetRuntimeStatusAsync( default );
                var daemon = await RunCommandDeckWithEnvironmentAsync( daemonEnvironment, "index", "status", "--json" );
                True( daemon.ExitCode == 0, daemon.StandardError );
                CheckStatusJson( daemon.StandardOutput, serverStatus );
                var selected = await RunCommandDeckProcessAsync( "index", "status", "--json", "--config", config, "--socket", socket );
                True( selected.ExitCode == 0, selected.StandardError );
                CheckStatusJson( selected.StandardOutput, serverStatus );
                var configured = await RunCommandDeckWithEnvironmentAsync( daemonEnvironment, "index", "status", "--json", "--config", config );
                True( configured.ExitCode == 0, configured.StandardError );
                CheckStatusJson( configured.StandardOutput, null );
                await File.WriteAllTextAsync( note, "afterresumemarker" );
                await Task.Delay( 400 );
                Equal( 0, (await SearchAsync( runtime.Catalog, "afterresumemarker" )).Count );
                True( (await SearchAsync( runtime.Catalog, "beforepausemarker" )).Count > 0 );
                var resumed = await RunCommandDeckProcessAsync( "index", "resume", "--config", config, "--socket", socket );
                Equal( 0, resumed.ExitCode );
                CheckControlOutput( resumed.StandardOutput, paused: false );
                var timeout = TimeSpan.FromSeconds( 5 );
                True( await WaitForCatalogResultAsync( runtime.Catalog, "afterresumemarker", result => result.Title == "note.txt", timeout ) );
                True( !(await runtime.Indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).Paused );
            }
            finally
            {
                stop.Cancel( );
                await serving;
            }
        }
        finally
        {
            Directory.Delete( root, recursive: true );
        }

        static void CheckControlOutput( string output, bool paused )
        {
            var lines = output.Split( '\n', StringSplitOptions.RemoveEmptyEntries );
            Equal( 2, lines.Length );
            True( lines[0].Contains( $"  paused={paused} watched=", StringComparison.Ordinal ) );
            True( lines[0].Contains( " indexed=", StringComparison.Ordinal ) );
            True( lines[1].StartsWith( "maintenance enabled=", StringComparison.Ordinal ) );
        }

        static void CheckStatusJson( string output, RuntimeStatusSnapshot? server )
        {
            using var document = JsonDocument.Parse( output );
            var result = document.RootElement;
            Equal( server is null ? "local" : "daemon", result.GetProperty( "source" ).GetString( ) );
            var pid = result.GetProperty( "processId" );
            var startedAt = result.GetProperty( "startedAt" );
            var indexing = result.GetProperty( "indexing" );
            var activity = indexing.GetProperty( "activity" );
            var publication = indexing.GetProperty( "publication" );
            True( activity.GetProperty( "received" ).GetInt64( ) >= 0 );
            True( publication.GetProperty( "walPagesWritten" ).GetInt64( ) >= 0 );
            if ( server is null )
            {
                Equal( JsonValueKind.Null, pid.ValueKind );
                Equal( JsonValueKind.Null, startedAt.ValueKind );

                return;
            }

            Equal( Environment.ProcessId, pid.GetInt32( ) );
            Equal( server.StartedAt, startedAt.GetDateTimeOffset( ) );
            Equal( server.Indexing.Activity.PolicyInputs, activity.GetProperty( "policyInputs" ).GetInt32( ) );
            Equal( server.Indexing.Publication.Generations, publication.GetProperty( "generations" ).GetInt64( ) );
            True( indexing.GetProperty( "roots" )[0].GetProperty( "paused" ).GetBoolean( ) );
        }
    }
}
