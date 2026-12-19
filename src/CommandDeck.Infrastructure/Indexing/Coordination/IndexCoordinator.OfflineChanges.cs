using System.Diagnostics;

namespace CommandDeck;

// Watchers only see changes made while this runtime is alive. On start, the
// journal owner compares each previously scanned root with the size and
// modification time recorded in the catalog and applies only the difference.
public sealed partial class IndexCoordinator
{
    private const int OfflineChangeBatchSize = 256;
    private CancellationTokenSource? _offlineChangesCancellation;
    private Task? _offlineChangesTask;
    private bool _offlineChangesSuperseded;

    private void StartOfflineChangeReconciliation( )
    {
        if ( CannotStartOfflineReconciliation( ) )
        {
            return;
        }

        lock ( _startLock )
        {
            if ( CannotQueueOfflineReconciliation( ) )
            {
                return;
            }

            _offlineChangesCancellation = CancellationTokenSource.CreateLinkedTokenSource( _lifetime.Token );
            var token = _offlineChangesCancellation.Token;

            _offlineChangesTask = Task.Run( ( ) => ReconcileOfflineChangesAsync( token ), CancellationToken.None );
        }
    }

    // A full scan observes every offline change, so it replaces this pass.
    private void SupersedeOfflineChangeReconciliation( )
    {
        lock ( _startLock )
        {
            _offlineChangesSuperseded = true;
            _offlineChangesCancellation?.Cancel( );
        }
    }

    // Runs off the startup path. A failed pass reports a warning and marks its
    // root as overflowed so the incremental engine reconciles that root.
    private async Task ReconcileOfflineChangesAsync( CancellationToken cancellationToken )
    {
        var locked = false;

        try
        {
            await _indexLock
                .WaitAsync( cancellationToken )
                .ConfigureAwait( false );

            locked = true;

            if ( NeedsPolicyReconciliationFirst( ) )
            {
                return;
            }

            var elapsed = Stopwatch.StartNew( );
            long changed = 0;
            var roots = GetOfflineReconciliationRoots( );
            foreach ( var root in roots )
            {
                try
                {
                    changed += await ReconcileOfflineRootAsync( root, cancellationToken )
                        .ConfigureAwait( false );
                }
                catch ( Exception exception ) when ( !cancellationToken.IsCancellationRequested )
                {
                    ReportDiagnostic( $"event=index.offline_changes.root_failed error_type={exception.GetType( ).Name}", IndexDiagnosticSeverity.Warning );

                    _incremental.ReportWatcherOverflow( root );
                }
            }

            elapsed.Stop( );

            ReportDiagnostic( $"event=index.offline_changes.complete roots={roots.Length} changed={changed} " +
                              $"duration_ms={( long ) elapsed.Elapsed.TotalMilliseconds}" );

            ReturnUnusedMemory( );
        }
        catch ( OperationCanceledException ) when ( cancellationToken.IsCancellationRequested )
        {
        }
        catch ( Exception exception )
        {
            ReportDiagnostic( $"event=index.offline_changes.failed error_type={exception.GetType( ).Name}", IndexDiagnosticSeverity.Warning );
        }
        finally
        {
            if ( locked )
            {
                _indexLock.Release( );
            }
        }
    }

    private async ValueTask<long> ReconcileOfflineRootAsync( string root, CancellationToken cancellationToken )
    {
        // Catalog rows use canonical paths, which differ from a symlinked root.
        if ( !_files.TryResolveChangePath( root, out var canonicalRoot ) )
        {
            return 0;
        }

        // Consume entries as we visit them. Only the remaining paths need a deletion check.
        var namesOnly = IndexesNamesOnly( root );
        var indexed = await _catalog
            .GetIndexedFileStatesAsync( canonicalRoot, namesOnly, cancellationToken )
            .ConfigureAwait( false );

        List<IndexedPathChange> changes = [];
        long changed = 0;

        foreach ( var path in _files.EnumerateDirectoryFiles( root, cancellationToken ) )
        {
            if ( indexed.TryGetValue( path, out var state ) && (state is null || MatchesDisk( state )) )
            {
                indexed.Remove( path );

                continue;
            }

            var items = await _files
                .IndexPathAsync( path, cancellationToken )
                .ConfigureAwait( false );

            if ( !_files.TryResolveChangePath( path, out var canonicalPath ) )
            {
                continue;
            }

            var existed = indexed.Remove( canonicalPath );
            if ( !existed && items.Count == 0 )
            {
                continue;
            }

            changes.Add( new IndexedPathChange { Path = canonicalPath, Items = items } );

            changed += await FlushOfflineChangesAsync( changes, OfflineChangeBatchSize, cancellationToken )
                .ConfigureAwait( false );
        }

        var nestedRootPrefixes = GetNestedCanonicalRootPrefixes( canonicalRoot );

        foreach ( var path in indexed.Keys )
        {
            if ( IsUnderAnyPrefix( path, nestedRootPrefixes ) || !IndexPathProbe.Missing( path ) )
            {
                continue;
            }

            changes.Add( new IndexedPathChange { Path = path, RemoveDescendants = true } );

            changed += await FlushOfflineChangesAsync( changes, OfflineChangeBatchSize, cancellationToken )
                .ConfigureAwait( false );
        }

        return changed +
               await FlushOfflineChangesAsync( changes, 1, cancellationToken )
                   .ConfigureAwait( false );
    }

    private async ValueTask<int> FlushOfflineChangesAsync( List<IndexedPathChange> changes, int threshold, CancellationToken cancellationToken )
    {
        if ( changes.Count < threshold )
        {
            return 0;
        }

        CancelFullScan( );
        var count = changes.Count;

        await _catalog
            .ApplyPathChangesAsync( [.. changes], cancellationToken )
            .ConfigureAwait( false );

        changes.Clear( );

        return count;
    }

    private static bool MatchesDisk( IndexedFileState state )
    {
        try
        {
            FileInfo info = new( state.Path );

            return info.Exists &&
                   info.Length == state.SizeBytes &&
                   new DateTimeOffset( info.LastWriteTimeUtc ).ToUnixTimeMilliseconds( ) == state.ModifiedUnixMilliseconds;
        }
        catch ( Exception exception ) when ( exception is UnauthorizedAccessException or IOException )
        {
            return false;
        }
    }

    private bool CannotStartOfflineReconciliation( )
    {
        return !_options.Indexing.EnableIncrementalIndexing || !_incremental.CanMutateCatalog;
    }

    private bool CannotQueueOfflineReconciliation( )
    {
        return _offlineChangesSuperseded || _offlineChangesTask is not null;
    }

    private bool NeedsPolicyReconciliationFirst( )
    {
        return _incremental.IsPausedUntilFullScan || _incremental.PolicyReconciliationRequired;
    }

    private bool IndexesNamesOnly( string root )
    {
        return _options.Indexing.Roots.Any( options =>
            string.Equals( Path.TrimEndingDirectorySeparator( PathExpansion.Expand( options.Path ) ), Path.TrimEndingDirectorySeparator( root ),
                StringComparison.Ordinal ) && FileIndexPolicyResolver.IndexesNamesOnly( options ) );
    }

    private string[] GetNestedCanonicalRootPrefixes( string canonicalRoot )
    {
        var rootPrefix = Path.EndsInDirectorySeparator( canonicalRoot ) ? canonicalRoot : canonicalRoot + Path.DirectorySeparatorChar;
        List<string> nested = [];

        foreach ( var (boundary, _) in _files.Exclusions.ResolveRoots( ) )
        {
            var other = boundary.CanonicalRoot;
            if ( other.Length > rootPrefix.Length && other.StartsWith( rootPrefix, StringComparison.Ordinal ) )
            {
                nested.Add( Path.EndsInDirectorySeparator( other ) ? other : other + Path.DirectorySeparatorChar );
            }
        }

        return [.. nested];
    }

    private static bool IsUnderAnyPrefix( string path, string[] prefixes )
    {
        foreach ( var prefix in prefixes )
        {
            if ( path.StartsWith( prefix, StringComparison.Ordinal ) )
            {
                return true;
            }
        }

        return false;
    }

    private string[] GetOfflineReconciliationRoots( )
    {
        return _incremental
            .GetStatus( )
            .Roots.Where( static root => (root is { Watched: true, Paused: false, LastSuccessAt: not null }) )
            .Select( static root => root.Path )
            .ToArray( );
    }
}
