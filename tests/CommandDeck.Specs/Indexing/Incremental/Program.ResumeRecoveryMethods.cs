namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task ResumeWatchesExternalRulesAsync( )
    {
        foreach ( var all in new[] { false, true } )
        {
            var sandbox = CreateIncrementalSpecRoot( );
            try
            {
                var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
                var incoming = Directory.CreateDirectory( Path.Combine( sandbox, "incoming" ) ).FullName;
                var metadata = Directory.CreateDirectory( Path.Combine( sandbox, "metadata" ) ).FullName;
                var info = Directory.CreateDirectory( Path.Combine( metadata, "info" ) ).FullName;
                var rules = Path.Combine( info, "exclude" );
                await File.WriteAllTextAsync( rules, "first.txt\n" );
                await File.WriteAllTextAsync( Path.Combine( incoming, ".git" ), $"gitdir: {metadata}\n" );
                await File.WriteAllTextAsync( Path.Combine( incoming, "first.txt" ), "firstexternalmarker" );
                await File.WriteAllTextAsync( Path.Combine( incoming, "second.txt" ), "secondexternalmarker" );
                var options = CreateIndexOperationsOptions( sandbox, [root] );
                await using SqliteCatalog catalog = new( options.Storage );
                await using IndexCoordinator indexer = new( catalog, catalog, options );
                await indexer.ReindexAsync( null, default );
                var id = all ? null : (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).Id;
                await indexer.PauseAsync( id, default );
                Directory.Move( incoming, Path.Combine( root, "checkout" ) );
                True( await WaitUntilAsync( async ( ) => (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).PendingEventCount > 0,
                    TimeSpan.FromSeconds( 5 ) ) );
                await indexer.ResumeAsync( id, default );
                Equal( 0, (await SearchAsync( catalog, "firstexternalmarker" )).Count );
                Equal( 1, (await SearchAsync( catalog, "secondexternalmarker" )).Count );
                var changes = (await indexer.GetIncrementalStatusAsync( default )).Activity.PolicyChanges;
                await File.WriteAllTextAsync( rules, "second.txt\n" );
                True( await WaitUntilAsync( async ( ) =>
                    (await indexer.GetIncrementalStatusAsync( default )).Activity.PolicyChanges > changes &&
                    (await SearchAsync( catalog, "firstexternalmarker" )).Count == 1 &&
                    (await SearchAsync( catalog, "secondexternalmarker" )).Count == 0, TimeSpan.FromSeconds( 4 ) ),
                    "external exclude changed without a root event" );
                Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );
            }
            finally
            {
                DeleteIncrementalSpecRoot( sandbox );
            }
        }
    }

    private static async Task ResumeIsolatesMissingRootsAsync( )
    {
        foreach ( var missingFirst in new[] { true, false } )
        {
            var sandbox = CreateIncrementalSpecRoot( );
            try
            {
                var root = Directory.CreateDirectory( Path.Combine( sandbox, "healthy" ) ).FullName;
                var missing = Path.Combine( sandbox, "missing" );
                var options = CreateIndexOperationsOptions( sandbox, missingFirst ? [missing, root] : [root, missing] );
                await using SqliteCatalog catalog = new( options.Storage );
                await using IndexCoordinator indexer = new( catalog, catalog, options );
                await indexer.ReindexAsync( null, default );
                await indexer.PauseAsync( null, default );
                await File.WriteAllTextAsync( Path.Combine( root, "control.txt" ), "controlmarker" );
                await indexer.ResumeAsync( null, default );
                var roots = (await indexer.GetIncrementalStatusAsync( default )).Roots;
                var failed = roots.Single( r => r.Path == missing );
                True( failed is { Paused: true, PendingEventCount: > 0, LastError: not null } );
                True( !roots.Single( r => r.Path == root ).Paused );
                var persisted = new IndexRootStateStore( options.Storage.DatabasePath ).Read( );
                True( persisted[failed.Id].Paused && !persisted[roots.Single( r => r.Path == root ).Id].Paused );
                Equal( 1, (await SearchAsync( catalog, "controlmarker" )).Count );
                await VerifyAsync( root, "healthyaftermarker" );
                Directory.CreateDirectory( missing );
                await indexer.ResumeAsync( failed.Id, default );
                await VerifyAsync( missing, "returnedmarker" );
                await VerifyAsync( root, "stillactivemarker" );

                async Task VerifyAsync( string directory, string marker )
                {
                    await File.WriteAllTextAsync( Path.Combine( directory, "after.txt" ), marker );
                    True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, marker )).Count == 1, TimeSpan.FromSeconds( 5 ) ), marker );
                }
            }
            finally
            {
                DeleteIncrementalSpecRoot( sandbox );
            }
        }
    }

    private static async Task ResumePacingAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            var options = CreateIndexOperationsOptions( sandbox, [root] );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            await indexer.PauseAsync( null, default );
            await File.WriteAllTextAsync( Path.Combine( root, "edit.txt" ), "pacedmarker" );
            catalog.WriteBudget.Reserve( Environment.TickCount64, 50_000_000, false, false );
            using CancellationTokenSource stop = new( );
            var resume = indexer.ResumeAsync( null, stop.Token ).AsTask( );
            await Task.Delay( 100 );
            True( !resume.IsCompleted, "resume bypassed the write budget" );
            await stop.CancelAsync( );
            await ThrowsAsync<OperationCanceledException>( async ( ) => await resume );
            var persisted = new IndexRootStateStore( options.Storage.DatabasePath ).Read( ).Values.Single( );
            True( persisted.Paused && persisted.PendingEventCount > 0 );
            await indexer.ResumeAsync( null, default );
            Equal( 1, (await SearchAsync( catalog, "pacedmarker" )).Count );
            Equal( 0L, catalog.Publication.RecoveryBatches );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task JournalRefillPreservesAgeAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            IncrementalEventJournal Open( string boot ) => new( database, static stream => stream.Flush( ), boot, capacity: 2 );
            using ( var journal = Open( "boot-a" ) )
            {
                True( journal.Initialize( ) );
                for ( var i = 0; i < 4; i++ )
                {
                    journal.Append( IncrementalEventKind.Upsert, $"/file{i}", null );
                }

                await Task.Delay( 100 );
                journal.AdvanceCheckpoint( 2, null );
                True( journal.OldestPendingMilliseconds >= 80, "refill reset queue age" );
            }

            using ( var reopened = Open( "boot-a" ) )
            {
                True( reopened.Initialize( ) );
                True( reopened.OldestPendingMilliseconds >= 80, "same-boot restart reset queue age" );
            }

            using var rebooted = Open( "boot-b" );
            var started = Environment.TickCount64;
            True( rebooted.Initialize( ) );
            True( rebooted.OldestPendingMilliseconds <= Environment.TickCount64 - started + 1 );
            Equal( 2L, rebooted.PendingCount );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static void JournalPayloadBudget( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            Directory.CreateDirectory( sandbox );
            List<IncrementalJournalEvent> entries = [];
            for ( var i = 0; i < 6; i++ )
            {
                var path = Path.Combine( sandbox, $"large{i}.txt" );
                using var file = File.Create( path );
                file.SetLength( 2_000_000 );
                entries.Add( new IncrementalJournalEvent( i + 1, IncrementalEventKind.Rename, path, path + ".old" ) );
            }

            var batch = IndexWriteBudget.LimitPayload( entries, 2_000_000 );
            Equal( 3, batch.Count );
            True( batch.SequenceEqual( entries.Take( 3 ) ) );
            Equal( 6, IndexWriteBudget.LimitPayload( entries, 1024 ).Count );
            Equal( 1, IndexWriteBudget.LimitPayload( [entries[0]], 1024 ).Count );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task ExternalRegistrationGapAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var database = Path.Combine( sandbox, "catalog.db" );
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            var control = Path.Combine( sandbox, "exclude" );
            await File.WriteAllTextAsync( control, "first.txt" );
            var options = CreateIncrementalIndexOptions( database, root );
            IndexExclusionPolicy policy = new( options.Indexing, options.Privacy, database );
            IncrementalEventJournal journal = new( database );
            True( journal.Initialize( ) );
            await using IncrementalIndexEngine engine = new( options, policy, static ( _, _ ) => ValueTask.FromResult( true ),
                static ( _, _, _ ) => ValueTask.FromResult( true ), journal );
            engine.Pause( null );
            engine.BeginResume( null );
            policy.Inputs.RegisterControlFile( control, root );
            policy.Inputs.ReadText( control );
            // Rule changed after the scan read it, before the watcher existed.
            await File.WriteAllTextAsync( control, "other.txt" );
            await engine.SavePolicyStateAsync( default, resuming: true );
            var replay = journal.ReadPending( ).Single( );
            Equal( IncrementalEventKind.PolicyChanged, replay.Kind );
            Equal( root, replay.Path );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task ResumeAfterCommitCancellationAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        try
        {
            var root = Directory.CreateDirectory( Path.Combine( sandbox, "watched" ) ).FullName;
            var options = CreateIndexOperationsOptions( sandbox, [root] );
            await using SqliteCatalog catalog = new( options.Storage );
            await using IndexCoordinator indexer = new( catalog, catalog, options );
            await indexer.ReindexAsync( null, default );
            await indexer.PauseAsync( null, default );
            var incoming = Directory.CreateDirectory( Path.Combine( sandbox, "incoming" ) ).FullName;
            for ( var i = 0; i < 2048; i++ )
            {
                File.WriteAllText( Path.Combine( incoming, $"file{i}.txt" ), "sample" );
            }

            var moved = Path.Combine( root, "tree" );
            Directory.Move( incoming, moved );
            True( await WaitUntilAsync( async ( ) => (await indexer.GetIncrementalStatusAsync( default )).Roots.Single( ).PendingEventCount > 0,
                TimeSpan.FromSeconds( 5 ) ) );
            using CancellationTokenSource stop = new( );
            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase == "commit-end" )
                {
                    stop.Cancel( );
                }
            };
            await ThrowsAsync<OperationCanceledException>( async ( ) => await indexer.ResumeAsync( null, stop.Token ) );
            var persisted = new IndexRootStateStore( options.Storage.DatabasePath ).Read( ).Values.Single( );
            True( persisted.Paused && persisted.PendingEventCount > 0 );
            Equal( 2048L, (await catalog.GetStatsAsync( default )).FileCount );
            var revision = catalog.SearchRevision;
            True( await WaitUntilAsync( ( ) => Task.FromResult( catalog.Publication.CheckpointedFrames > 0 ), TimeSpan.FromSeconds( 6 ) ) );
            catalog.PublicationObserver = null;
            await indexer.ResumeAsync( null, default );
            Equal( revision, catalog.SearchRevision );
            Equal( 2048L, catalog.Publication.Unchanged );

            await indexer.PauseAsync( null, default );
            var path = Path.Combine( moved, "file0.txt" );
            await File.WriteAllTextAsync( path, "beforepublicationmarker" );
            var edited = false;
            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase == "stage-end" && !edited )
                {
                    edited = true;
                    File.WriteAllText( path, "duringpublicationmarker" );
                }
            };
            await indexer.ResumeAsync( null, default );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "duringpublicationmarker" )).Count == 1, TimeSpan.FromSeconds( 5 ) ) );
            Equal( 0, (await SearchAsync( catalog, "beforepublicationmarker" )).Count );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( options.Storage.DatabasePath ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static void LegacyJournalAge( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var database = Path.Combine( sandbox, "catalog.db" );
        try
        {
            Directory.CreateDirectory( sandbox );
            File.WriteAllText( database + ".index-events", $"1|0|{IndexStateEncoding.Encode( "/old.txt" )}|\n" );
            using IncrementalEventJournal journal = new( database );
            True( journal.Initialize( ) );
            True( !journal.IsCorrupted );
            Equal( "/old.txt", journal.ReadPending( ).Single( ).Path );
            True( journal.OldestPendingMilliseconds >= 0 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }
    }
}
