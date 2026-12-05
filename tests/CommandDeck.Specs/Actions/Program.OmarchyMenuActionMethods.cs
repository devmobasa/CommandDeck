namespace CommandDeck.Specs;

public static partial class Program
{
    // A menu action needs the session's privileges, writable root, and umask,
    // and must outlive a daemon restart, so it never runs in the daemon:
    // systemd-run starts it in the user session and the action returns once it
    // has started, as from Omarchy's menu, so a terminal or window it opens
    // never holds the launcher. uwsm-app is never asked. The fake launchers
    // record their argv and never start the command.
    private static async Task OmarchyMenuActionsRunInTheUserSessionAsync( )
    {
        if ( !OperatingSystem.IsLinux( ) )
        {
            throw new SpecSkippedException( "This fixture requires Linux." );
        }

        var root = SpecTemporaryFiles.CreateDirectory( "commanddeck-omarchy-action-" ).FullName;
        var originalPath = Environment.GetEnvironmentVariable( "PATH" );

        try
        {
            var capture = Path.Combine( root, "calls" );
            var ran = Path.Combine( root, "ran" );
            var sessionRun = Path.Combine( root, "systemd-run" );
            await WriteExecutableAsync( Path.Combine( root, "uwsm-app" ), ArgvRecorder( capture ) );
            await WriteExecutableAsync( sessionRun, ArgvRecorder( capture ) );
            Environment.SetEnvironmentVariable( "PATH", root );

            var document = $$"""
                             {
                               "style": {"label":"Style"},
                               "style.pick": {"label":"Pick","action":"choice=$(synthetic-picker); [[ -n $choice ]] && synthetic-apply \"$choice\" %h; : > '{{ran}}'"}
                             }
                             """;

            var menu = OmarchyMenu.Parse( [new OmarchyMenuDocument( "menu.jsonc", document )] );
            SearchCoordinator coordinator = new( [new OmarchyMenuProvider( _ => ValueTask.FromResult( menu ) )], new SearchOptions( ) );

            var row = (await coordinator.SearchAsync( new SearchRequest { OmarchyMenuId = "style" }, default )).Single( );

            var run = row.Actions.Single( );
            True( run.CloseAfterAction, "the launcher closes once the command starts, whatever the ordinary action preference" );
            var outcome = await new LinuxActionExecutor( ).ExecuteAsync( row, run, string.Empty, default );
            True( outcome.Succeeded, "a started command is the action's success" );
            True( !File.Exists( ran ), "the daemon never runs the command itself" );

            // One literal argument; the service manager reads "$$" as "$" and
            // expands no % specifier. Nothing waits for the command or limits it.
            Equal(
                "systemd-run|--user|--quiet|--collect|--service-type=exec|--property=ExitType=cgroup|" +
                ($"--|/bin/sh|-lc|choice=$$(synthetic-picker); [[ -n $$choice ]] && " +
                    $"synthetic-apply \"$$choice\" %h; : > '{ran}'\n"),
                await File.ReadAllTextAsync( capture ) );

            // A command that cannot start is still reported.
            await WriteExecutableAsync( sessionRun, ArgvRecorder( capture ) + "\necho 'no such unit' >&2\nexit 3\n" );

            var failed = await new LinuxActionExecutor( ).ExecuteAsync( row, run, string.Empty, default );
            True( !failed.Succeeded );
            Equal( "'systemd-run' exited with code 3.", failed.Message );
            True( failed.DetailMarkdown!.Contains( "no such unit", StringComparison.Ordinal ) );
            File.Delete( sessionRun );
            var unavailable = await new LinuxActionExecutor( ).ExecuteAsync( row, run, string.Empty, default );
            True( !unavailable.Succeeded );
            Equal( "systemd-run is unavailable to run the command in the user session.", unavailable.Message );
            True( !File.Exists( ran ), "nothing falls back to running inside the daemon" );
        }
        finally
        {
            Environment.SetEnvironmentVariable( "PATH", originalPath );
            Directory.Delete( root, recursive: true );
        }
    }
}
