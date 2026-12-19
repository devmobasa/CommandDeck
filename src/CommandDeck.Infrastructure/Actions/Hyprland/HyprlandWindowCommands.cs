using System.Diagnostics.CodeAnalysis;

namespace CommandDeck;

// Window commands for the window that was focused when the launcher opened. The
// search row carries that window's literal address; each command first checks
// that the address is still a client, then dispatches only to that address, so
// it never acts on whatever happens to be focused at dispatch time. Every
// dispatch must be acknowledged with "ok"; a Lua warning stops the sequence.
internal sealed class HyprlandWindowCommands( ExternalProcessRunner run )
{
    private const int MaximumWorkspace = 10;

    public async ValueTask<ActionExecutionResult> ExecuteAsync( string operation, string selector, string? parameter, CancellationToken cancellationToken )
    {
        if ( !HyprlandWindowState.IsWindowSelector( selector ) )
        {
            return ActionExecutionResult.Failure( "The window command has no valid window address. Search again." );
        }

        var clients = await ReadAsync( "clients", cancellationToken )
            .ConfigureAwait( false );

        if ( clients is null )
        {
            return ActionExecutionResult.Failure( "Hyprland window inspection failed." );
        }

        var window = FindWindow( selector, clients );
        if ( window is null )
        {
            return ActionExecutionResult.Failure( "The window that was focused when the launcher opened has closed. Search again." );
        }

        var target = HyprlandDispatch.QuoteLuaString( selector );

        return operation switch
        {
            HyprlandActionOperations.ToggleFloating => await DispatchAsync( [Float( "toggle", target )], cancellationToken )
                .ConfigureAwait( false ),
            HyprlandActionOperations.TileWindow => await DispatchAsync( [Float( "disable", target )], cancellationToken )
                .ConfigureAwait( false ),
            HyprlandActionOperations.ToggleFullscreen => await DispatchAsync( [$"hl.dsp.window.fullscreen({{ mode = \"fullscreen\", window = {target} }})"],
                    cancellationToken )
                .ConfigureAwait( false ),
            HyprlandActionOperations.MoveWindowToWorkspace => await MoveToWorkspaceAsync( target, parameter, cancellationToken )
                .ConfigureAwait( false ),
            HyprlandActionOperations.MoveWindowToMonitor => await MoveToMonitorAsync( window, target, parameter, cancellationToken )
                .ConfigureAwait( false ),
            HyprlandActionOperations.PlaceWindow => await PlaceAsync( window, target, parameter, cancellationToken )
                .ConfigureAwait( false ),
            _ => throw new InvalidOperationException( $"Unsupported Hyprland operation '{operation}'." )
        };
    }

    // Hyprland tiles windows, so a placement floats the window first. Leaving
    // fullscreen comes before both, because Hyprland refuses to resize it.
    private async ValueTask<ActionExecutionResult> PlaceAsync( HyprlandWindow window, string target, string? placement, CancellationToken cancellationToken )
    {
        if ( IsInvalidPlacement( placement ) )
        {
            return ActionExecutionResult.Failure( "The window placement is invalid. Search again." );
        }

        var monitor = await FindMonitorAsync( window, cancellationToken )
            .ConfigureAwait( false );

        if ( monitor is null )
        {
            return ActionExecutionResult.Failure( "Hyprland did not report the window's monitor." );
        }

        var area = HyprlandWindowGeometry.WorkArea( monitor.Layout );
        var rect = HyprlandWindowGeometry.Place( placement, area, window.Width, window.Height );
        List<string> steps = [];

        if ( (window.Fullscreen & 2) != 0 )
        {
            steps.Add( $"hl.dsp.window.fullscreen({{ mode = \"fullscreen\", action = \"unset\", window = {target} }})" );
        }

        if ( (window.Fullscreen & 1) != 0 )
        {
            steps.Add( $"hl.dsp.window.fullscreen({{ mode = \"maximized\", action = \"unset\", window = {target} }})" );
        }

        if ( !window.Floating )
        {
            steps.Add( Float( "enable", target ) );
        }

        steps.Add( $"hl.dsp.window.resize({{ x = {HyprlandWindowState.Number( rect.Width )}, " +
                   $"y = {HyprlandWindowState.Number( rect.Height )}, window = {target} }})" );

        steps.Add( $"hl.dsp.window.move({{ x = {HyprlandWindowState.Number( rect.X )}, " +
                   $"y = {HyprlandWindowState.Number( rect.Y )}, window = {target} }})" );

        return await DispatchAsync( steps, cancellationToken )
            .ConfigureAwait( false );
    }

    // Monitors are ordered by ID, as Hyprland's own relative monitor selectors
    // are, and the target is named so the move does not depend on focus.
    private async ValueTask<ActionExecutionResult> MoveToMonitorAsync( HyprlandWindow window, string target, string? direction,
        CancellationToken cancellationToken )
    {
        if ( direction is not (HyprlandActionOperations.NextMonitor or HyprlandActionOperations.PreviousMonitor) )
        {
            return ActionExecutionResult.Failure( "The monitor direction is invalid. Search again." );
        }

        var monitors = await ReadEnabledMonitorsAsync( cancellationToken )
            .ConfigureAwait( false );

        var index = Array.FindIndex( monitors, monitor => monitor.Id == window.MonitorId );
        if ( CannotMoveToAnotherMonitor( monitors, index ) )
        {
            return ActionExecutionResult.Failure( "There is no other monitor to move the window to." );
        }

        var step = direction == HyprlandActionOperations.NextMonitor ? 1 : monitors.Length - 1;
        var name = HyprlandDispatch.QuoteLuaString( monitors[(index + step) % monitors.Length].Name );

        return await DispatchAsync( [$"hl.dsp.window.move({{ monitor = {name}, window = {target} }})"], cancellationToken )
            .ConfigureAwait( false );
    }

    private async ValueTask<ActionExecutionResult> MoveToWorkspaceAsync( string target, string? workspace, CancellationToken cancellationToken )
    {
        if ( CannotReadWorkspaceNumber( workspace, out var number ) )
        {
            return ActionExecutionResult.Failure( "The workspace is invalid. Search again." );
        }

        var name = HyprlandDispatch.QuoteLuaString( HyprlandWindowState.Number( number ) );

        return await DispatchAsync( [$"hl.dsp.window.move({{ workspace = {name}, window = {target} }})"], cancellationToken )
            .ConfigureAwait( false );
    }

    private async ValueTask<ActionExecutionResult> DispatchAsync( IReadOnlyList<string> steps, CancellationToken cancellationToken )
    {
        foreach ( var lua in steps )
        {
            var result = await run( ToolExecutables.Hyprctl, [HyprlandDispatch.Command, lua], HyprlandDispatch.Timeout, cancellationToken )
                .ConfigureAwait( false );

            if ( !HyprlandDispatch.WasAccepted( result ) )
            {
                return HyprlandDispatch.Failure( result );
            }
        }

        return ActionExecutionResult.Success( );
    }

    private async ValueTask<IReadOnlyList<HyprlandMonitor>> ReadMonitorsAsync( CancellationToken cancellationToken )
    {
        var json = await ReadAsync( "monitors", cancellationToken )
            .ConfigureAwait( false );

        return json is null ? [] : HyprlandWindowState.ParseMonitors( json );
    }

    private async ValueTask<string?> ReadAsync( string request, CancellationToken cancellationToken )
    {
        var result = await run( ToolExecutables.Hyprctl, ["-j", request], HyprlandDispatch.Timeout, cancellationToken )
            .ConfigureAwait( false );

        if ( result is { ExitCode: 0, TimedOut: false, AnyOutputLimitExceeded: false } )
        {
            return result.StandardOutput;
        }

        return null;
    }

    private static string Float( string action, string target ) =>
        $"hl.dsp.window.float({{ action = \"{action}\", window = {target} }})";

    private static bool IsInvalidPlacement( [NotNullWhen( false )] string? placement )
    {
        return placement is null || !HyprlandWindowGeometry.IsPlacement( placement );
    }

    private static bool CannotMoveToAnotherMonitor( HyprlandMonitor[] monitors, int index )
    {
        return index < 0 || monitors.Length < 2;
    }

    private static HyprlandWindow? FindWindow( string selector, string clients )
    {
        return HyprlandWindowState
            .ParseClients( clients )
            .FirstOrDefault( client => string.Equals( client.Selector, selector, StringComparison.Ordinal ) );
    }

    private async ValueTask<HyprlandMonitor?> FindMonitorAsync( HyprlandWindow window, CancellationToken cancellationToken )
    {
        return (await ReadMonitorsAsync( cancellationToken )
            .ConfigureAwait( false )).FirstOrDefault( value => value.Id == window.MonitorId );
    }

    private async ValueTask<HyprlandMonitor[]> ReadEnabledMonitorsAsync( CancellationToken cancellationToken )
    {
        return (await ReadMonitorsAsync( cancellationToken )
                .ConfigureAwait( false ))
            .Where( static monitor => !monitor.Disabled )
            .OrderBy( static monitor => monitor.Id )
            .ToArray( );
    }

    private static bool CannotReadWorkspaceNumber( string? workspace, out int number )
    {
        number = default;

        return !int.TryParse( workspace, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number ) ||
               number is < 1 or > MaximumWorkspace;
    }
}
