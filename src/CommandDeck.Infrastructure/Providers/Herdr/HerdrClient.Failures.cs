namespace CommandDeck;

public sealed partial class HerdrClient
{
    private const int SignalExitCodeBase = 128;
    private const string ServerNotRunning = "server_not_running";

    private static bool Crashed( ProcessResult result ) =>
        result is { TimedOut: false, ExitCode: > SignalExitCodeBase } && !HasExceededLimits( result );

    private static bool IsServerStopped( ProcessResult result ) =>
        result.ExitCode == 1 && ReadErrorCode( result.StandardError ) == ServerNotRunning;
}
