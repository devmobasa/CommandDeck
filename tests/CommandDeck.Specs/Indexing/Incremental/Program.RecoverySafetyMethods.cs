using Microsoft.Data.Sqlite;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task IncrementalProjectionDeltaAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            await using SqliteCatalog catalog = new( new StorageOptions { DatabasePath = database } );
            var path = Path.Combine( sandbox, "note.txt" );
            IndexedItem Item( string? body = "beforeedit", long modified = 0 ) => new( )
            {
                StableId = StableId.Create( ResultKinds.File, path ),
                Path = path,
                Title = "note.txt",
                Kind = ResultKinds.File,
                Body = body,
                ModifiedUnixMilliseconds = modified,
                IncludeTitleInSearch = body is not null,
                IncludeMetadataInSearch = body is not null,
                ProviderId = ProviderIds.Files,
                SourceId = SourceIds.Files
            };

            await ApplyAsync( Item( ) );
            await using SqliteConnection connection = new( $"Data Source={database};Mode=ReadOnly;Pooling=False" );
            await connection.OpenAsync( );
            await using var read = connection.CreateCommand( );
            read.CommandText = "SELECT fts_rowid FROM catalog_items;";
            var id = await read.ExecuteScalarAsync( );
            await ApplyAsync( Item( ) );
            await ApplyAsync( Item( modified: 1337 ) );
            Equal( id, await read.ExecuteScalarAsync( ) );
            True( catalog.Publication is { Inserted: 1, Unchanged: 1, Updated: 1, SearchMutations: 1, StagedItems: 2 } );

            using CancellationTokenSource stop = new( );
            IStagedPathChangeStore staged = catalog;
            await ThrowsAsync<OperationCanceledException>( async ( ) =>
                await staged.ReplacePathsAsync( [new StagedPathChange( sandbox, true, CancelAfterStaging( ) )], stop.Token ) );
            Equal( id, await read.ExecuteScalarAsync( ) );
            Equal( 1, (await SearchAsync( catalog, "beforeedit" )).Count );
            await ApplyAsync( Item( null ) );
            Equal( 0, (await SearchAsync( catalog, "beforeedit" )).Count );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( database ) );

            ValueTask ApplyAsync( IndexedItem entry ) =>
                catalog.ApplyPathChangesAsync( [new IndexedPathChange { Path = path, Items = [entry] }], CancellationToken.None );

            async IAsyncEnumerable<IndexedItem> CancelAfterStaging( )
            {
                yield return Item( "discarded" );
                await stop.CancelAsync( );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task OverflowDuringRecoveryAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var first = Directory.CreateDirectory( Path.Combine( sandbox, "lost" ) ).FullName;
        var second = Directory.CreateDirectory( Path.Combine( sandbox, "healthy" ) ).FullName;
        var destination = Path.Combine( second, "moved.txt" );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            var options = CreateIncrementalIndexOptions( database, first, second );
            IncrementalEventJournal journal = new( database );
            True( journal.Initialize( ) );
            List<string[]> scopes = [];
            List<string[]> replay = [];
            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                static ( _, _ ) => ValueTask.FromResult( true ), ( roots, outside, _ ) =>
                {
                    scopes.Add( [.. roots] );
                    replay.Add( [.. outside.Select( static request => request.Path )] );
                    if ( scopes.Count == 1 )
                    {
                        journal.Append( IncrementalEventKind.Overflow, second, null );
                        journal.Append( IncrementalEventKind.Upsert, Path.Combine( first, "later.txt" ), null );
                    }

                    return ValueTask.FromResult( true );
                }, journal );
            engine.ReportWatcherOverflow( first );
            engine.ReportWatcherOverflow( first );
            journal.Append( IncrementalEventKind.Rename, destination, Path.Combine( first, "source.txt" ) );
            await engine.ProcessPendingAsync( engine.CapturePendingBatch( )!, CancellationToken.None );
            Equal( 2L, journal.PendingCount );
            await engine.ProcessPendingAsync( engine.CapturePendingBatch( )!, CancellationToken.None );
            Equal( 0L, journal.PendingCount );
            Equal( first, scopes[0].Single( ) );
            Equal( destination, replay[0].Single( ) );
            Equal( second, scopes[1].Single( ) );
            Equal( Path.Combine( first, "later.txt" ), replay[1].Single( ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task BackgroundPacingAsync( )
    {
        True( IndexWriteBudget.ShouldBackOff( "some avg10=1.00 avg60=0.10 avg300=0.01 total=10", 1 ) );
        True( !IndexWriteBudget.ShouldBackOff( "some avg10=0.90 avg60=5.00 avg300=5.00 total=10", 1 ) );
        True( !IndexWriteBudget.ShouldBackOff( "unavailable", 1 ) );
        IndexWriteBudget budget = new( );
        Equal( 0L, budget.Reserve( 1000, 1_000_000, recovery: false, busy: false ) );
        Equal( 200L, budget.Reserve( 1000, 1_000_000, recovery: false, busy: false ) );
        Equal( 400L, budget.Reserve( 1200, 1_000_000, recovery: false, busy: true ) );
        Equal( 0L, budget.Reserve( 2000, 1_000_000, recovery: false, busy: false ) );
        using CancellationTokenSource stop = new( );
        var waiting = budget.PaceAsync( 200_000_000, recovery: true, stop.Token );
        True( !waiting.IsCompleted );
        await stop.CancelAsync( );
        await ThrowsAsync<OperationCanceledException>( async ( ) => await waiting );
        await budget.PaceAsync( 0, recovery: false, CancellationToken.None );
        var limit = budget.BatchLimit;
        budget.Observe( 1, 0, 0, 131072 );
        Equal( limit, budget.BatchLimit );
        budget.Observe( 1024, 0, 0, 16_777_216 );
        True( budget.BatchLimit < limit );
        True( budget.Estimate( 1, 0, 0 ) > budget.Estimate( 0, 0, 1 ) );
    }

    private static async Task OverflowPreservesInaccessibleAsync( )
    {
        if ( !OperatingSystem.IsLinux( ) )
        {
            throw new SpecSkippedException( "This fixture requires Linux." );
        }

        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "documents" );
        var blocked = Directory.CreateDirectory( Path.Combine( root, "unreadable" ) ).FullName;
        var path = Path.Combine( blocked, "note.txt" );
        File.WriteAllText( path, "retainmarker" );
        var options = CreateIncrementalIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        try
        {
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, CancellationToken.None );
            File.SetUnixFileMode( blocked, UnixFileMode.None );
            indexer.ReportWatcherOverflow( root );
            True( await WaitUntilAsync( async ( ) =>
                (await indexer.GetIncrementalStatusAsync( CancellationToken.None )) is
                { PendingEventCount: 0, ReconciliationRequired: false, LastReconciledRootCount: 1 }, TimeSpan.FromSeconds( 5 ) ) );
            Equal( 1, (await SearchAsync( catalog, "retainmarker" )).Count );
            File.SetUnixFileMode( blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
            File.Delete( path );
            indexer.ReportWatcherOverflow( root );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "retainmarker" )).Count == 0, TimeSpan.FromSeconds( 5 ) ) );
        }
        finally
        {
            File.SetUnixFileMode( blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
