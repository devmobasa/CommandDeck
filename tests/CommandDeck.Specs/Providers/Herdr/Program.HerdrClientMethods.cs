namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task HerdrClientRunsNothingWithoutExecutableAsync( )
    {
        HerdrFake fake = new( );
        HerdrClient client = new( fake.Runner, available: static ( ) => false );

        Equal( HerdrAvailability.NotInstalled, (await client.GetStatusAsync( CancellationToken.None )).Availability );

        True( (await client.ListAsync( CancellationToken.None )) is null );
        True( !(await client.FocusAsync( "tab", "w1:t1", CancellationToken.None )).Succeeded );
        Equal( 0, fake.Calls.Count );
    }

    private static async Task HerdrClientReadsStatusAsync( )
    {
        HerdrFake fake = new( );
        HerdrClient client = new( fake.Runner, available: static ( ) => true );
        var status = await client.GetStatusAsync( CancellationToken.None );
        Equal( HerdrAvailability.Available, status.Availability );
        Equal( "0.9.0", status.Version );
        Equal( 22L, status.Protocol );
        Equal( "/tmp/herdr.sock", status.SocketPath );
        Equal( 1, fake.Calls.Count );
        Equal( "herdr", fake.Calls[0].File );
        Equal( "--session default status server --json", string.Join( ' ', fake.Calls[0].Args ) );
        Equal( HerdrClient.StatusTimeout, fake.Calls[0].Timeout );
        Equal( HerdrClient.StatusStandardOutputBytes, fake.Calls[0].Limits.MaximumStandardOutputBytes );
        Equal( HerdrClient.StatusStandardErrorBytes, fake.Calls[0].Limits.MaximumStandardErrorBytes );
    }

    private static async Task HerdrClientAdmitsOnlyCompatibleServersAsync( )
    {
        // Stopped servers still exit 0; availability is read from JSON.
        Equal( HerdrAvailability.Stopped, (await StatusForAsync( HerdrStatusStoppedJson )).Availability );

        // endpoint_compatible cannot override the CLI admission field.
        var incompatible = await StatusForAsync( """{"running":true,"version":"0.10.0","protocol":23,"compatible":false,"endpoint_compatible":true}""" );

        Equal( HerdrAvailability.Incompatible, incompatible.Availability );
        True( incompatible.Detail.Contains( "0.10.0", StringComparison.Ordinal ) );

        // A future version is admitted by Herdr's own compatibility result.
        var future = await StatusForAsync(
            """{"running":true,"version":"1.4.0","protocol":40,"compatible":true,"endpoint_compatible":false,"future_field":{"x":1}}""" );

        Equal( HerdrAvailability.Available, future.Availability );
        Equal( 40L, future.Protocol );
        Equal( HerdrAvailability.Failed, (await StatusForAsync( """{"version":"0.9.0"}""" )).Availability );
        Equal( HerdrAvailability.Failed, (await StatusForAsync( "not json" )).Availability );
        Equal( HerdrAvailability.Failed, (await StatusForAsync( "[]" )).Availability );
    }

    private static async Task HerdrClientAsksAgainAfterAStatusCrashAsync( )
    {
        var attempts = 0;
        HerdrFake flaky = new( ) { Respond = _ => ++attempts == 1 ? HerdrResult( "", 139, "boom\nmore detail" ) : HerdrResult( HerdrStatusRunningJson ) };
        List<string> lines = [];
        HerdrClient recovered = new( flaky.Runner, static ( ) => true, log: lines.Add );

        Equal( HerdrAvailability.Available, (await recovered.GetStatusAsync( CancellationToken.None )).Availability );
        Equal( 2, flaky.Calls.Count );
        Equal( "event=herdr.command_failed command=\"status server\" outcome=signal exit_code=139 signal=SIGSEGV error=\"boom\"", lines.Single( ) );

        // A second crash is reported, without a third attempt.
        HerdrFake crashing = new( ) { Respond = _ => HerdrResult( "", 139, "boom" ) };
        var failed = await new HerdrClient( crashing.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None );

        Equal( HerdrAvailability.Failed, failed.Availability );
        True( failed.Detail.Contains( "139", StringComparison.Ordinal ) );
        Equal( 2, crashing.Calls.Count );

        // Only a crash earns a second look: an ordinary error or a timeout does not.
        HerdrFake exit = new( ) { Respond = _ => HerdrResult( "", 1, "usage" ) };
        await new HerdrClient( exit.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None );
        Equal( 1, exit.Calls.Count );

        HerdrFake timeout = new( ) { Respond = _ => new ProcessResult { ExitCode = 137, StandardOutput = "", StandardError = "", TimedOut = true } };
        await new HerdrClient( timeout.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None );
        Equal( 1, timeout.Calls.Count );
    }

    private static async Task HerdrClientLogsFailuresWithoutArgumentsOrFloodingAsync( )
    {
        KeybindingClock clock = new( );
        List<string> lines = [];
        var error = "not running";
        var throwing = false;
        HerdrFake fake = new( )
        {
            Respond = _ =>
            {
                if ( throwing )
                {
                    throw new IOException( "spawn failed" );
                }

                return HerdrResult( "", 1, error );
            }
        };
        HerdrClient client = new( fake.Runner, static ( ) => true, log: lines.Add, time: clock );

        await client.RenameTabAsync( "w1:t1", "private name", CancellationToken.None );
        Equal( "event=herdr.command_failed command=\"tab rename\" outcome=exit exit_code=1 error=\"not running\"", lines.Single( ) );

        // Plain text without the structured error code still warns once a minute.
        await client.RenameTabAsync( "w1:t1", "private name", CancellationToken.None );
        Equal( 1, lines.Count );
        clock.Now += TimeSpan.FromSeconds( 61 );
        await client.RenameTabAsync( "w1:t1", "private name", CancellationToken.None );
        Equal( 2, lines.Count );

        error = "a different\u0007 \"failure\"";
        await client.RenameTabAsync( "w1:t1", "private name", CancellationToken.None );
        True( lines[^1].EndsWith( "error=\"a different failure\"", StringComparison.Ordinal ) );

        throwing = true;
        await client.GetStatusAsync( CancellationToken.None );
        Equal( "event=herdr.command_failed command=\"status server\" outcome=start_failed error=\"spawn failed\"", lines[^1] );

        // Success stays quiet, and a client without a log still works.
        var logged = lines.Count;
        throwing = false;
        error = "";
        await new HerdrClient( new HerdrFake( ).Runner, static ( ) => true, log: lines.Add ).GetStatusAsync( CancellationToken.None );
        Equal( logged, lines.Count );
        await new HerdrClient( fake.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None );
    }

    private const string HerdrStoppedError = """{"id":"cli:workspace:list","error":{"code":"server_not_running","message":"x"}}""";

    private static async Task HerdrClientReportsEachStopOnceAsync( )
    {
        KeybindingClock clock = new( );
        List<string> warnings = [];
        List<string> notices = [];
        var stopped = HerdrResult( "", 1, HerdrStoppedError );
        var result = stopped;
        HerdrFake fake = new( ) { Respond = _ => result };
        HerdrClient client = new( fake.Runner, static ( ) => true, log: warnings.Add, time: clock, notice: notices.Add );

        await client.ListAsync( default );
        clock.Now += TimeSpan.FromMinutes( 2 );
        await client.ListAsync( default );
        Equal( 4, fake.Calls.Count );
        Equal( 0, warnings.Count );
        Equal( "event=herdr.unavailable reason=server_not_running", notices.Single( ) );

        result = HerdrResult( HerdrStatusStoppedJson );
        Equal( HerdrAvailability.Stopped, (await client.GetStatusAsync( default )).Availability );
        result = stopped;
        await client.ListAsync( default );
        Equal( 1, notices.Count );

        result = HerdrResult( HerdrStatusRunningJson );
        await client.GetStatusAsync( default );
        Equal( 1, notices.Count );

        result = stopped;
        await client.ListAsync( default );
        Equal( 0, warnings.Count );
        Equal( 2, notices.Count );
        Equal( notices[0], notices[1] );
    }

    private static async Task HerdrClientWarnsOnOtherFailuresAsync( )
    {
        List<string> warnings = [];
        List<string> notices = [];
        ProcessResult[] failures =
        [
            HerdrResult( "", 2, HerdrStoppedError ),
            HerdrResult( "", 1, """{"error":{"code":"protocol_mismatch"}}""" ),
            new( ) { ExitCode = 1, StandardOutput = "", StandardError = HerdrStoppedError, TimedOut = true },
            new( ) { ExitCode = 1, StandardOutput = "", StandardError = HerdrStoppedError, OutputLimitExceeded = true }
        ];

        foreach ( var failure in failures )
        {
            HerdrFake fake = new( ) { Respond = _ => failure };
            HerdrClient client = new( fake.Runner, static ( ) => true, log: warnings.Add, notice: notices.Add );
            await client.GetStatusAsync( default );
        }

        Equal( 0, notices.Count );
        Equal( failures.Length, warnings.Count );
        True( warnings[2].Contains( "outcome=timeout", StringComparison.Ordinal ) );
        True( warnings[3].Contains( "outcome=limit", StringComparison.Ordinal ) );
    }

    private static async Task HerdrClientReportsTypedFailuresAsync( )
    {
        HerdrFake exit = new( ) { Respond = _ => HerdrResult( "", exitCode: 1, error: "usage" ) };

        Equal( HerdrAvailability.Failed, (await new HerdrClient( exit.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None )).Availability );

        HerdrFake timeout = new( )
        {
            Respond = _ => new ProcessResult
            {
                ExitCode = -1,
                StandardOutput = "",
                StandardError = "",
                TimedOut = true
            }
        };

        Equal( HerdrAvailability.Failed, (await new HerdrClient( timeout.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None )).Availability );

        True( (await new HerdrClient( timeout.Runner, static ( ) => true ).ListAsync( CancellationToken.None )) is null );

        HerdrFake oversized = new( )
        {
            Respond = _ => new ProcessResult
            {
                ExitCode = -1,
                StandardOutput = "",
                StandardError = "",
                OutputLimitExceeded = true
            }
        };

        Equal( HerdrAvailability.Failed,
            (await new HerdrClient( oversized.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None )).Availability );

        HerdrFake memory = new( )
        {
            Respond = _ => new ProcessResult
            {
                ExitCode = -1,
                StandardOutput = "",
                StandardError = "",
                MemoryLimitExceeded = true
            }
        };

        True( (await new HerdrClient( memory.Runner, static ( ) => true ).ListAsync( CancellationToken.None )) is null );

        HerdrFake throwing = new( )
        {
            Respond = _ =>
            {
                throw new IOException( "spawn failed" );
            }
        };

        Equal( HerdrAvailability.Failed, (await new HerdrClient( throwing.Runner, static ( ) => true ).GetStatusAsync( CancellationToken.None )).Availability );

        True( (await new HerdrClient( throwing.Runner, static ( ) => true ).ListAsync( CancellationToken.None )) is null );

        // Wrong envelope type on one half discards the whole generation.
        HerdrFake wrongType = new( ) { Respond = args => MismatchedListResponse( args ) };

        True( (await new HerdrClient( wrongType.Runner, static ( ) => true ).ListAsync( CancellationToken.None )) is null );

        using CancellationTokenSource cancelled = new( );
        cancelled.Cancel( );

        HerdrFake honoring = new( )
        {
            Respond = _ =>
            {
                throw new OperationCanceledException( cancelled.Token );
            }
        };

        await ThrowsAsync<OperationCanceledException>( async ( ) => await new HerdrClient( honoring.Runner, static ( ) => true ).ListAsync( cancelled.Token ) );

        static ProcessResult MismatchedListResponse( IReadOnlyList<string> args )
        {
            if ( args[2] == "tab" )
            {
                return HerdrResult( """{"id":"cli:tab:list","result":{"type":"workspace_list","tabs":[]}}""" );
            }

            return HerdrResult( HerdrWorkspaceListJson );
        }
    }

    private static async Task HerdrClientListsWithBoundsAsync( )
    {
        HerdrFake fake = new( );
        Dictionary<string, string?> parent = CreateParent( );

        HerdrClient client = new( fake.Runner, static ( ) => true, name => parent.GetValueOrDefault( name ) );

        var inventory = await client.ListAsync( CancellationToken.None );
        True( inventory is not null );
        Equal( 3, inventory!.Workspaces.Count );
        Equal( 5, inventory.Tabs.Count );
        Equal( 2, fake.Calls.Count );

        var argv = fake
            .Calls.Select( call => string.Join( ' ', call.Args ) )
            .Order( StringComparer.Ordinal )
            .ToArray( );

        Equal( "--session default tab list", argv[0] );
        Equal( "--session default workspace list", argv[1] );
        True( fake.Calls.All( call => call.File == "herdr" && call.Timeout == HerdrClient.ListTimeout ) );
        True( fake.Calls.All( call => !call.Args.Contains( "snapshot" ) && !call.Args.Contains( "api" ) ) );
        var tabs = fake.Calls.Single( call => call.Args[2] == "tab" );
        Equal( HerdrClient.TabListStandardOutputBytes, tabs.Limits.MaximumStandardOutputBytes );
        Equal( HerdrClient.TabListStandardErrorBytes, tabs.Limits.MaximumStandardErrorBytes );
        Equal( HerdrClient.MaximumMemoryBytes, tabs.Limits.MaximumMemoryBytes );
        var workspaces = fake.Calls.Single( call => call.Args[2] == "workspace" );
        Equal( HerdrClient.WorkspaceListStandardOutputBytes, workspaces.Limits.MaximumStandardOutputBytes );

        foreach ( var call in fake.Calls )
        {
            True( call.Limits.ClearEnvironment );
            var environment = call.Limits.EnvironmentVariables!;

            Equal( "PATH,HOME,XDG_RUNTIME_DIR,LANG,LC_ALL", string.Join( ',', environment.Keys.Order( new EnvironmentKeyOrder( ) ) ) );
            Equal( "/spec/bin", environment["PATH"] );
            Equal( "/home/spec", environment["HOME"] );
            Equal( "C.UTF-8", environment["LC_ALL"] );
            True( !environment.Keys.Any( static key => key.StartsWith( "HERDR_", StringComparison.Ordinal ) ) );
            True( !environment.ContainsKey( "OPENAI_API_KEY" ) );
        }

        // Sanitized records: the control-bearing id and the non-object were dropped;
        // the orphan tab keeps an empty workspace id; the empty tab id was dropped.
        True( inventory.Workspaces.All( workspace => HerdrClient.IsValidIdentifier( workspace.Id ) ) );
        Equal( "gone", inventory.Tabs.Single( tab => tab.Id == "gone:t1" ).WorkspaceId );
        Equal( "working", inventory.Workspaces[0].AgentStatus );
        Equal( 2L, inventory.Workspaces[0].TabCount );

        static Dictionary<string, string?> CreateParent( )
        {
            return new Dictionary<string, string?>( StringComparer.Ordinal )
            {
                ["PATH"] = "/spec/bin",
                ["HOME"] = "/home/spec",
                ["XDG_RUNTIME_DIR"] = "/run/spec",
                ["HERDR_SESSION"] = "hostile",
                ["HERDR_SOCKET_PATH"] = "/tmp/hostile.sock",
                ["OPENAI_API_KEY"] = "secret"
            };
        }
    }

    private static async Task HerdrClientFocusesAndVerifiesAsync( )
    {
        const string hostileId = "w1:t1; rm -rf ~ $(x) `y` \"z\"";
        HerdrFake fake = CreateSuccessfulTabFocusFake( );
        HerdrClient client = new( fake.Runner, static ( ) => true );
        var outcome = await client.FocusAsync( HerdrTargetKinds.Tab, hostileId, CancellationToken.None );
        True( outcome.Succeeded, outcome.Message );
        Equal( 1, fake.Calls.Count );
        Equal( 5, fake.Calls[0].Args.Count );

        Equal( "--session default tab focus", string.Join( ' ', fake
            .Calls[0]
            .Args.Take( 4 ) ) );

        Equal( hostileId, fake
            .Calls[0]
            .Args[4] );

        Equal( HerdrClient.FocusTimeout, fake.Calls[0].Timeout );

        HerdrFake workspaceFake = new( )
        {
            Respond = _ => HerdrResult(
                """{"id":"cli:workspace:focus","result":{"type":"workspace_info","workspace":{"workspace_id":"w2","focused":true,"number":2}}}""" )
        };

        True( (await new HerdrClient( workspaceFake.Runner, static ( ) => true ).FocusAsync( "workspace", "w2", CancellationToken.None )).Succeeded );

        Equal( "--session default workspace focus w2", string.Join( ' ', workspaceFake.Calls[0].Args ) );

        // Exit 0 without a matching focused acknowledgement is a failure.
        HerdrFake mismatched = new( )
        {
            Respond = _ => HerdrResult(
                """{"id":"cli:workspace:focus","result":{"type":"workspace_info","workspace":{"workspace_id":"w9","focused":true}}}""" )
        };

        True( !(await new HerdrClient( mismatched.Runner, static ( ) => true ).FocusAsync( "workspace", "w2", CancellationToken.None )).Succeeded );

        HerdrFake unfocused = new( )
        {
            Respond = _ => HerdrResult(
                """{"id":"cli:workspace:focus","result":{"type":"workspace_info","workspace":{"workspace_id":"w2","focused":false}}}""" )
        };

        True( !(await new HerdrClient( unfocused.Runner, static ( ) => true ).FocusAsync( "workspace", "w2", CancellationToken.None )).Succeeded );

        HerdrFake wrongType = new( )
        {
            Respond = _ => HerdrResult( """{"id":"cli:workspace:focus","result":{"type":"tab_info","workspace":{"workspace_id":"w2","focused":true}}}""" )
        };

        True( !(await new HerdrClient( wrongType.Runner, static ( ) => true ).FocusAsync( "workspace", "w2", CancellationToken.None )).Succeeded );
        True( !(await client.FocusAsync( "pane", "p1", CancellationToken.None )).Succeeded );
        True( !(await client.FocusAsync( "tab", "bad\nid", CancellationToken.None )).Succeeded );
        True( !(await client.FocusAsync( "tab", new string( 'x', HerdrClient.MaximumIdentifierCharacters + 1 ), CancellationToken.None )).Succeeded );

        Equal( 1, fake.Calls.Count );

        static HerdrFake CreateSuccessfulTabFocusFake( )
        {
            return new HerdrFake( )
            {
                Respond = args => HerdrResult( "{\"id\":\"cli:tab:focus\",\"result\":{\"tab\":{\"tab_id\":" +
                                               System.Text.Json.JsonSerializer.Serialize( args[4] ) +
                                               ",\"workspace_id\":\"w1\",\"focused\":true,\"label\":\"x\"," +
                                               "\"number\":1,\"pane_count\":1},\"type\":\"tab_info\"}}" )
            };
        }
    }

    private static async Task HerdrClientMapsFocusErrorsAsync( )
    {
        Equal( "That Herdr tab no longer exists. Search again.",
            (await FocusForAsync( HerdrResult( "", 1, """{"error":{"code":"tab_not_found","message":"tab w1:t9 not found"},"id":"cli:tab:focus"}""" ) ))
            .Message );

        Equal( "That Herdr space no longer exists. Search again.",
            (await FocusForAsync( HerdrResult( "", 1, """{"id":"cli:workspace:focus","error":{"code":"workspace_not_found","message":"x"}}""" ), "workspace" ))
            .Message );

        Equal( "Herdr is no longer running.",
            (await FocusForAsync( HerdrResult( "", 1, """{"id":"cli:tab:focus","error":{"code":"server_not_running","message":"no herdr server"}}""" ) ))
            .Message );

        Equal( "The Herdr client and server are incompatible.",
            (await FocusForAsync( HerdrResult( "", 1, """{"error":{"code":"protocol_mismatch","message":"x"}}""" ) )).Message );

        Equal( "Herdr could not switch to this tab.", (await FocusForAsync( HerdrResult( "", 2, "usage: herdr tab focus <id>" ) )).Message );

        HerdrFake timeout = new( )
        {
            Respond = _ => new ProcessResult
            {
                ExitCode = -1,
                StandardOutput = "",
                StandardError = "",
                TimedOut = true
            }
        };

        var late = await new HerdrClient( timeout.Runner, static ( ) => true ).FocusAsync( HerdrTargetKinds.Tab, "w1:t1", CancellationToken.None );

        True( !late.Succeeded );
        True( late.Message.Contains( "may already have happened", StringComparison.Ordinal ) );
        Equal( 1, timeout.Calls.Count );
    }
}
