using System.Globalization;

namespace CommandDeck;

// Process launches shared by the action handlers: a detached application under
// uwsm-app or systemd-run, a bounded run whose exit code is the result, and a
// command started in the user session.
internal static class ManagedLaunch
{
    private const int LaunchTimeoutSeconds = 15;

    public static async ValueTask<ActionExecutionResult> LaunchApplicationAsync( DesktopEntryCommand command, bool terminal,
        CancellationToken cancellationToken )
    {
        if ( ProcessRunner.ExistsOnPath( "uwsm-app" ) )
        {
            List<string> arguments = ["-t", "service", "-S", "both"];

            if ( terminal )
            {
                arguments.Add( "-T" );
            }

            arguments.Add( "--" );
            arguments.AddRange( LiteralWords( command ) );

            return await RunAndReportAsync( "uwsm-app", arguments, null, cancellationToken, TimeSpan.FromSeconds( LaunchTimeoutSeconds ) )
                .ConfigureAwait( false );
        }

        if ( !ProcessRunner.ExistsOnPath( SystemdCommandNames.Run ) )
        {
            return ActionExecutionResult.Failure( "Neither uwsm-app nor systemd-run is available for a detached application launch." );
        }

        List<string> fallbackArguments = ["--user", "--quiet", "--collect"];

        if ( terminal )
        {
            if ( !ProcessRunner.ExistsOnPath( ToolExecutables.TerminalLauncher ) )
            {
                return ActionExecutionResult.Failure( "This application needs a terminal, but xdg-terminal-exec is unavailable." );
            }

            fallbackArguments.Add( ToolExecutables.TerminalLauncher );
            fallbackArguments.Add( "--" );
        }

        fallbackArguments.AddRange( LiteralWords( command ) );

        return await RunAndReportAsync( SystemdCommandNames.Run, fallbackArguments, null, cancellationToken, TimeSpan.FromSeconds( LaunchTimeoutSeconds ) )
            .ConfigureAwait( false );
    }

    // Every route here starts a transient unit, whose service manager expands
    // $NAME and ${NAME} in the arguments; "$$" is its literal dollar sign.
    // It expands no % specifiers there, so % stays as it is. systemd-run
    // resolves the executable itself, so the executable stays as it is.
    private static IEnumerable<string> LiteralWords( DesktopEntryCommand command ) =>
        command
            .Arguments.Select( static word => word.Replace( "$", "$$", StringComparison.Ordinal ) )
            .Prepend( command.Executable );

    public static async ValueTask<ActionExecutionResult> RunAndReportAsync( string executable, IEnumerable<string> arguments, string? workingDirectory,
        CancellationToken cancellationToken, TimeSpan? timeout = null )
    {
        var result = await ProcessRunner
            .RunAsync( executable, arguments, null, workingDirectory, timeout ?? TimeSpan.FromMinutes( 2 ), cancellationToken )
            .ConfigureAwait( false );

        var exceeded = result.OutputLimitExceeded || result.StandardErrorLimitExceeded;
        if ( result is { ExitCode: 0, TimedOut: false } && !exceeded )
        {
            return ActionExecutionResult.Success( );
        }

        var message = GetLaunchFailureMessage( executable, result, exceeded );

        return ActionExecutionResult.Failure( message, FormatLaunchError( result ) );
    }

    // Starts a command outside the daemon's sandbox (a read-only root,
    // NoNewPrivileges, UMask=0077) and outside its cgroup, so a daemon restart
    // does not stop it: the user's service manager runs it as a transient
    // service, and its output goes to the user journal. It returns once the
    // command has started, as Omarchy's own menu does. Commands often open a
    // terminal or a window that stays open, through a whole install for one,
    // so a wait for the command would hold the launcher open over it and could
    // stop it at a time limit. --service-type=exec reports a command that
    // cannot start. ExitType=cgroup keeps the unit, and so what the command
    // started, alive until its last process ends: systemd makes the shell a
    // session leader, so Omarchy's "setsid uwsm-app" forks and the shell exits
    // at once, and the default would then stop the unit and kill the fork
    // before it opens anything.
    public static ValueTask<ActionExecutionResult> StartInSessionAsync( DesktopEntryCommand command, CancellationToken cancellationToken )
    {
        if ( !ProcessRunner.ExistsOnPath( SystemdCommandNames.Run ) )
        {
            return ValueTask.FromResult( ActionExecutionResult.Failure( "systemd-run is unavailable to run the command in the user session." ) );
        }

        string[] arguments = ["--user", "--quiet", "--collect", "--service-type=exec", "--property=ExitType=cgroup", "--", .. LiteralWords( command )];

        return RunAndReportAsync( SystemdCommandNames.Run, arguments, null, cancellationToken, TimeSpan.FromSeconds( LaunchTimeoutSeconds ) );
    }

    private static string GetLaunchFailureMessage( string executable, ProcessResult result, bool exceeded )
    {
        if ( exceeded )
        {
            return $"'{executable}' exceeded its output limit.";
        }

        if ( result.TimedOut )
        {
            return $"'{executable}' timed out.";
        }

        return $"'{executable}' exited with code {result.ExitCode.ToString( CultureInfo.InvariantCulture )}.";
    }

    private static string? FormatLaunchError( ProcessResult result )
    {
        if ( string.IsNullOrWhiteSpace( result.StandardError ) )
        {
            return null;
        }

        return $"```\n{result.StandardError.Trim( )}\n```";
    }
}
