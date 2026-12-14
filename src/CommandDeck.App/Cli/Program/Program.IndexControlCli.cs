using System.Text.Json;

namespace CommandDeck;

public static partial class Program
{
    private static async Task<int> RunIndexControlCliAsync( CliArguments arguments, CancellationToken cancellationToken )
    {
        var action = ReadCliAction( arguments.PositionalsAfterCommand( ), 0, StatusCommand );
        var operation = action switch
        {
            PauseCommand => ProtocolOperations.IndexPause,
            ResumeCommand => ProtocolOperations.IndexResume,
            StatusCommand => ProtocolOperations.Status,
            _ => null
        };
        if ( operation is null )
        {
            Console.Error.WriteLine( "Use 'index status', 'index pause', or 'index resume'." );

            return 2;
        }

        var client = await ConnectPreferenceDaemonAsync( arguments, cancellationToken )
            .ConfigureAwait( false );
        if ( client is null )
        {
            return await RunWithRuntimeAsync( arguments, cancellationToken )
                .ConfigureAwait( false );
        }

        await using ( client )
        {
            var request = new ProtocolRequest { RequestId = 1, Operation = operation, RootId = arguments.GetOption( CliOptionNames.Root ) };
            await client.SendAsync( request, cancellationToken )
                .ConfigureAwait( false );

            RuntimeStatusSnapshot? status = null;
            await foreach ( var line in client.ReadRawMessagesAsync( cancellationToken ).ConfigureAwait( false ) )
            {
                var message = JsonSerializer.Deserialize( line, CommandDeckJsonContext.Default.ProtocolMessage );
                if ( message?.Type == ProtocolMessageTypes.Error )
                {
                    throw new InvalidOperationException( message.Error );
                }

                status ??= message?.RuntimeStatus;
                if ( message?.Type == ProtocolMessageTypes.Done )
                {
                    if ( status is null )
                    {
                        throw new InvalidOperationException( "The daemon did not return indexing status." );
                    }

                    return operation == ProtocolOperations.Status
                        ? WriteIndexStatus( arguments, new IndexStatusResult( "daemon", status.ProcessId, status.StartedAt, status.Indexing ) )
                        : WriteIndexControlStatus( status.Indexing );
                }
            }
        }

        throw new InvalidOperationException( "The daemon disconnected before returning indexing status." );
    }

    private static int WriteIndexStatus( CliArguments arguments, IndexStatusResult result )
    {
        if ( arguments.HasFlag( CliOptionNames.Json ) )
        {
            Console.WriteLine( JsonSerializer.Serialize( result, CommandDeckJsonContext.Default.IndexStatusResult ) );

            return 0;
        }

        var status = result.Indexing;
        var activity = status.Activity;
        var publication = status.Publication;
        WriteIndexControlStatus( status, "items at last root scan" );
        Console.WriteLine( $"source={result.Source} pending={status.PendingEventCount} oldestPendingMilliseconds={activity.OldestPendingMilliseconds}" );
        Console.WriteLine( $"activity received={activity.Received} applied={activity.Applied} coalesced={activity.Coalesced} " +
                           $"kernelOverflows={activity.KernelOverflows} lostSignals={activity.LostSignals}" );
        Console.WriteLine( $"  policyChanges={activity.PolicyChanges} policyInputs={activity.PolicyInputs} policyBytes={activity.PolicyBytes}" );
        Console.WriteLine( $"publication inserted={publication.Inserted} updated={publication.Updated} removed={publication.Removed} " +
                           $"searchMutations={publication.SearchMutations} directoryScans={publication.DirectoryScans} inspected={publication.Inspected}" );
        Console.WriteLine( $"  walPagesWritten={publication.WalPagesWritten} checkpointedFrames={publication.CheckpointedFrames} " +
                           $"remainingCheckpointFrames={publication.RemainingCheckpointFrames}" );
        Console.WriteLine( $"  estimatedWalBytes={publication.EstimatedWalBytes} stageWrittenBytes={publication.StageWrittenBytes} " +
                           $"pacingMilliseconds={publication.PacingMilliseconds}" );

        return 0;
    }
}
