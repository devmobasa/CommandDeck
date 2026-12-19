using System.Globalization;

namespace CommandDeck;

/// <summary>
/// Leaves evidence of a failed Herdr command: one log line with the command,
/// how it ended, and the first line of its error output. The command is only
/// its first two words, so labels, paths, and JSON arguments stay out of the
/// log. Repeated failures log once a minute. A stopped server or closed
/// window logs once until a command succeeds.
/// </summary>
internal sealed class HerdrCommandLog( string source, Action<string>? log, TimeProvider time, Action<string>? notice )
{
    private const int SignalExitCodeBase = 128;
    private const int LoggedCommandWords = 2;
    private const int MaximumLoggedErrorCharacters = 240;
    private const int MaximumTrackedFailures = 32;

    private static readonly TimeSpan RepeatedFailureLogInterval = TimeSpan.FromMinutes( 1 );

    private readonly Dictionary<string, DateTimeOffset> _loggedFailures = new( StringComparer.Ordinal );
    private bool _unavailable;

    // error replaces standard error for a CLI that reports failures on stdout.
    public void Record( IReadOnlyList<string> arguments, ProcessResult result, string? error = null, string? unavailable = null )
    {
        error ??= result.StandardError;

        if ( result.TimedOut )
        {
            Log( arguments, "outcome=timeout", error );
        }
        else if ( result.AnyOutputLimitExceeded || result.MemoryLimitExceeded )
        {
            Log( arguments, "outcome=limit", error );
        }
        else if ( result.ExitCode == 0 || unavailable is not null )
        {
            RecordAvailability( unavailable );
        }
        else
        {
            Log( arguments, DescribeExit( result.ExitCode ), error );
        }
    }

    public void Log( IReadOnlyList<string> arguments, string outcome, string error )
    {
        if ( log is null )
        {
            return;
        }

        var line = ($"event={source}.command_failed command=\"{string.Join( ' ', arguments.Take( LoggedCommandWords ) )}" +
            $"\" {outcome} error=\"{FirstLine( error )}\"");
        if ( ShouldLog( line ) )
        {
            log( line );
        }
    }

    public void RecordSuccess( ) => RecordAvailability( null );

    private void RecordAvailability( string? reason )
    {
        // Workspace and tab listings can report the same stop concurrently.
        lock ( _loggedFailures )
        {
            var wasUnavailable = _unavailable;
            _unavailable = reason is not null;
            if ( wasUnavailable || !_unavailable )
            {
                return;
            }
        }

        notice?.Invoke( $"event={source}.unavailable reason={reason}" );
    }

    private bool ShouldLog( string line )
    {
        var now = time.GetUtcNow( );

        lock ( _loggedFailures )
        {
            if ( _loggedFailures.TryGetValue( line, out var logged ) && now - logged < RepeatedFailureLogInterval )
            {
                return false;
            }

            if ( _loggedFailures.Count >= MaximumTrackedFailures )
            {
                EvictTrackedFailures( now );
            }

            _loggedFailures[line] = now;

            return true;
        }
    }

    private void EvictTrackedFailures( DateTimeOffset now )
    {
        List<string>? expired = null;
        string? oldestKey = null;
        var oldestTime = DateTimeOffset.MaxValue;

        foreach ( var entry in _loggedFailures )
        {
            if ( now - entry.Value >= RepeatedFailureLogInterval )
            {
                (expired ??= []).Add( entry.Key );
            }
            else if ( entry.Value < oldestTime )
            {
                oldestTime = entry.Value;
                oldestKey = entry.Key;
            }
        }

        if ( expired is not null )
        {
            foreach ( var key in expired )
            {
                _loggedFailures.Remove( key );
            }
        }
        else if ( oldestKey is not null )
        {
            _loggedFailures.Remove( oldestKey );
        }
    }

    private static string DescribeExit( int exitCode )
    {
        if ( exitCode > SignalExitCodeBase )
        {
            return $"outcome=signal exit_code={exitCode} signal={SignalName( exitCode - SignalExitCodeBase )}";
        }

        return $"outcome=exit exit_code={exitCode}";
    }

    private static string SignalName( int signal ) => signal switch
    {
        4 => "SIGILL",
        6 => "SIGABRT",
        7 => "SIGBUS",
        9 => "SIGKILL",
        11 => "SIGSEGV",
        15 => "SIGTERM",
        _ => signal.ToString( CultureInfo.InvariantCulture )
    };

    private static string FirstLine( string error )
    {
        var line = error.Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).FirstOrDefault( ) ?? string.Empty;

        return new string( line.Where( static character => !char.IsControl( character ) && character != '"' ).Take( MaximumLoggedErrorCharacters ).ToArray( ) );
    }
}
