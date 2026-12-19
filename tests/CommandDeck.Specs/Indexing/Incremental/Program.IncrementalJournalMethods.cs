using System.Collections.Concurrent;

namespace CommandDeck.Specs;

public static partial class Program
{
    private static readonly string[] JournalFileSuffixes = [".index-events", ".index-state", ".index-window"];

    // A burst is applied in batches; each checkpoint must not copy the rest of
    // the burst again. Applied lines stay until they are half the file, and a
    // restart skips them because the state records the checkpoint past them.
    private static void IncrementalJournalCompactsOnlyOnceHalfIsApplied( )
    {
        var root = CreateIncrementalSpecRoot( );
        Directory.CreateDirectory( root );
        var database = Path.Combine( root, "catalog.db" );
        var journalPath = database + ".index-events";

        try
        {
            using ( var journal = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( journal.Initialize( ) );

                for ( var index = 0; index < 100; index++ )
                {
                    journal.Append( IncrementalEventKind.Upsert, $"/burst/file-{index}.txt", null );
                }

                journal.Settle( );
                journal.AdvanceCheckpoint( 30, null );
                Equal( 100, File.ReadAllLines( journalPath ).Length );
                Equal( 70L, journal.PendingCount );

                journal.AdvanceCheckpoint( 50, null );
                Equal( 50, File.ReadAllLines( journalPath ).Length );
                Equal( "51", File.ReadAllLines( journalPath )[0].Split( '|' )[0] );

                journal.AdvanceCheckpoint( 60, null );
                Equal( 50, File.ReadAllLines( journalPath ).Length );
            }

            using ( var reopened = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( reopened.Initialize( ) );
                True( !reopened.IsCorrupted );
                var pending = reopened.ReadPending( );
                Equal( 40, pending.Count );
                Equal( 61L, pending[0].Sequence );
                Equal( 100L, reopened.LastSequence );

                reopened.AdvanceCheckpoint( 100, null );
                Equal( 0, File.ReadAllLines( journalPath ).Length );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    private static void IncrementalJournalGroupCommitsBursts( )
    {
        var root = CreateIncrementalSpecRoot( );
        Directory.CreateDirectory( root );
        var database = Path.Combine( root, "catalog.db" );

        try
        {
            var flushes = 0;
            using ( var journal = CreateCountingJournal( database, "boot-a", ( ) => flushes++ ) )
            {
                True( journal.Initialize( ) );
                var initialFlushes = flushes;

                for ( var index = 0; index < 2_000; index++ )
                {
                    journal.Append( IncrementalEventKind.Upsert, $"/burst/file-{index}.txt", null );
                }

                // Only the window marker is durable before the window settles.
                True( flushes - initialFlushes <= 1 );
                journal.Settle( );
                True( flushes - initialFlushes <= 3 );
                journal.Settle( );
                True( flushes - initialFlushes <= 3 );
                journal.Append( IncrementalEventKind.Delete, "/burst/file-0.txt", null );
                journal.Append( IncrementalEventKind.Rename, "/burst/renamed.txt", "/burst/file-1.txt" );
                journal.Settle( );
                True( flushes - initialFlushes <= 6 );
                AssertBurstOrder( journal.ReadPending( ) );
            }

            using ( var reopened = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( reopened.Initialize( ) );
                True( !reopened.IsCorrupted );
                True( !reopened.UnsyncedWindowLost );
                AssertBurstOrder( reopened.ReadPending( ) );
                Equal( 2_002L, reopened.LastSequence );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }

        static void AssertBurstOrder( IReadOnlyList<IncrementalJournalEvent> pending )
        {
            Equal( 2_002, pending.Count );

            for ( var index = 0; index < 2_000; index++ )
            {
                Equal( index + 1L, pending[index].Sequence );
                Equal( $"/burst/file-{index}.txt", pending[index].Path );
            }

            Equal( IncrementalEventKind.Delete, pending[2_000].Kind );
            Equal( IncrementalEventKind.Rename, pending[2_001].Kind );
            Equal( "/burst/file-1.txt", pending[2_001].OldPath );
        }
    }

    // Applying a batch writes the checkpoint and empties the journal without a
    // disk flush. Until the window settles, a reboot must still reconcile; once
    // it has settled, a reboot trusts the checkpoint.
    private static void IncrementalJournalCheckpointStaysInsideOpenWindow( )
    {
        var root = CreateIncrementalSpecRoot( );
        var live = Path.Combine( root, "live" );
        Directory.CreateDirectory( live );
        var database = Path.Combine( live, "catalog.db" );

        try
        {
            var flushes = 0;
            using var journal = CreateCountingJournal( database, "boot-a", ( ) => flushes++ );
            True( journal.Initialize( ) );
            journal.Append( IncrementalEventKind.Upsert, "/window/a.txt", null );
            journal.Append( IncrementalEventKind.Upsert, "/window/b.txt", null );

            var beforeApply = flushes;
            journal.AdvanceCheckpoint( 2, ContentExtractor.ExtractorVersion );
            Equal( beforeApply, flushes );
            Equal( 0L, new FileInfo( database + ".index-events" ).Length );

            var unsettled = CopyJournalFiles( database, Path.Combine( root, "unsettled" ) );
            using ( var rebooted = CreateCountingJournal( unsettled, "boot-b", static ( ) =>
            {
            } ) )
            {
                True( rebooted.Initialize( ) );
                True( rebooted.UnsyncedWindowLost );
            }

            using ( var restarted = CreateCountingJournal( unsettled, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( restarted.Initialize( ) );
                True( !restarted.UnsyncedWindowLost );
                Equal( 0L, restarted.PendingCount );
                Equal( 2L, restarted.LastSequence );
            }

            True( journal.IsSettleDue( 0, long.MaxValue ) );
            journal.Settle( );
            True( flushes - beforeApply <= 4 );
            True( journal.MillisecondsUntilSettle( 0, 0 ) < 0 );

            var settled = CopyJournalFiles( database, Path.Combine( root, "settled" ) );
            using ( var rebooted = CreateCountingJournal( settled, "boot-b", static ( ) =>
            {
            } ) )
            {
                True( rebooted.Initialize( ) );
                True( !rebooted.UnsyncedWindowLost );
                True( !rebooted.IsCorrupted );
                Equal( 0L, rebooted.PendingCount );
                Equal( 2L, rebooted.LastSequence );
                Equal( ContentExtractor.ExtractorVersion, rebooted.ExtractorVersion );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    private static async Task IncrementalEngineFlushesOncePerDebounceWindowAsync( )
    {
        var root = CreateIncrementalSpecRoot( );
        var documents = Path.Combine( root, "documents" );
        Directory.CreateDirectory( documents );
        var database = Path.Combine( root, "catalog.db" );

        try
        {
            var options = CreateIncrementalIndexOptions( database, documents );
            var flushes = 0;
            var applyCalls = 0;
            ConcurrentDictionary<string, byte> applied = new( StringComparer.Ordinal );

            var journal = CreateCountingJournal( database, "boot-a", ( ) => Interlocked.Increment( ref flushes ) );

            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ), ( paths, _ ) =>
            {
                Interlocked.Increment( ref applyCalls );

                foreach ( var request in paths )
                {
                    applied[request.Path] = 0;
                }

                return ValueTask.FromResult( true );
            }, static ( _, _, _ ) => ValueTask.FromResult( true ), journal );

            await engine.StartAsync( CancellationToken.None );

            True( await WaitUntilAsync( ( ) => Task.FromResult( !engine.GetStatus( )
                .ReconciliationRequired ), TimeSpan.FromSeconds( 2 ) ) );

            var flushesBefore = Volatile.Read( ref flushes );
            var appendsBefore = journal.LastSequence;
            var appliesBefore = Volatile.Read( ref applyCalls );
            const int fileCount = 300;
            for ( var index = 0; index < fileCount; index++ )
            {
                await File.WriteAllTextAsync( Path.Combine( documents, $"burst-{index:D3}.txt" ), "burst" );
            }

            True( await WaitUntilAsync( ( ) => Task.FromResult( Enumerable
                                                                    .Range( 0, fileCount )
                                                                    .All( index => applied.ContainsKey( Path.Combine( documents,
                                                                        $"burst-{index:D3}.txt" ) ) ) &&
                                                                engine.GetStatus( )
                                                                    .PendingEventCount ==
                                                                0 ), TimeSpan.FromSeconds( 10 ) ) );

            var windows = Volatile.Read( ref applyCalls ) - appliesBefore;
            var appended = journal.LastSequence - appendsBefore;
            var flushed = Volatile.Read( ref flushes ) - flushesBefore;
            True( appended >= fileCount );
            True( windows < fileCount / 10 );

            // Each window: marker, commit, checkpoint state, and journal rewrite.
            True( flushed <= (4 * windows) + 4 );
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    // A quiet engine settles the window: the catalog is made durable first, then
    // the journal, and only then does the marker close.
    private static async Task IncrementalEngineSettlesWhenQuietAsync( )
    {
        var root = CreateIncrementalSpecRoot( );
        var documents = Path.Combine( root, "documents" );
        Directory.CreateDirectory( documents );
        var database = Path.Combine( root, "catalog.db" );

        try
        {
            var options = CreateIncrementalIndexOptions( database, documents );
            var flushes = 0;
            var syncs = 0;
            string? markerAtSync = null;
            ConcurrentDictionary<string, byte> applied = new( StringComparer.Ordinal );
            var journal = CreateCountingJournal( database, "boot-a", ( ) => Interlocked.Increment( ref flushes ) );

            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ), ( paths, _ ) =>
            {
                foreach ( var request in paths )
                {
                    applied[request.Path] = 0;
                }

                return ValueTask.FromResult( true );
            }, static ( _, _, _ ) => ValueTask.FromResult( true ), journal, syncCatalog: _ =>
            {
                Interlocked.Increment( ref syncs );
                markerAtSync = File.ReadAllText( database + ".index-window" ).Trim( );

                return ValueTask.CompletedTask;
            } )
            {
                SettleIdleMilliseconds = 300
            };

            await engine.StartAsync( CancellationToken.None );
            True( await WaitUntilAsync( ( ) => Task.FromResult( !engine.GetStatus( ).ReconciliationRequired ), TimeSpan.FromSeconds( 2 ) ) );

            const int fileCount = 50;
            for ( var index = 0; index < fileCount; index++ )
            {
                await File.WriteAllTextAsync( Path.Combine( documents, $"quiet-{index:D2}.txt" ), "quiet" );
            }

            True( await WaitUntilAsync( ( ) => Task.FromResult( Enumerable.Range( 0, fileCount )
                .All( index => applied.ContainsKey( Path.Combine( documents, $"quiet-{index:D2}.txt" ) ) ) ), TimeSpan.FromSeconds( 10 ) ) );

            // The window closes by itself once the engine has been quiet.
            // Poll under the journal lock. Opening the marker while it closes can block its exclusive writer.
            True( await WaitUntilAsync( ( ) => Task.FromResult( journal.MillisecondsUntilSettle( 0, 0 ) < 0 ), TimeSpan.FromSeconds( 5 ) ) );
            Equal( "closed", File.ReadAllText( database + ".index-window" ).Trim( ) );
            True( Volatile.Read( ref syncs ) >= 1 );
            True( markerAtSync is not null && markerAtSync.StartsWith( "open|", StringComparison.Ordinal ) );

            // A settled window needs nothing more: no flushes while idle.
            var settledFlushes = Volatile.Read( ref flushes );
            await Task.Delay( 700 );
            Equal( settledFlushes, Volatile.Read( ref flushes ) );
            Equal( 0L, journal.PendingCount );
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    private static async Task LostJournalWindowReconcilesAfterRebootAsync( )
    {
        var root = CreateIncrementalSpecRoot( );
        var documents = Path.Combine( root, "documents" );
        Directory.CreateDirectory( documents );
        var database = Path.Combine( root, "catalog.db" );
        await File.WriteAllTextAsync( Path.Combine( documents, "kept.txt" ), "lost window kept marker" );

        try
        {
            var options = CreateIncrementalIndexOptions( database, documents );
            await using SqliteCatalog catalog = new( options.Storage );
            await catalog.InitializeAsync( CancellationToken.None );

            await using ( var first = new IndexCoordinator( catalog, catalog, options ) )
            {
                await first.StartAsync( CancellationToken.None );
                await first.ReindexAsync( progress: null, CancellationToken.None );
            }

            // The machine lost power with a window open: the file changed, but its
            // event never reached the disk. Only the durable window marker survived.
            await File.WriteAllTextAsync( Path.Combine( documents, "lost.txt" ), "lost window recovered marker" );
            await File.WriteAllTextAsync( database + ".index-window", "open|previous-boot" );

            await using ( var restarted = new IndexCoordinator( catalog, catalog, options ) )
            {
                await restarted.StartAsync( CancellationToken.None );

                True( await WaitForCatalogResultAsync( catalog, "lost window recovered", result => result.Title == "lost.txt", TimeSpan.FromSeconds( 5 ) ) );

                True( await WaitUntilAsync( async ( ) => !(await restarted.GetIncrementalStatusAsync( CancellationToken.None )).ReconciliationRequired,
                    TimeSpan.FromSeconds( 2 ) ) );

                Equal( 1, (await SearchAsync( catalog, "lost window kept" )).Count );
            }

            // The reconcile closed the window, so the next start does not repeat it.
            TrackingSearchCatalog tracking = new( catalog, catalog );
            await using ( var third = new IndexCoordinator( tracking, tracking, options ) )
            {
                await third.StartAsync( CancellationToken.None );
                await Task.Delay( 300 );
                True( !(await third.GetIncrementalStatusAsync( CancellationToken.None )).ReconciliationRequired );
                Equal( 0, tracking.ReplaceAllCount );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    private static IncrementalEventJournal CreateCountingJournal( string database, string bootId, Action flushed ) =>
        new( database, stream =>
        {
            flushed( );
            stream.Flush( flushToDisk: true );
        }, bootId );

    private static string CopyJournalFiles( string database, string directory )
    {
        Directory.CreateDirectory( directory );
        var copy = Path.Combine( directory, Path.GetFileName( database ) );

        foreach ( var suffix in JournalFileSuffixes )
        {
            if ( File.Exists( database + suffix ) )
            {
                File.Copy( database + suffix, copy + suffix );
            }
        }

        return copy;
    }
}
