namespace CommandDeck.Specs;

public static partial class Program
{
    // A folder whose status is unchanged restores from its saved marker names; a
    // marker added while stopped changes the folder's status and is noticed.
    private static async Task PolicySnapshotRestoresFoldersByStatusAsync( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "root" );
        var project = Path.Combine( root, "project" );
        Directory.CreateDirectory( Path.Combine( project, "src" ) );
        await File.WriteAllTextAsync( Path.Combine( project, "src", "a.txt" ), "a" );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        var state = options.Storage.DatabasePath + ".index-policy";

        try
        {
            IndexExclusionPolicy policy = new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
            True( policy.ShouldObserve( Path.Combine( project, "src", "a.txt" ) ) );
            IndexPolicyStateStore store = new( options.Storage.DatabasePath );
            store.Write( policy );

            True( File.ReadLines( state ).Any( static line => line.StartsWith( "D|", StringComparison.Ordinal ) ) );
            True( new IndexPolicyStateStore( options.Storage.DatabasePath ).TryRestoreCurrent( Fresh( ) ) );

            await File.WriteAllTextAsync( Path.Combine( project, "package.json" ), "{}" );
            True( !new IndexPolicyStateStore( options.Storage.DatabasePath ).TryRestoreCurrent( Fresh( ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        IndexExclusionPolicy Fresh( ) => new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
    }

    // A rewrite soon after the last one is deferred behind a durable marker that
    // makes the next start reconcile; a flush writes the snapshot and drops it.
    private static void PolicySnapshotRewritesAreThrottledBehindAStaleMarker( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "root" );
        Directory.CreateDirectory( Path.Combine( root, "first" ) );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        var stale = options.Storage.DatabasePath + ".index-policy-stale";

        try
        {
            IndexExclusionPolicy policy = new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
            True( policy.ShouldObserve( Path.Combine( root, "first" ) ) );
            IndexPolicyStateStore store = new( options.Storage.DatabasePath );
            store.Write( policy );
            True( !IsPolicyMarkedStale( stale ) );

            Directory.CreateDirectory( Path.Combine( root, "second", "deeper" ) );
            True( policy.ShouldObserve( Path.Combine( root, "second", "deeper" ) ) );
            store.Write( policy );

            True( IsPolicyMarkedStale( stale ) );
            True( !new IndexPolicyStateStore( options.Storage.DatabasePath ).TryRestoreCurrent( Fresh( ) ) );

            store.Flush( policy );
            True( !IsPolicyMarkedStale( stale ) );
            True( new IndexPolicyStateStore( options.Storage.DatabasePath ).TryRestoreCurrent( Fresh( ) ) );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        IndexExclusionPolicy Fresh( ) => new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
    }

    // The marker is rewritten in place; only its "clean" record means current.
    // An empty file, as older versions wrote it, still means stale.
    private static void PolicyStaleMarkerIsRewrittenInPlace( )
    {
        var sandbox = CreateIncrementalSpecRoot( );
        var root = Path.Combine( sandbox, "root" );
        Directory.CreateDirectory( Path.Combine( root, "first" ) );
        var options = DeveloperIndexOptions( Path.Combine( sandbox, "catalog.db" ), root );
        var stale = options.Storage.DatabasePath + ".index-policy-stale";

        try
        {
            IndexExclusionPolicy policy = new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
            True( policy.ShouldObserve( Path.Combine( root, "first" ) ) );
            IndexPolicyStateStore store = new( options.Storage.DatabasePath );
            store.Write( policy );
            Directory.CreateDirectory( Path.Combine( root, "second" ) );
            True( policy.ShouldObserve( Path.Combine( root, "second" ) ) );
            store.Write( policy );
            True( IsPolicyMarkedStale( stale ) );

            store.Flush( policy );
            True( File.Exists( stale ) );
            Equal( "clean", File.ReadAllText( stale ) );
            True( new IndexPolicyStateStore( options.Storage.DatabasePath ).TryRestoreCurrent( Fresh( ) ) );

            File.WriteAllText( stale, "" );
            IndexPolicyStateStore legacy = new( options.Storage.DatabasePath );
            True( !legacy.TryRestoreCurrent( Fresh( ) ) );
            Equal( "stale", legacy.RestoreFailure );
        }
        finally
        {
            DeleteIncrementalSpecRoot( sandbox );
        }

        IndexExclusionPolicy Fresh( ) => new( options.Indexing, options.Privacy, options.Storage.DatabasePath );
    }

    private static bool IsPolicyMarkedStale( string marker ) => File.Exists( marker ) && File.ReadAllText( marker ).Trim( ) != "clean";

    private static void ChurningHomeFoldersAreExcludedByDefault( )
    {
        var home = "/home/someone";

        Equal( Base( "XDG_STATE_HOME", "/home/someone/.local/state" ), Resolve( BuiltInExclusionIds.StateHome ) );
        Equal( "/home/someone/.npm/_logs", Resolve( BuiltInExclusionIds.NpmLogs ) );
        Equal( "/home/someone/.nv/ComputeCache", Resolve( BuiltInExclusionIds.NvidiaCaches ) );
        True( BuiltInExclusions.ResolveAll( BuiltInExclusions.Find( BuiltInExclusionIds.NvidiaCaches )!, home ).Contains( "/home/someone/.nv/GLCache" ) );

        var config = Base( "XDG_CONFIG_HOME", "/home/someone/.config" );
        Equal( config + "/Code/logs", Resolve( BuiltInExclusionIds.VscodeLogs ) );
        var logs = BuiltInExclusions.ResolveAll( BuiltInExclusions.Find( BuiltInExclusionIds.VscodeLogs )!, home );
        True( logs.Contains( config + "/Code - OSS/logs" ) );
        True( logs.Contains( config + "/VSCodium/logs" ) );
        True( logs.Contains( config + "/Code - Insiders/logs" ) );
        True( logs.Contains( config + "/Cursor/logs" ) );
        True( logs.Contains( "/home/someone/.var/app/com.visualstudio.code/config/Code/logs" ) );

        Equal( "/home/someone/.gemini", Resolve( BuiltInExclusionIds.GeminiData ) );
        var data = Base( "XDG_DATA_HOME", "/home/someone/.local/share" );
        Equal( data + "/superwhisper/recordings", Resolve( BuiltInExclusionIds.SuperwhisperRecordings ) );
        True( BuiltInExclusions
            .ResolveAll( BuiltInExclusions.Find( BuiltInExclusionIds.SteamCaches )!, home )
            .Contains( data + "/Steam/config/htmlcache" ) );

        foreach ( var id in new[] { BuiltInExclusionIds.StateHome, BuiltInExclusionIds.NpmLogs, BuiltInExclusionIds.GeminiData,
                     BuiltInExclusionIds.SuperwhisperRecordings, BuiltInExclusionIds.NvidiaCaches, BuiltInExclusionIds.VscodeLogs } )
        {
            True( BuiltInExclusions.Find( id )!.EnabledByDefault );
        }

        string? Resolve( string id ) => BuiltInExclusions.Resolve( BuiltInExclusions.Find( id )!, home );

        // The spec runner points the XDG folders at its own sandbox.
        static string Base( string variable, string fallback ) =>
            Environment.GetEnvironmentVariable( variable ) is { Length: > 0 } value && Path.IsPathFullyQualified( value ) ? value : fallback;
    }

    // Plain names and simple stars match without a regex, the same way Git does.
    private static void GitIgnoreLiteralRulesMatchLikeGit( )
    {
        var exact = GitIgnorePattern.Parse( "bin", 1 )!;
        True( exact.Matches( "bin", directory: true ) );
        True( exact.Matches( "src/bin", directory: true ) );
        True( !exact.Matches( "binary", directory: false ) );

        var suffix = GitIgnorePattern.Parse( "*.log", 1 )!;
        True( suffix.Matches( "logs/a.log", directory: false ) );
        True( suffix.Matches( ".log", directory: false ) );
        True( !suffix.Matches( "a.log.txt", directory: false ) );

        var anchored = GitIgnorePattern.Parse( "/*.log", 1 )!;
        True( anchored.Matches( "a.log", directory: false ) );
        True( !anchored.Matches( "sub/a.log", directory: false ) );

        var prefix = GitIgnorePattern.Parse( "build*/", 1 )!;
        True( prefix.Matches( "buildout", directory: true ) );
        True( !prefix.Matches( "buildout", directory: false ) );
    }
}
