using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    // Run after a clean stop. Interrupt only this disposable daemon, with the
    // foreground edit durable but the directory transaction still invisible.
    private static async Task NativePublicationRestartAsync( ProcessStartInfo start, string socket, string root, string documents )
    {
        var database = Path.Combine( root, "catalog.db" );
        var control = Path.Combine( documents, "controltomato.txt" );
        var incoming = Directory.CreateDirectory( Path.Combine( root, "incoming" ) ).FullName;
        var moved = Path.Combine( documents, "published" );
        var payload = new string( 'z', 65536 );
        for ( var i = 0; i < 320; i++ )
        {
            await File.WriteAllTextAsync( Path.Combine( incoming, $"file{i}.txt" ), payload );
        }

        using var timeout = new CancellationTokenSource( TimeSpan.FromSeconds( 100 ) );
        var token = timeout.Token;
        await RunAsync( retry: false );
        await RunAsync( retry: true );
        Console.WriteLine( "PASS Native AOT restart recovered an in-flight favorite and replayed the pending mixed directory changes" );

        async Task RunAsync( bool retry )
        {
            using var daemon = Process.Start( start ) ?? throw new InvalidOperationException( "Failed to launch the publication fixture." );
            var errors = daemon.StandardError.ReadToEndAsync( );
            var output = daemon.StandardOutput.ReadToEndAsync( );
            try
            {
                await using var client = await ConnectWithRetryAsync( socket );
                long id = 0;

                async Task<IncrementalIndexStatus> StatusAsync( )
                {
                    await client.SendAsync( new ProtocolRequest { RequestId = ++id, Operation = ProtocolOperations.Status }, token );
                    return (await CollectUntilDoneAsync( client, id )).Single( m => m.RuntimeStatus is not null ).RuntimeStatus!.Indexing;
                }

                async Task<SearchResult?> FindAsync( string term, string file )
                {
                    await client.SendAsync( new ProtocolRequest { RequestId = ++id, Operation = ProtocolOperations.Search, Query = term }, token );
                    var expected = StableId.Create( ResultKinds.File, file );
                    var replies = await CollectUntilDoneAsync( client, id );
                    True( replies.All( m => m.Type != "error" ) );
                    return replies.FirstOrDefault( m => m.Result?.Id == expected )?.Result;
                }

                if ( !retry )
                {
                    True( await WaitUntilAsync( async ( ) => (await StatusAsync( )).Roots.Single( ).Watched, TimeSpan.FromSeconds( 10 ) ) );
                    Equal( 0L, (await StatusAsync( )).Publication.Generations );
                    await File.WriteAllTextAsync( control, "bookmark target", token );
                    True( await WaitUntilAsync( async ( ) => await FindAsync( "controltomato", control ) is not null, TimeSpan.FromSeconds( 10 ) ) );
                    var baseline = WalBytes( database );
                    Directory.Move( incoming, moved );
                    while ( WalBytes( database ) < baseline + 1_000_000 )
                    {
                        await Task.Delay( 5, token );
                    }

                    var hit = await FindAsync( "controltomato", control );
                    ArgumentNullException.ThrowIfNull( hit );
                    await client.SendAsync( new ProtocolRequest
                    {
                        RequestId = ++id,
                        Operation = ProtocolOperations.FavoriteSet,
                        ResultId = hit.Id,
                        Enabled = true
                    }, token );
                    True( (await ReadMessageAsync( client, id, "customization-result", token ))?.Customization?.IsFavorite == true );
                    File.WriteAllText( Path.Combine( moved, "file0.txt" ), "obsoletewrite" );
                    File.WriteAllText( Path.Combine( moved, "file0.txt" ), "lastwrite" );
                    File.WriteAllText( Path.Combine( moved, "file1.txt" ), "otherwrite" );
                    File.Delete( Path.Combine( moved, "file2.txt" ) );
                    File.Move( Path.Combine( moved, "file3.txt" ), Path.Combine( moved, "renamed.txt" ) );
                    File.WriteAllText( Path.Combine( documents, "late.txt" ), "latearrival" );
                    True( Directory.EnumerateFiles( root, "*.index-personalization-*" ).Any( ) );
                    True( !Snapshot( ).ContainsKey( Path.Combine( moved, "file0.txt" ) ) );
                    return;
                }

                True( await WaitUntilAsync( async ( ) =>
                {
                    var status = await StatusAsync( );
                    return status.PendingEventCount == 0 && !status.Reconciling && !status.ReconciliationRequired &&
                        await FindAsync( "lastwrite", Path.Combine( moved, "file0.txt" ) ) is not null &&
                        await FindAsync( "latearrival", Path.Combine( documents, "late.txt" ) ) is not null;
                }, TimeSpan.FromSeconds( 60 ) ) );
                True( (await FindAsync( "controltomato", control ))?.IsFavorite == true );
                True( await FindAsync( "obsoletewrite", Path.Combine( moved, "file0.txt" ) ) is null );
                True( await FindAsync( "otherwrite", Path.Combine( moved, "file1.txt" ) ) is not null );
                var replayed = Snapshot( );
                Equal( 321, replayed.Count );
                True( replayed.ContainsKey( Path.Combine( moved, "renamed.txt" ) ) );
                True( !replayed.ContainsKey( Path.Combine( moved, "file2.txt" ) ) );
                await client.SendAsync( new ProtocolRequest { RequestId = ++id, Operation = ProtocolOperations.Reindex, Scope = "full" }, token );
                True( (await CollectUntilDoneAsync( client, id )).Any( m => m.ReindexReport is not null ) );
                var rebuilt = Snapshot( );
                Equal( replayed.Count, rebuilt.Count );
                True( replayed.All( pair => rebuilt.GetValueOrDefault( pair.Key ) == pair.Value ) );
                Equal( "manual", (await StatusAsync( )).Publication.LastGenerationKind );
                True( !Directory.EnumerateFiles( root, "*.index-personalization-*" ).Any( ) );
            }
            finally
            {
                if ( !daemon.HasExited )
                {
                    daemon.Kill( entireProcessTree: true );
                }

                await daemon.WaitForExitAsync( );
                await Task.WhenAll( output, errors );
            }
        }

        Dictionary<string, string> Snapshot( )
        {
            using SqliteConnection connection = new( new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString( ) );
            connection.Open( );
            using var command = connection.CreateCommand( );
            command.CommandText = """
                SELECT i.path, f.body FROM catalog_items i
                LEFT JOIN catalog_fts f ON i.fts_rowid=f.rowid AND i.stable_id=f.stable_id
                WHERE i.source_id='files';
                """;
            using var rows = command.ExecuteReader( );
            Dictionary<string, string> result = new( StringComparer.Ordinal );
            while ( rows.Read( ) )
            {
                result.Add( rows.GetString( 0 ), rows.GetString( 1 ) );
            }

            return result;
        }
    }
}
