namespace CommandDeck.Specs;

public static partial class Program
{
    // An upgrade that adds built-in folders rescans only those folders at the
    // next start: their rows leave search without a full reconcile.
    private static async Task AddedBuiltInFoldersRescanAloneAtStartupAsync( )
    {
        var root = CreateIncrementalSpecRoot( );
        var saved = SaveVariables( );

        try
        {
            var home = Directory.CreateDirectory( Path.Combine( root, "home" ) ).FullName;
            ClearLocationVariables( home );
            await WriteMarkerAsync( home, ".codex/skills/.system/tool/SKILL.md", "systemskillsignal" );
            await WriteMarkerAsync( home, ".codex/skills/mine/SKILL.md", "ownskillsignal" );
            await WriteMarkerAsync( home, ".claude.json", "{ \"note\": \"claudestatesignal\" }" );
            await WriteMarkerAsync( home, "notes/plain.txt", "plainnotesignal" );

            var database = Path.Combine( root, "state", "catalog.db" );
            var options = CreateIncrementalIndexOptions( database, home );
            options.Indexing.Roots[0] = new IndexRootOptions { Path = home, IncludeContentInSearch = true, IncludeHidden = true };

            await using SqliteCatalog catalog = new( options.Storage );
            await catalog.InitializeAsync( default );

            // The release before the upgrade had neither built-in.
            await catalog.LauncherPreferences.ReplaceIndexRootsAsync( new IndexRootPreferences
            {
                BuiltInExclusionOverrides =
                [
                    new BuiltInExclusionOverride { Id = BuiltInExclusionIds.ClaudeState, Enabled = false },
                    new BuiltInExclusionOverride { Id = BuiltInExclusionIds.CodexSystemSkills, Enabled = false }
                ]
            }, default );

            await using ( var before = new IndexCoordinator( catalog, catalog, options, rootPreferences: catalog.LauncherPreferences ) )
            {
                await before.StartAsync( default );
                await before.ReindexAsync( null, default );
                True( (await SearchAsync( catalog, "systemskillsignal" )).Count > 0 );
                True( (await SearchAsync( catalog, "claudestatesignal" )).Count > 0 );
            }

            await catalog.LauncherPreferences.ReplaceIndexRootsAsync( new IndexRootPreferences( ), default );

            TrackingSearchCatalog tracking = new( catalog, catalog );
            await using IndexCoordinator after = new( tracking, tracking, options, rootPreferences: catalog.LauncherPreferences );
            await after.StartAsync( default );

            Equal( null, after.Incremental.PolicyRestoreFailure );
            True( after.Incremental.PolicyRestoreAddedFolders >= 2 );
            True( await WaitUntilAsync( async ( ) => (await SearchAsync( catalog, "systemskillsignal" )).Count == 0 &&
                                                     (await SearchAsync( catalog, "claudestatesignal" )).Count == 0, TimeSpan.FromSeconds( 10 ) ) );
            True( (await SearchAsync( catalog, "ownskillsignal" )).Count > 0 );
            True( (await SearchAsync( catalog, "plainnotesignal" )).Count > 0 );
            True( !(await after.GetIncrementalStatusAsync( default )).ReconciliationRequired );
            Equal( 0, tracking.ReplaceAllCount );
        }
        finally
        {
            RestoreVariables( saved );
            DeleteIncrementalSpecRoot( root );
        }
    }

    // Only an exact match of the saved configuration counts: another change
    // made alongside the added built-ins still reconciles.
    private static void SavedPolicyWithOtherChangesStillReconciles( )
    {
        var root = CreateIncrementalSpecRoot( );
        var saved = SaveVariables( );

        try
        {
            var home = Directory.CreateDirectory( Path.Combine( root, "home" ) ).FullName;
            ClearLocationVariables( home );
            Directory.CreateDirectory( Path.Combine( home, "notes" ) );
            var database = Path.Combine( root, "state", "catalog.db" );
            Directory.CreateDirectory( Path.GetDirectoryName( database )! );
            var options = CreateIncrementalIndexOptions( database, home );
            BuiltInExclusionOverride[] off = [new BuiltInExclusionOverride { Id = BuiltInExclusionIds.ClaudeState, Enabled = false }];

            new IndexPolicyStateStore( database ).Write( new IndexExclusionPolicy( options.Indexing, options.Privacy, database,
                folders: ExcludedFolderRules.Create( off, null ) ), force: true );

            ExcludedFolder[] mine = [new ExcludedFolder { Id = "notes", Path = Path.Combine( home, "notes" ) }];
            IndexPolicyStateStore other = new( database );
            True( !other.TryRestoreCurrent( new IndexExclusionPolicy( options.Indexing, options.Privacy, database,
                folders: ExcludedFolderRules.Create( null, mine ) ), allowRescans: true ) );
            Equal( "configuration-changed", other.RestoreFailure );

            IndexPolicyStateStore withoutRescans = new( database );
            True( !withoutRescans.TryRestoreCurrent( new IndexExclusionPolicy( options.Indexing, options.Privacy, database,
                folders: ExcludedFolderRules.Defaults( ) ), allowRescans: false ) );

            IndexPolicyStateStore added = new( database );
            True( added.TryRestoreCurrent( new IndexExclusionPolicy( options.Indexing, options.Privacy, database,
                folders: ExcludedFolderRules.Defaults( ) ), allowRescans: true ) );
            True( added.ChangedScopes.Contains( Path.Combine( home, ".claude.json" ) ) );
        }
        finally
        {
            RestoreVariables( saved );
            DeleteIncrementalSpecRoot( root );
        }
    }
}
