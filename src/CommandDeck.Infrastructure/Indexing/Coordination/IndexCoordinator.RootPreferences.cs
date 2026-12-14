namespace CommandDeck;

public sealed partial class IndexCoordinator
{
    private const string ConfigurationOrigin = "configuration";
    private const string AddedOrigin = "added";

    private readonly List<IndexRootOptions> _configuredRoots;
    private readonly ILauncherPreferenceStore? _rootPreferences;
    private volatile bool _rootPreferencesLoaded;

    private async ValueTask EnsureRootPreferencesAsync( CancellationToken cancellationToken )
    {
        if ( _rootPreferencesLoaded )
        {
            cancellationToken.ThrowIfCancellationRequested( );

            return;
        }

        await _indexLock
            .WaitAsync( cancellationToken )
            .ConfigureAwait( false );

        try
        {
            if ( _rootPreferencesLoaded )
            {
                return;
            }

            var preferences = await LoadRootPreferencesAsync( cancellationToken )
                .ConfigureAwait( false );

            ApplyRootPreferences( preferences );

            if ( _rootPreferences is not null )
            {
                _reindexPending = await _catalog
                    .RequiresReindexAsync( cancellationToken )
                    .ConfigureAwait( false );

                if ( _reindexPending )
                {
                    _incremental.PauseUntilFullScan( ReindexRequiredReason );
                }
            }

            _rootPreferencesLoaded = true;
        }
        finally
        {
            _indexLock.Release( );
        }
    }

    private IEnumerable<(IndexRootOptions Options, string Source, bool Enabled)> DescribeRoots( IndexRootPreferences preferences )
    {
        var disabled = preferences.DisabledConfiguredPaths.ToHashSet( StringComparer.Ordinal );

        return _configuredRoots
            .Select( root => (root, ConfigurationOrigin, !disabled.Contains( IndexRootPaths.Normalize( root.Path ) )) )
            .Concat( preferences.Added.Select( static root => (root.Options, AddedOrigin, true) ) )
            .GroupBy( static root => IndexRootPaths.Normalize( root.Item1.Path ), StringComparer.Ordinal )
            .Select( static group => group.FirstOrDefault( static root => root.Item3, group.First( ) ) );
    }

    // The indexer, previews and the watchers take the same policy. Watcher
    // state is written last, so a failed write cannot leave the indexer or
    // previews on the rules the committed preferences replaced.
    private void ApplyRootPreferences( IndexRootPreferences preferences, ExcludedFolderRules? prepared = null )
    {
        _options.Indexing.Roots = DescribeRoots( preferences )
            .Where( static root => root.Enabled )
            .Select( static root => root.Options with { Path = IndexRootPaths.Normalize( root.Options.Path ) } )
            .ToList( );

        var folders = prepared ?? CreateFolderRules( preferences );
        var indexing = _options.Indexing with { Roots = [.. _options.Indexing.Roots] };
        var files = new FileIndexSource( indexing, _options.Privacy, _options.Storage.DatabasePath, folders );
        var previous = _files;
        _files = files;
        _folderRules.Publish( folders );
        previous.Dispose( );
        _incremental.ReplaceRoots( files.Exclusions );
    }

    // The committed purge already matches the new folders. A failure here
    // falls back to a full scan, which the caller then starts.
    // Reads the current policy inputs into the new source before the commit.
    // Null when the change needs a full scan.
    private PreparedExclusions? PrepareExcludedFolders( ExcludedFolderRules folders, IReadOnlyList<string> changed, CancellationToken cancellationToken )
    {
        var indexing = _options.Indexing with { Roots = [.. _options.Indexing.Roots] };
        var files = new FileIndexSource( indexing, _options.Privacy, _options.Storage.DatabasePath, folders );
        PreparedExclusions? prepared = null;

        try
        {
            var change = _incremental.PrepareExcludedFolders( files.Exclusions, changed, cancellationToken );
            prepared = change is null ? null : new PreparedExclusions( files, folders, changed, change );
            if ( prepared is null )
            {
                ReportDiagnostic( "event=index.exclusions.applied mode=full reason=policy-inputs" );
            }
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
        {
            ReportDiagnostic( $"event=index.exclusions.applied mode=full error_type={exception.GetType( ).Name}", IndexDiagnosticSeverity.Warning );
        }
        finally
        {
            if ( prepared is null )
            {
                files.Dispose( );
            }
        }

        return prepared;
    }

    private sealed record PreparedExclusions( FileIndexSource Files, ExcludedFolderRules Folders, IReadOnlyList<string> Changed, ExcludedFolderChange Change );

    private async ValueTask<bool> TryApplyExcludedFoldersAsync( PreparedExclusions prepared, CancellationToken cancellationToken )
    {
        var files = prepared.Files;
        var changed = prepared.Changed;
        var previous = _files;
        files.CarryDiagnostics( previous.SnapshotDiagnostics( ), changed );
        _files = files;
        _folderRules.Publish( prepared.Folders );

        try
        {
            _incremental.ApplyExcludedFolders( prepared.Change, _lifetime.Token );
            ReportDiagnostic( $"event=index.exclusions.applied mode=incremental folders={changed.Count}" );
        }
        catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or OperationCanceledException )
        {
            ReportDiagnostic( $"event=index.exclusions.applied mode=full error_type={exception.GetType( ).Name}", IndexDiagnosticSeverity.Warning );
            _incremental.ReplaceRoots( files.Exclusions );

            return false;
        }
        finally
        {
            previous.Dispose( );
        }

        await _catalog
            .ReplaceExclusionDiagnosticsAsync( files.SnapshotDiagnostics( ), cancellationToken )
            .ConfigureAwait( false );

        return true;
    }

    private static ExcludedFolderRules CreateFolderRules( IndexRootPreferences preferences ) =>
        ExcludedFolderRules.Create( preferences.BuiltInExclusionOverrides, preferences.ExcludedFolders );

    public async ValueTask<LauncherPreferences> ResetPreferencesAsync( CancellationToken cancellationToken )
    {
        await EnsureRootPreferencesAsync( cancellationToken )
            .ConfigureAwait( false );

        await _indexLock
            .WaitAsync( cancellationToken )
            .ConfigureAwait( false );

        try
        {
            if ( _rootPreferences is null )
            {
                throw new InvalidOperationException( "Indexed folder preferences are unavailable." );
            }

            await _incremental
                .StartAsync( cancellationToken )
                .ConfigureAwait( false );

            EnsureCatalogMutationOwnership( );

            var before = await _rootPreferences
                .GetIndexRootsAsync( cancellationToken )
                .ConfigureAwait( false );

            if ( !HasIndexPreferences( before ) )
            {
                return await _rootPreferences
                    .ResetAsync( cancellationToken )
                    .ConfigureAwait( false );
            }

            await CommitRootChangeAsync( new IndexRootPreferences( ), reset: true, cancellationToken )
                .ConfigureAwait( false );

            return LauncherPreferences.CreateDefault( );
        }
        finally
        {
            StartBackgroundReindex( );
            _indexLock.Release( );
        }
    }

    private static bool HasIndexPreferences( IndexRootPreferences preferences )
    {
        return preferences.Added.Count > 0 || preferences.DisabledConfiguredPaths.Count > 0 || preferences.ExcludedFolders?.Count > 0
            || preferences.BuiltInExclusionOverrides?.Count > 0;
    }

    public async ValueTask<IndexRootsResult> ManageRootsAsync( string operation, string? path, string? rootId, IndexRootPreferences? import,
        CancellationToken cancellationToken )
    {
        await StartAsync( cancellationToken )
            .ConfigureAwait( false );

        if ( operation != ProtocolOperations.IndexRoots )
        {
            EnsureCatalogMutationOwnership( );
        }

        await _indexLock
            .WaitAsync( cancellationToken )
            .ConfigureAwait( false );

        try
        {
            var preferences = await LoadRootPreferencesAsync( cancellationToken )
                .ConfigureAwait( false );

            if ( operation != ProtocolOperations.IndexRoots )
            {
                if ( _rootPreferences is null )
                {
                    throw new InvalidOperationException( "Indexed folder preferences are unavailable." );
                }

                preferences = ChangeRoots( preferences, operation, path, rootId, import );

                await CommitRootChangeAsync( preferences, reset: false, cancellationToken )
                    .ConfigureAwait( false );
            }

            var status = _incremental.GetStatus( );

            return CreateRootPreferencesResult( preferences, status );
        }
        finally
        {
            StartBackgroundReindex( );
            _indexLock.Release( );
        }
    }

    private IndexRootPreferences ChangeRoots( IndexRootPreferences preferences, string operation, string? path, string? rootId, IndexRootPreferences? import )
    {
        if ( operation == ProtocolOperations.IndexRootsImport )
        {
            if ( import is null )
            {
                throw new InvalidOperationException( "Indexed folder preferences are required." );
            }

            import.Validate( );

            foreach ( var root in import.Added )
            {
                ValidateAddedRoot( root.Options );
            }

            // A backup without exclusion lists keeps the current ones.
            var merged = new IndexRootPreferences
            {
                Added = import
                    .Added.Select( static root => new AddedIndexRoot
                    {
                        CreatedAt = root.CreatedAt,
                        Options = root.Options with { Path = IndexRootPaths.Normalize( root.Options.Path ) }
                    } )
                    .ToList( ),
                DisabledConfiguredPaths = import
                    .DisabledConfiguredPaths.Select( IndexRootPaths.Normalize )
                    .Distinct( StringComparer.Ordinal )
                    .ToList( ),
                ExcludedFolders = NormalizeImportedFolders( import.ExcludedFolders ?? preferences.ExcludedFolders ),
                BuiltInExclusionOverrides = [.. import.BuiltInExclusionOverrides ?? preferences.BuiltInExclusionOverrides ?? []]
            };

            merged.Validate( );

            return merged;
        }

        if ( operation == ProtocolOperations.IndexAdd )
        {
            var options = new IndexRootOptions { Path = path ?? "" };
            ValidateAddedRoot( options );
            options = options with { Path = IndexRootPaths.Normalize( options.Path ) };
            var normalized = IndexRootPaths.Normalize( options.Path );
            if ( DescribeRoots( preferences )
                .Any( root => IndexRootPaths.Normalize( root.Options.Path ) == normalized ) )
            {
                throw new InvalidOperationException( "Folder is already listed. Enable its configuration row if disabled." );
            }

            preferences.Added.Add( new AddedIndexRoot { Options = options, CreatedAt = _timeProvider.GetUtcNow( ) } );

            return preferences;
        }

        var selected = FindRootDescription( preferences, rootId );
        if ( selected.Options is null )
        {
            throw new InvalidOperationException( $"Unknown index root '{rootId}'." );
        }

        var selectedPath = IndexRootPaths.Normalize( selected.Options.Path );

        switch ( operation )
        {
            case ProtocolOperations.IndexRemove when selected.Source == AddedOrigin:
                preferences.Added.RemoveAll( root => IndexRootPaths.Normalize( root.Options.Path ) == selectedPath );

                break;
            case ProtocolOperations.IndexDisable when selected.Source == ConfigurationOrigin:
                if ( !preferences.DisabledConfiguredPaths.Contains( selectedPath, StringComparer.Ordinal ) )
                {
                    preferences.DisabledConfiguredPaths.Add( selectedPath );
                }

                break;
            case ProtocolOperations.IndexEnable when selected.Source == ConfigurationOrigin:
                preferences.DisabledConfiguredPaths.RemoveAll( value => value == selectedPath );

                break;
            default:
                throw new InvalidOperationException( "Remove added folders; disable or enable configuration folders." );
        }

        return preferences;
    }

    // A folder inside an excluded folder is still admissible; its issue says why
    // it shows no results, and removing the exclusion brings it back.
    private void ValidateAddedRoot( IndexRootOptions options )
    {
        ConfigurationValidator.ValidateIndexRoot( options );
        var issue = RootIssue( options, out var reason );
        if ( issue is not null && reason != IndexExclusionReasons.ExcludedFolder )
        {
            throw new InvalidOperationException( issue );
        }
    }

    private string? RootIssue( IndexRootOptions options ) => RootIssue( options, out _ );

    private string? RootIssue( IndexRootOptions options, out string? reason )
    {
        reason = null;

        if ( !Directory.Exists( IndexRootPaths.Normalize( options.Path ) ) )
        {
            return "Folder does not exist.";
        }

        if ( !CanonicalPathBoundary.TryCreate( options.Path, out var boundary ) || boundary is null )
        {
            return "Configured root could not be resolved.";
        }

        _files.Exclusions.EnterRoot( boundary, options, out var exclusion );
        reason = exclusion?.Reason;

        if ( exclusion?.Reason == IndexExclusionReasons.ExcludedFolder )
        {
            return $"Inside excluded folder {exclusion.Rule}.";
        }

        return exclusion is null ? null : $"Index root is excluded: {exclusion.Reason}.";
    }

    private async ValueTask<IndexRootPreferences> LoadRootPreferencesAsync( CancellationToken cancellationToken )
    {
        if ( _rootPreferences is null )
        {
            return new IndexRootPreferences( );
        }

        return await _rootPreferences
            .GetIndexRootsAsync( cancellationToken )
            .ConfigureAwait( false );
    }

    private (IndexRootOptions Options, string Source, bool Enabled) FindRootDescription( IndexRootPreferences preferences, string? rootId )
    {
        return DescribeRoots( preferences )
            .SingleOrDefault( root => StableId.Create( IndexingConstants.IndexRootIdKind, IndexRootPaths.Normalize( root.Options.Path ) ) == rootId );
    }

    private IndexRootsResult CreateRootPreferencesResult( IndexRootPreferences preferences, IncrementalIndexStatus status )
    {
        return new IndexRootsResult
        {
            ReindexPending = _reindexPending,
            Progress = _reindexProgress,
            ReindexError = _reindexError,
            Roots = BuildManagedRoots( preferences, status ),
            Exclusions = BuildManagedExclusions( preferences )
        };
    }

    private List<ManagedIndexRoot> BuildManagedRoots( IndexRootPreferences preferences, IncrementalIndexStatus status )
    {
        return DescribeRoots( preferences )
            .Select( root => CreateManagedRoot( root, status ) )
            .ToList( );
    }

    private ManagedIndexRoot CreateManagedRoot( (IndexRootOptions Options, string Source, bool Enabled) root, IncrementalIndexStatus status )
    {
        var normalized = IndexRootPaths.Normalize( root.Options.Path );
        var id = StableId.Create( IndexingConstants.IndexRootIdKind, normalized );
        var runtime = status.Roots.SingleOrDefault( value => value.Id == id );
        var issue = root.Enabled ? RootIssue( root.Options ) ?? runtime?.LastError : null;

        return new ManagedIndexRoot
        {
            Id = id,
            Path = normalized,
            Source = root.Source,
            Enabled = root.Enabled,
            Issue = issue,
            Runtime = runtime,
            Status = GetManagedRootStatus( root.Enabled, issue, runtime )
        };
    }

    private string GetManagedRootStatus( bool enabled, string? issue, IndexRootStatus? runtime )
    {
        if ( !enabled )
        {
            return "Disabled";
        }

        if ( issue is not null )
        {
            return "Needs attention";
        }

        var background = BackgroundReindexStatus( );
        if ( background is not null )
        {
            return background;
        }

        if ( runtime?.Paused == true )
        {
            return "Paused";
        }

        return runtime?.Watched == true ? "Watching" : "Indexed";
    }
}
