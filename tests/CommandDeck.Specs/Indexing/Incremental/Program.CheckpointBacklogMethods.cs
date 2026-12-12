using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task CheckpointBacklogAsync( bool foreground )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        var disk = Environment.GetEnvironmentVariable( "COMMANDDECK_PINNED_REPLAY" ) == "1";
        var files = disk ? 15000 : 2048;
        try
        {
            var storage = new StorageOptions { DatabasePath = database };
            await using SqliteCatalog catalog = new( storage, privacy: new PrivacyOptions { StoreUsageHistory = true } );
            await catalog.InitializeAsync( default );
            await using var earlier = await catalog.OpenAsync( default );
            await using var counters = new ReplayCounters( foreground ? "pinned-foreground" : "pinned-idle" );
            counters.Attach( catalog );
            List<double> timings = [];
            using ( var reader = earlier.BeginTransaction( deferred: true ) )
            {
                using var read = earlier.CreateCommand( );
                read.Transaction = reader;
                read.CommandText = "SELECT count(*) FROM catalog_items;";
                Equal( 0L, ( long ) read.ExecuteScalar( )! );
                for ( var i = 0; i < 2; i++ )
                {
                    var path = $"/tree{i}";
                    await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                        [new StagedPathChange( path, true, Items( path ), ScanDirectory: true, Background: true, Recovery: !disk )], default );
                    Equal( 0L, ( long ) read.ExecuteScalar( )! );
                    Equal( ( long ) files * (i + 1), (await catalog.GetStatsAsync( default )).FileCount );
                }
            }

            var before = new FileInfo( database ).Length;
            if ( foreground )
            {
                var started = Environment.TickCount64;
                var result = (await SearchAsync( catalog, "file649" ))[0];
                timings.Add( Environment.TickCount64 - started );
                var logical = WriteChars( );
                await catalog.SetFavoriteAsync( result, true, default );
                await catalog.UsageHistory.RecordInvocationAsync( result.Id, "open", null, default );
                using var update = earlier.CreateCommand( );
                update.CommandText = "UPDATE usage SET use_count=use_count+1 WHERE stable_id=$id;";
                update.Parameters.AddWithValue( "$id", result.Id );
                Equal( 1, update.ExecuteNonQuery( ) );
                Console.WriteLine( $"pending foreground logical={WriteChars( ) - logical} elapsed={Environment.TickCount64 - started}ms" );
                True( WriteChars( ) - logical < 1_000_000 );
            }

            True( await WaitUntilAsync( async ( ) =>
            {
                var started = Environment.TickCount64;
                var results = await SearchAsync( catalog, "file649" );
                timings.Add( Environment.TickCount64 - started );
                True( results.Count > 0 );
                using var probe = earlier.CreateCommand( );
                probe.CommandText = "PRAGMA wal_checkpoint(NOOP);";
                using var status = probe.ExecuteReader( );
                return status.Read( ) && status.GetInt32( 0 ) == 0 && status.GetInt32( 1 ) == status.GetInt32( 2 )
                    && new FileInfo( database ).Length > before;
            }, TimeSpan.FromSeconds( disk ? 60 : 10 ) ) );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );
            await counters.ReportAsync( timings, 5, 1 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        async IAsyncEnumerable<IndexedItem> Items( string root )
        {
            var suffix = string.Concat( Enumerable.Repeat( "-long-generated-file-name", 4 ) );
            for ( var i = 0; i < files; i++ )
            {
                var file = $"{root}/file{i}{suffix}.txt";
                yield return new IndexedItem
                {
                    StableId = StableId.Create( ResultKinds.File, file ),
                    Kind = ResultKinds.File,
                    Path = file,
                    Title = Path.GetFileName( file ),
                    ProviderId = ProviderIds.Files,
                    SourceId = SourceIds.Files,
                    Body = disk ? "" : new string( 'a', 2500 )
                };
            }

            await Task.CompletedTask;
        }
    }
}
