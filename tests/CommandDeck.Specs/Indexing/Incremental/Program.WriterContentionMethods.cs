namespace CommandDeck.Specs;

public static partial class Program
{
    private static async Task PublicationHandoffAsync( bool failMerge )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var storage = new StorageOptions { DatabasePath = Path.Combine( sandbox, "catalog.db" ), BusyTimeoutMilliseconds = 100 };
        using var timeout = new CancellationTokenSource( TimeSpan.FromSeconds( 15 ) );
        var token = timeout.Token;
        TaskCompletionSource writer = new( TaskCreationOptions.RunContinuationsAsynchronously );
        TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
        try
        {
            await using SqliteCatalog catalog = new( storage );
            await using SqliteCatalog foreground = new( storage );
            await catalog.InitializeAsync( token );
            await foreground.InitializeAsync( token );
            var control = new SearchResult { Id = "file:handoff", Kind = ResultKinds.File, Title = "handoff", SourceId = SourceIds.Files, CanCustomize = true };
            await using var connection = await catalog.OpenAsync( token );
            using var command = connection.CreateCommand( );
            if ( failMerge )
            {
                command.CommandText = """
                    CREATE TRIGGER reject_merge BEFORE INSERT ON favorites BEGIN SELECT RAISE(ABORT,'merge failed'); END;
                    """;
                command.ExecuteNonQuery( );
            }

            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase == "generation-writer" )
                {
                    writer.SetResult( );
                    release.Task.Wait( token );
                }
            };
            var publishing = Task.Run( async ( ) => await catalog.ReplaceAllAsync( AsyncEnumerable.Empty<IndexedItem>( ), null, token ), token );
            await writer.Task.WaitAsync( token );
            await foreground.SetAliasAsync( control, "pendingalias", token );
            if ( failMerge )
            {
                var reset = foreground.LauncherPreferences.ResetAsync( token ).AsTask( );
                True( !reset.IsCompleted );
                release.SetResult( );
                await ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>( async ( ) => await publishing );
                await ThrowsAsync<IOException>( async ( ) => await reset.WaitAsync( TimeSpan.FromSeconds( 2 ), token ) );
                command.CommandText = "DROP TRIGGER reject_merge;";
                command.ExecuteNonQuery( );
                catalog.PublicationObserver = null;
                await catalog.ReplaceAllAsync( AsyncEnumerable.Empty<IndexedItem>( ), null, token );
            }
            else
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource( token );
                var preferences = await foreground.GetPreferencesAsync( token );
                var change = new LauncherPreferences { Sources = preferences.Sources, ReduceMotion = !preferences.ReduceMotion };
                var cancelled = foreground.ReplacePreferencesAsync( change, cancel.Token ).AsTask( );
                cancel.Cancel( );
                await ThrowsAsync<OperationCanceledException>( async ( ) => await cancelled );
                var conflict = foreground.SetFilterAliasAsync( "pendingalias", SearchFilterIds.Files, token ).AsTask( );
                var save = foreground.SetFilterAliasAsync( "allowedalias", SearchFilterIds.Files, token ).AsTask( );
                True( !conflict.IsCompleted && !save.IsCompleted );
                release.SetResult( );
                await publishing;
                await ThrowsAsync<InvalidOperationException>( async ( ) => await conflict );
                Equal( "allowedalias", (await save).Single( ).Alias );
                Equal( preferences.ReduceMotion, (await foreground.GetPreferencesAsync( token )).ReduceMotion );
            }

            command.CommandText = "SELECT alias FROM aliases;";
            Equal( "pendingalias", ( string ) command.ExecuteScalar( )! );
            True( !Directory.EnumerateFiles( sandbox, "*.index-personalization-*" ).Any( ) );
        }
        finally
        {
            release.TrySetResult( );
            DeleteIncrementalSpecRoot( sandbox );
        }
    }

    private static async Task SaveDuringPublicationAsync( bool full )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var storage = new StorageOptions { DatabasePath = Path.Combine( sandbox, "catalog.db" ) };
        using var timeout = new CancellationTokenSource( TimeSpan.FromSeconds( 25 ) );
        var token = timeout.Token;
        try
        {
            await using SqliteCatalog catalog = new( storage );
            await catalog.ReplaceAllAsync( Items( 0 ), null, token );
            await using SqliteCatalog foreground = new( storage, privacy: new PrivacyOptions { StoreUsageHistory = true } );
            var control = (await SearchAsync( foreground, "controltomato" )).Single( );
            TaskCompletionSource acquired = new( TaskCreationOptions.RunContinuationsAsynchronously );
            TaskCompletionSource saving = new( TaskCreationOptions.RunContinuationsAsynchronously );
            catalog.PublicationObserver = ( phase, _, _ ) =>
            {
                if ( phase == (full ? "generation-writer" : "delete-search") )
                {
                    acquired.TrySetResult( );
                    saving.Task.Wait( token );
                }
            };
            var publishing = Task.Run( async ( ) =>
            {
                if ( full )
                {
                    await catalog.ReplaceAllAsync( Items( 320 ), null, token );
                }
                else
                {
                    await (( IStagedPathChangeStore ) catalog).ReplacePathsAsync(
                        [new StagedPathChange( "/library", true, Items( 320 ), ScanDirectory: true, Background: true, Recovery: true )], token );
                }
            }, token );

            try
            {
                await acquired.Task.WaitAsync( token );
                var started = Environment.TickCount64;
                saving.SetResult( );
                True( (await foreground.SetFavoriteAsync( control, true, token )).IsFavorite );
                True( Environment.TickCount64 - started < 500 );
                await foreground.SetAliasAsync( control, "tomatoone", token );
                True( (await SearchAsync( foreground, "controltomato" )).Single( ).Aliases.Contains( "tomatoone" ) );
                True( !(await foreground.SetFavoriteAsync( control, false, token )).IsFavorite );
                True( (await foreground.SetFavoriteAsync( control, true, token )).IsFavorite );
                await foreground.SetAliasAsync( control, "tomatotwo", token );
                await foreground.UsageHistory.RecordInvocationAsync( control.Id, "open", null, token );
                await foreground.UsageHistory.RecordInvocationAsync( control.Id, "open", null, token );
                await ThrowsAsync<OperationCanceledException>( async ( ) =>
                    await foreground.SetFavoriteAsync( control, false, new CancellationToken( true ) ) );
                Equal( 1L, (await foreground.GetStatsAsync( token )).FileCount );
            }
            finally
            {
                saving.TrySetResult( );
                await publishing;
            }

            True( catalog.Publication.WriterHeldMilliseconds > 500 );
            True( catalog.Publication.WriterPacingMilliseconds > 0 );
            if ( full )
            {
                True( catalog.Publication.GenerationCheckpointBytes > 0 && catalog.Publication.GenerationWalPages > 0 );
                True( catalog.Publication.GenerationStageBytes >= 320 * 65536 );
            }

            await using SqliteCatalog reopened = new( storage );
            var saved = (await SearchAsync( reopened, "controltomato" )).Single( );
            True( saved.IsFavorite );
            Equal( "tomatotwo", saved.Aliases.Single( ) );
            Equal( 321L, (await reopened.GetStatsAsync( token )).FileCount );
            Equal( 0L, await CountUnlinkedCatalogRowsAsync( storage.DatabasePath ) );
            await using var connection = await reopened.OpenAsync( token );
            using var command = connection.CreateCommand( );
            command.CommandText = "SELECT use_count FROM usage WHERE stable_id=$id;";
            command.Parameters.AddWithValue( "$id", control.Id );
            Equal( 2L, ( long ) command.ExecuteScalar( )! );
            True( !Directory.EnumerateFiles( sandbox, "*.index-personalization-*" ).Any( ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        static async IAsyncEnumerable<IndexedItem> Items( int count )
        {
            var body = new string( 'z', 65536 );
            for ( var i = 0; i <= count; i++ )
            {
                var file = i == 0 ? "/library/controltomato.txt" : $"/library/item{i}.txt";
                yield return new IndexedItem
                {
                    StableId = StableId.Create( ResultKinds.File, file ),
                    Kind = ResultKinds.File,
                    Title = Path.GetFileName( file ),
                    Path = file,
                    ProviderId = ProviderIds.Files,
                    SourceId = SourceIds.Files,
                    Body = i == 0 ? "bookmark target" : body
                };
            }

            await Task.CompletedTask;
        }
    }
}
