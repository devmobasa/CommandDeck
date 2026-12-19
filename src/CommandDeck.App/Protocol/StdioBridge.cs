namespace CommandDeck;

public static class StdioBridge
{
    public static async Task<int> RunAsync( string? socketPath, CancellationToken cancellationToken )
    {
        await using var client = await UnixProtocolClient
            .ConnectAsync( socketPath, cancellationToken )
            .ConfigureAwait( false );

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource( cancellationToken );
        using var standardInput = Console.OpenStandardInput( );
        BoundedLineReader input = new( standardInput, ProtocolLimits.MaximumRequestBytes );
        using SemaphoreSlim stdoutLock = new( 1, 1 );
        BridgeState state = new( );
        var responses = PumpResponsesAsync( client, stdoutLock, state, lifetime.Token );
        var requests = PumpRequestsAsync( client, input, stdoutLock, state, lifetime.Token );

        try
        {
            var completed = await Task
                .WhenAny( requests, responses, state.AllRequestsCompleted )
                .ConfigureAwait( false );

            if ( completed == requests )
            {
                await requests.ConfigureAwait( false );

                completed = await Task
                    .WhenAny( responses, state.AllRequestsCompleted )
                    .ConfigureAwait( false );
            }

            if ( completed == responses )
            {
                await responses.ConfigureAwait( false );
            }
        }
        finally
        {
            lifetime.Cancel( );

            try
            {
                await Task
                    .WhenAll( requests, responses )
                    .ConfigureAwait( false );
            }
            catch ( OperationCanceledException ) when ( lifetime.IsCancellationRequested )
            {
            }
        }

        return 0;
    }

    private static async Task PumpRequestsAsync( UnixProtocolClient client, BoundedLineReader input, SemaphoreSlim stdoutLock, BridgeState state,
        CancellationToken cancellationToken )
    {
        try
        {
            while ( !cancellationToken.IsCancellationRequested )
            {
                string? line;

                try
                {
                    line = await input
                        .ReadLineAsync( cancellationToken )
                        .ConfigureAwait( false );
                }
                catch ( Exception exception ) when ( exception is InvalidDataException or PayloadTooLargeException )
                {
                    await WriteErrorAsync( stdoutLock, exception.Message, cancellationToken )
                        .ConfigureAwait( false );

                    continue;
                }

                if ( line is null )
                {
                    break;
                }

                ProtocolRequest? request;

                try
                {
                    request = ProtocolJson.DeserializeRequest( line );

                    if ( request is not null )
                    {
                        ProtocolRequestValidator.Validate( request, deferFilterResolution: true );
                    }
                }
                catch ( Exception exception ) when ( exception is System.Text.Json.JsonException or InvalidOperationException )
                {
                    await WriteErrorAsync( stdoutLock, exception.Message, cancellationToken )
                        .ConfigureAwait( false );

                    continue;
                }

                if ( request is null )
                {
                    continue;
                }

                state.RequestStarted( );

                try
                {
                    await client
                        .SendAsync( request, cancellationToken )
                        .ConfigureAwait( false );
                }
                catch
                {
                    state.RequestFinished( );

                    throw;
                }
            }
        }
        finally
        {
            state.InputCompleted( );
        }
    }

    private static async Task PumpResponsesAsync( UnixProtocolClient client, SemaphoreSlim stdoutLock, BridgeState state,
        CancellationToken cancellationToken )
    {
        await foreach ( var response in client
                           .ReadRawMessagesAsync( cancellationToken )
                           .ConfigureAwait( false ) )
        {
            await WriteLineLockedAsync( stdoutLock, response, cancellationToken )
                .ConfigureAwait( false );

            if ( IsDoneMessage( response ) )
            {
                state.RequestFinished( );
            }
        }
    }

    private static bool IsDoneMessage( string response )
    {
        if ( !response.Contains( ProtocolMessageTypes.Done, StringComparison.Ordinal ) )
        {
            return false;
        }

        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes( response );
            System.Text.Json.Utf8JsonReader reader = new( bytes );
            if ( !reader.Read( ) || reader.TokenType != System.Text.Json.JsonTokenType.StartObject )
            {
                return false;
            }

            while ( reader.Read( ) && reader.TokenType != System.Text.Json.JsonTokenType.EndObject )
            {
                if ( reader.TokenType != System.Text.Json.JsonTokenType.PropertyName )
                {
                    continue;
                }

                var isType = reader.ValueTextEquals( "type"u8 );
                if ( !reader.Read( ) )
                {
                    return false;
                }

                if ( isType )
                {
                    return reader.TokenType == System.Text.Json.JsonTokenType.String && reader.ValueTextEquals( "done"u8 );
                }

                reader.TrySkip( );
            }
        }
        catch ( System.Text.Json.JsonException )
        {
        }

        return false;
    }

    private static async ValueTask WriteErrorAsync( SemaphoreSlim stdoutLock, string message, CancellationToken cancellationToken )
    {
        var response = ProtocolJson.SerializeMessage( new ProtocolMessage { RequestId = 0, Type = ProtocolMessageTypes.Error, Error = message } );

        await WriteLineLockedAsync( stdoutLock, response, cancellationToken )
            .ConfigureAwait( false );
    }

    private static async ValueTask WriteLineLockedAsync( SemaphoreSlim stdoutLock, string line, CancellationToken cancellationToken )
    {
        await stdoutLock
            .WaitAsync( cancellationToken )
            .ConfigureAwait( false );

        try
        {
            await Console
                .Out.WriteLineAsync( line.AsMemory( ), cancellationToken )
                .ConfigureAwait( false );

            await Console
                .Out.FlushAsync( cancellationToken )
                .ConfigureAwait( false );
        }
        finally
        {
            stdoutLock.Release( );
        }
    }

    private sealed class BridgeState
    {
        private readonly TaskCompletionSource _completed = new( TaskCreationOptions.RunContinuationsAsynchronously );
        private int _outstanding;
        private int _inputCompleted;

        public Task AllRequestsCompleted => _completed.Task;

        public void RequestStarted( ) => Interlocked.Increment( ref _outstanding );

        public void RequestFinished( )
        {
            var remaining = Interlocked.Decrement( ref _outstanding );
            if ( remaining < 0 )
            {
                Interlocked.Exchange( ref _outstanding, 0 );

                return;
            }

            TryComplete( remaining );
        }

        public void InputCompleted( )
        {
            Interlocked.Exchange( ref _inputCompleted, 1 );
            TryComplete( Volatile.Read( ref _outstanding ) );
        }

        private void TryComplete( int outstanding )
        {
            if ( outstanding == 0 && Volatile.Read( ref _inputCompleted ) == 1 )
            {
                _completed.TrySetResult( );
            }
        }
    }
}
