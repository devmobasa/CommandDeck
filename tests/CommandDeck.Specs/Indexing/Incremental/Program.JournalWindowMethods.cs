namespace CommandDeck.Specs;

public static partial class Program
{
    private static void IncrementalJournalWindowRecoversAfterCrashOrReboot( )
    {
        var root = CreateIncrementalSpecRoot( );
        var live = Path.Combine( root, "live" );
        Directory.CreateDirectory( live );
        var database = Path.Combine( live, "catalog.db" );

        try
        {
            using var running = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } );
            True( running.Initialize( ) );
            running.Append( IncrementalEventKind.Upsert, "/window/a.txt", null );
            running.Append( IncrementalEventKind.Upsert, "/window/b.txt", null );
            running.Append( IncrementalEventKind.Delete, "/window/c.txt", null );

            // A process crash keeps written pages: the same boot replays every event.
            var afterProcessCrash = CopyJournalFiles( database, Path.Combine( root, "process-crash" ) );
            using ( var restarted = CreateCountingJournal( afterProcessCrash, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( restarted.Initialize( ) );
                True( !restarted.IsCorrupted );
                True( !restarted.UnsyncedWindowLost );
                Equal( 3, restarted.ReadPending( ).Count );

                // The catalog commits of the stopped process are in the page cache
                // too: the window stays open until the owner has made them durable.
                True( restarted.IsSettleDue( 0, long.MaxValue ) );
                var beforeSettle = CopyJournalFiles( afterProcessCrash, Path.Combine( root, "process-crash-reboot" ) );
                using ( var rebooted = CreateCountingJournal( beforeSettle, "boot-c", static ( ) =>
                {
                } ) )
                {
                    True( rebooted.Initialize( ) );
                    True( rebooted.UnsyncedWindowLost );
                }

                True( restarted.Settle( restarted.CheckpointVersion ) );
                True( restarted.MillisecondsUntilSettle( 0, 0 ) < 0 );
            }

            using ( var again = CreateCountingJournal( afterProcessCrash, "boot-b", static ( ) =>
            {
            } ) )
            {
                True( again.Initialize( ) );
                True( !again.UnsyncedWindowLost );
            }

            // An operating-system crash may drop the unflushed window. The next boot
            // cannot trust the journal and keeps that evidence until a reconcile.
            var afterReboot = CopyJournalFiles( database, Path.Combine( root, "reboot" ) );
            using ( var rebooted = CreateCountingJournal( afterReboot, "boot-b", static ( ) =>
            {
            } ) )
            {
                True( rebooted.Initialize( ) );
                True( rebooted.UnsyncedWindowLost );
                rebooted.Append( IncrementalEventKind.Upsert, "/window/d.txt", null );

                // Only the reconcile may settle a window that a lost boot left open.
                rebooted.Settle( );
                var beforeReconcile = CopyJournalFiles( afterReboot, Path.Combine( root, "reboot-again" ) );
                using ( var crashedAgain = CreateCountingJournal( beforeReconcile, "boot-b", static ( ) =>
                {
                } ) )
                {
                    True( crashedAgain.Initialize( ) );
                    True( crashedAgain.UnsyncedWindowLost );
                }

                rebooted.AdvanceCheckpoint( rebooted.LastSequence, ContentExtractor.ExtractorVersion );
                True( !rebooted.UnsyncedWindowLost );

                // The reconcile leaves the window open for this boot until the
                // catalog is durable: a process crash now replays, a reboot reconciles.
                True( rebooted.IsSettleDue( 0, long.MaxValue ) );
                var sameBoot = CopyJournalFiles( afterReboot, Path.Combine( root, "reconciled-process-crash" ) );
                var nextBoot = CopyJournalFiles( afterReboot, Path.Combine( root, "reconciled-reboot" ) );
                using ( var restarted = CreateCountingJournal( sameBoot, "boot-b", static ( ) =>
                {
                } ) )
                {
                    True( restarted.Initialize( ) );
                    True( !restarted.UnsyncedWindowLost );
                }

                using ( var lost = CreateCountingJournal( nextBoot, "boot-c", static ( ) =>
                {
                } ) )
                {
                    True( lost.Initialize( ) );
                    True( lost.UnsyncedWindowLost );
                }
            }

            using ( var reconciled = CreateCountingJournal( afterReboot, "boot-c", static ( ) =>
            {
            } ) )
            {
                True( reconciled.Initialize( ) );
                True( !reconciled.UnsyncedWindowLost );
                Equal( 0L, reconciled.PendingCount );
            }

            // A torn tail still marks the journal corrupt, as before group commit.
            var torn = CopyJournalFiles( database, Path.Combine( root, "torn" ) );
            using ( var events = new FileStream( torn + ".index-events", FileMode.Open, FileAccess.Write ) )
            {
                events.SetLength( events.Length - 3 );
            }

            using ( var tornJournal = CreateCountingJournal( torn, "boot-a", static ( ) =>
            {
            } ) )
            {
                True( tornJournal.Initialize( ) );
                True( tornJournal.IsCorrupted );
            }
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    // The catalog is made durable at the version read before the sync. A batch
    // that commits and writes its checkpoint meanwhile keeps the window open.
    private static void IncrementalJournalSettleRefusesALaterCheckpoint( )
    {
        var root = CreateIncrementalSpecRoot( );
        var live = Path.Combine( root, "live" );
        Directory.CreateDirectory( live );
        var database = Path.Combine( live, "catalog.db" );

        try
        {
            using var journal = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } );
            True( journal.Initialize( ) );

            for ( var index = 0; index < 3; index++ )
            {
                journal.Append( IncrementalEventKind.Upsert, $"/race/file-{index}.txt", null );
            }

            journal.AdvanceCheckpoint( 1, ContentExtractor.ExtractorVersion );
            var synced = journal.CheckpointVersion;
            journal.AdvanceCheckpoint( 2, ContentExtractor.ExtractorVersion );
            True( !journal.Settle( synced ) );
            True( journal.IsSettleDue( 0, long.MaxValue ) );
            True( journal.Settle( journal.CheckpointVersion ) );

            // A stop after the same race keeps the window open for the next boot.
            synced = journal.CheckpointVersion;
            journal.AdvanceCheckpoint( 3, ContentExtractor.ExtractorVersion );
            journal.Dispose( synced );

            var stopped = CopyJournalFiles( database, Path.Combine( root, "stopped" ) );
            using var rebooted = CreateCountingJournal( stopped, "boot-b", static ( ) =>
            {
            } );
            True( rebooted.Initialize( ) );
            True( rebooted.UnsyncedWindowLost );
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }

    // A window left open by a process that stopped on this boot can cover
    // catalog commits that are still in the page cache: the engine syncs the
    // catalog before it closes the window.
    private static async Task IncrementalEngineSyncsTheCatalogForARecoveredWindowAsync( )
    {
        var root = CreateIncrementalSpecRoot( );
        var documents = Path.Combine( root, "documents" );
        Directory.CreateDirectory( documents );
        var database = Path.Combine( root, "catalog.db" );

        try
        {
            await File.WriteAllTextAsync( database + ".index-window", "open|boot-a" );
            var options = CreateIncrementalIndexOptions( database, documents );
            var syncs = 0;
            string? markerAtSync = null;
            var journal = CreateCountingJournal( database, "boot-a", static ( ) =>
            {
            } );

            await using IncrementalIndexEngine engine = new( options, new IndexExclusionPolicy( options.Indexing, options.Privacy, database ),
                static ( _, _ ) => ValueTask.FromResult( true ), static ( _, _, _ ) => ValueTask.FromResult( true ), journal, syncCatalog: _ =>
                {
                    Interlocked.Increment( ref syncs );
                    markerAtSync = File.ReadAllText( database + ".index-window" ).Trim( );

                    return ValueTask.CompletedTask;
                } )
            {
                SettleIdleMilliseconds = 200
            };

            await engine.StartAsync( CancellationToken.None );

            // Poll under the journal lock. Opening the marker while it closes can block its exclusive writer.
            True( await WaitUntilAsync( ( ) => Task.FromResult( journal.MillisecondsUntilSettle( 0, 0 ) < 0 ), TimeSpan.FromSeconds( 5 ) ) );
            Equal( "closed", File.ReadAllText( database + ".index-window" ).Trim( ) );
            True( Volatile.Read( ref syncs ) >= 1 );
            Equal( "open|boot-a", markerAtSync );
        }
        finally
        {
            DeleteIncrementalSpecRoot( root );
        }
    }
}
