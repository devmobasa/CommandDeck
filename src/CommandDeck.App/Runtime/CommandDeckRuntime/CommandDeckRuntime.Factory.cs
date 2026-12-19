namespace CommandDeck;

public sealed partial class CommandDeckRuntime
{
    private static class RuntimeFactory
    {
        private const string EffectJournalDirectory = "effect-journal";
        private const string ClipboardCopyResultId = ResultIdPrefixes.Clipboard + "copy";

        public static async ValueTask<CommandDeckRuntime> CreateAsync( string? configPath, bool includeClipboardHistory,
            RuntimeConstructionOptions constructionOptions, CancellationToken cancellationToken )
        {
            RuntimeResources resources = new( );
            var startup = constructionOptions.Startup;

            try
            {
                var options = await ConfigurationLoader
                    .LoadAsync( configPath, cancellationToken )
                    .ConfigureAwait( false );

                startup?.Mark( StartupStages.Configuration );
                var executable = Environment.ProcessPath;
                if ( executable is null )
                {
                    throw new InvalidOperationException( "Cannot locate the CommandDeck executable." );
                }

                string[] executablePrefix;
                if ( Path.GetFileNameWithoutExtension( executable ) == DotnetHost.ExecutableName )
                {
                    var commandLine = Environment.GetCommandLineArgs( );
                    executablePrefix = [commandLine[0]];
                }
                else
                {
                    executablePrefix = [];
                }

                SqliteCatalog catalog = new( options.Storage, privacy: options.Privacy, searchOptions: options.Search );

                resources.Own( catalog );

                await catalog
                    .InitializeAsync( cancellationToken )
                    .ConfigureAwait( false );

                await catalog
                    .ConfigureQuicklinksAsync( options.Quicklinks, cancellationToken )
                    .ConfigureAwait( false );

                startup?.Mark( StartupStages.Catalog );

                var extensions = await ExtensionPackageRegistry
                    .OpenAsync( catalog, new ExtensionArtifactStore( PathExpansion.Expand( options.Storage.DatabasePath ) + ".extensions" ), cancellationToken )
                    .ConfigureAwait( false );

                resources.OwnDisposable( extensions );
                catalog.Contributions = extensions;

                // Settings choices about history apply before the first search,
                // including in a CLI process that never searches.
                var historyVersion = catalog.History.Version;

                catalog.History.ApplyRead( await catalog
                    .LauncherPreferences.GetPreferencesAsync( cancellationToken )
                    .ConfigureAwait( false ), historyVersion );

                startup?.Mark( StartupStages.Extensions );

                IExtensionLauncher extensionLauncher = new ExtensionSupervisor( executable, executablePrefix );
                var extensionJournal = new FileRemoteEffectJournal( Path.Combine( extensions.ArtifactRoot, EffectJournalDirectory ) );

                resources.OwnDisposable( extensionJournal );

                var extensionConnections = new ExtensionConnections( extensionJournal, new ExtensionSecretResolver( ) );

                resources.OwnDisposable( extensionConnections );
                var extensionDevelopment = new ExtensionDevelopment( );
                resources.OwnDisposable( extensionDevelopment );

                IndexCoordinator indexer = new( catalog, catalog, options, diagnostic: SearchLogging.LogIndexDiagnostic,
                    rootPreferences: catalog.LauncherPreferences );

                resources.Own( indexer );

                if ( constructionOptions.StartIndexer )
                {
                    await indexer
                        .StartAsync( cancellationToken )
                        .ConfigureAwait( false );
                }

                startup?.Mark( StartupStages.Indexer );

                ClipboardHistoryStore? clipboardStore = null;
                ClipboardCapture? clipboardCapture = null;
                ClipboardHistoryProvider? clipboardProvider = null;
                ClipboardPayloadProjection? clipboardProjections = null;
                ClipboardActionWorker? clipboardActions = null;
                if ( includeClipboardHistory )
                {
                    clipboardStore = new( PathExpansion.Expand( options.Storage.DatabasePath ) + ".clipboard.db", options.ClipboardHistory );

                    resources.OwnDisposable( clipboardStore );
                    clipboardProjections = new( new ClipboardHtmlProjectionService( executable ) );
                    clipboardActions = new( executable, executablePrefix, ClipboardResolverEnvironment.Capture( ) );
                    resources.OwnDisposable( clipboardActions );
                    clipboardCapture = new( clipboardStore, clipboardProjections );
                    resources.Own( clipboardCapture );

                    clipboardProvider = new( clipboardStore, ( ) => clipboardCapture.Status,
                        ( offers, token ) => clipboardCapture.ServeAsync( offers, token ) );
                }

                startup?.Mark( StartupStages.ClipboardStore );

                CommandDeckRuntime? runtime = null;
                var extensionSearch = new ExtensionSearchService( extensions, new ExtensionSearchWorker( extensions, extensionLauncher ) );

                resources.Own( extensionSearch );
                HerdrClient herdr = new( log: AppLog.Warning, notice: AppLog.Info );
                HerdrAppClient herdrApp = new( log: AppLog.Warning, notice: AppLog.Info );
                HeyClient hey = new( );

                // Settings can turn the menu state on or off at run time.
                OmarchyMenuState omarchyState = new( enabled: ( ) => catalog.History.OmarchyMenuState );
                resources.OwnDisposable( omarchyState );

                var rates = resources.Own( new CurrencyRateService( PathExpansion.Expand( options.Storage.DatabasePath ) + ".exchange-rates",
                    options.Search.Calculator.ExchangeRates ) );

                List<ICommandProvider> providers =
                [
                    new CalculatorProvider( options: options.Search.Calculator, inlineEnabled: ( ) => catalog.History.InlineCalculator, rates: rates.GetRates ),
                    new ApplicationSearchProvider( catalog ),
                    new CatalogSearchProvider( catalog, catalog.LauncherPreferences, omarchyState ),
                    new ExtensionCommandProvider( extensions, catalog.LauncherPreferences ),
                    extensionSearch,
                    new HyprlandProvider( catalog ),
                    new HerdrProvider( herdr, herdrApp, cacheLifetime: TimeSpan.FromMilliseconds( 1500 ), unavailableBackoff: TimeSpan.FromSeconds( 8 ) ),
                    new HeyProvider( hey ),
                    new AiCommandProvider( ( ) => runtime?.EffectiveAiOptions ?? options.Ai, ( ) => runtime?.SelectedAnswerBackendId( ) ),
                    new AgentCommandProvider( ( ) => runtime?.AgentRowState( ) ),
                    new FolderBrowserProvider( ),
                    new ScriptCommandProvider( options.ScriptDirectories ),
                    new SnippetProvider( options.Snippets ),
                    new ProjectProvider( options.Projects ),
                    new SystemdUserServiceProvider( ),
                    new TimezoneProvider( ),
                    new WebSearchProvider( options.Search.WebEngines ),
                    new EmojiProvider( ),
                    new DesktopControlsProvider( ),
                    new SettingsProvider( ),
                    new RunCommandProvider( ),
                    new ProcessProvider( ),
                    new OmarchyThemeProvider( )
                ];

                if ( clipboardProvider is not null )
                {
                    providers.Add( clipboardProvider );
                }

                // Omarchy submenus are browsed only where their rows are indexed.
                if ( options.Indexing.IndexOmarchyCommands )
                {
                    providers.Add( new OmarchyMenuProvider( new OmarchyMenuSource( ).LoadAsync, catalog, omarchyState ) );
                }

                SearchCoordinator search = new( providers, options.Search, catalog, catalog.LauncherPreferences, catalog.UsageHistory, privacy: options.Privacy,
                    contributions: extensions, providerDiagnostic: SearchLogging.LogProviderDiagnostic, history: catalog.History );

                // The managed provider document lives beside the effective configuration
                // file; it overrides the JSONC AI section once a management write exists.
                AiProviderSettingsService aiSettings = new( options.Ai, new AiProviderSettingsStore( AiProviderSettingsStore.ResolvePath( configPath ) ) );

                resources.Own( aiSettings );
                FilePreviewService previews = new( options.Indexing, options.Privacy, folders: indexer.FolderRules,
                    databasePath: options.Storage.DatabasePath );

                AiPreflightService preflights = new( aiSettings, previews, catalog.AiPreferences,
                    ( owner, resultId ) => runtime?.ResolveOwnedCachedResult( owner, resultId ) );

                resources.OwnDisposable( preflights );
                AiGenerationCoordinator generations = new( preflights );
                resources.OwnDisposable( generations );

                LinuxActionExecutor actions = new( catalog, clipboardProvider, herdr, new HerdrWindowActivator( herdr ), hey: hey, herdrApp: herdrApp,
                    omarchyState: omarchyState );

                AiOutputService outputs = new( generations, actions,
                    additionalOutputSource: ( owner, generation ) => runtime?.TryGetAgentOutput( owner, generation ) );

                resources.OwnDisposable( outputs );

                runtime = new CommandDeckRuntime( options, catalog, catalog.UsageHistory, indexer, indexer, search,
                    actions, aiSettings, preflights, generations, outputs, previews,
                    catalog.LauncherPreferences, catalog.AiPreferences, resources, constructionOptions, catalog.History );

                runtime._extensions = extensions;
                runtime._extensionSearch = extensionSearch;
                runtime._extensionConnections = extensionConnections;
                runtime._herdr = herdr;
                runtime._keybindings = new KeybindingHints( );
                runtime._exchangeRates = rates;

                runtime._extensionSessions = new ExtensionSessionService( extensions, extensionLauncher, actions, extensionDevelopment, extensionConnections );

                resources.Own( runtime._extensionSessions );

                runtime._extensionManagement = new ExtensionManagementService( extensions, runtime._extensionSessions, extensionConnections,
                    extensionDevelopment, extensionJournal, actions );

                extensions.RegisterRevocation( ExtensionRevocationStage.Search, ( _, _ ) => extensionSearch.RevokeAsync( ) );

                if ( clipboardStore is not null )
                {
                    runtime._clipboardHistory = new( clipboardStore,
                        copyText: ( text, token ) => actions.ExecuteAsync(
                            new SearchResult
                            {
                                Id = ClipboardCopyResultId,
                                Title = AppActionTitles.Copy,
                                Kind = ResultKinds.CustomCommand,
                                SourceId = SourceIds.Clipboard
                            }, new CommandAction
                            {
                                Id = AppActionIds.Copy,
                                Title = AppActionTitles.Copy,
                                Kind = ActionKinds.CopyText,
                                Arguments = new( ) { [ActionArgumentNames.Text] = text }
                            }, "", token ), captureStatus: ( ) => clipboardCapture!.Status, projections: clipboardProjections,
                        serve: ( offers, token ) => clipboardCapture!.ServeAsync( offers, token ),
                        resolveHandlers: ( key, target, token ) => clipboardActions!.ResolveAsync( key, target, token ) );
                }

                runtime._clipboardCapture = clipboardCapture;
                runtime.AttachAgent( catalog, search );
                startup?.Mark( StartupStages.Services );

                return runtime;
            }
            catch ( Exception startupFailure )
            {
                try
                {
                    await resources
                        .DisposeAsync( )
                        .ConfigureAwait( false );
                }
                catch ( Exception cleanupFailure )
                {
                    throw new AggregateException( "Runtime startup and rollback failed.", startupFailure, cleanupFailure );
                }

                throw;
            }
        }
    }
}
