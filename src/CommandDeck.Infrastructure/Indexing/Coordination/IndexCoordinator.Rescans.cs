using System.Runtime.CompilerServices;

namespace CommandDeck;

public sealed partial class IndexCoordinator
{
    // Replaces the rows below a directory with a streamed rescan in one atomic
    // step, so no rescan holds its subtree in memory. A catalog that cannot
    // stage a stream receives the distinct items at once.
    private async ValueTask<long> ReplaceDirectoryAsync( string directory, string changePath, bool background, CancellationToken cancellationToken )
    {
        if ( _catalog is IStagedPathChangeStore staged )
        {
            _files.BeginPathBatch( );
            var count = await staged
                .ReplacePathsAsync( [new StagedPathChange( changePath, RemoveDescendants: true,
                    _files.ScanDirectoryAsync( directory, cancellationToken ), _files.PreserveUninspected, ScanDirectory: true, Background: background )],
                    cancellationToken )
                .ConfigureAwait( false );
            _files.PruneInputs( [changePath], cancellationToken );

            return count;
        }

        var items = await _files
            .IndexDirectoryAsync( directory, cancellationToken )
            .ConfigureAwait( false );

        await _catalog
            .ApplyPathChangesAsync( [
                new IndexedPathChange { Path = changePath, RemoveDescendants = true, Items = items }
            ], cancellationToken )
            .ConfigureAwait( false );

        return items.Count;
    }

    private async ValueTask RecoverRootsAsync( IReadOnlyList<string> affectedRoots, IReadOnlyList<IncrementalPathRequest> outside,
        CancellationToken cancellationToken )
    {
        Dictionary<string, string> canonical = new( StringComparer.Ordinal );
        foreach ( var root in affectedRoots )
        {
            if ( !_files.TryResolveChangePath( root, out var path ) )
            {
                throw new IOException( "A recovery root is unavailable." );
            }

            canonical[path] = root;
        }

        var scopes = IncrementalIndexEngine.CollapseNestedScopes( [.. canonical.Keys] );
        List<(IncrementalPathRequest, string, bool)> batch = [];
        foreach ( var scope in scopes )
        {
            batch.Add( (new IncrementalPathRequest( canonical[scope], true ), scope, true) );
        }

        foreach ( var request in outside )
        {
            if ( _files.TryResolveChangePath( request.Path, out var path ) && !scopes.Any( scope => IndexExclusionPolicy.IsWithin( path, scope ) ) )
            {
                batch.Add( (request, path, Directory.Exists( request.Path )) );
            }
        }

        Dictionary<string, long> counts = new( StringComparer.Ordinal );
        ScanProgress progress = new( value =>
        {
            if ( value.Stage == IndexingConstants.RootCompleteStage && value.RootPath is not null )
            {
                counts[value.RootPath] = value.Indexed;
            }
        } );
        await ApplyPathBatchAsync( batch, cancellationToken, progress, recovery: true ).ConfigureAwait( false );
        await _catalog.ReplaceExclusionDiagnosticsAsync( _files.SnapshotDiagnostics( ), cancellationToken ).ConfigureAwait( false );

        foreach ( var (path, root) in canonical )
        {
            _incremental.RecordRootScan( root, counts.GetValueOrDefault( path ) );
        }
    }

    // Applies an incremental batch as one catalog transaction. A batch with a
    // directory streams it, and the batch's other changes join that stage, so
    // readers never see a moved directory at both paths or at neither.
    private async ValueTask ApplyPathBatchAsync( List<(IncrementalPathRequest Request, string ChangePath, bool IsDirectory)> batch,
        CancellationToken cancellationToken, IProgress<IndexProgress>? progress = null, bool recovery = false )
    {
        if ( _catalog is IStagedPathChangeStore staged )
        {
            _files.BeginPathBatch( );
            List<StagedPathChange> changes = new( batch.Count );
            foreach ( (var request, var changePath, var isDirectory) in batch )
            {
                changes.Add( new StagedPathChange( changePath, request.RemoveDescendants || isDirectory,
                    ScanRequestedItems( request, isDirectory, progress, cancellationToken ), _files.PreserveUninspected,
                    ScanDirectory: isDirectory, Background: true, Recovery: recovery ) );
            }

            await staged
                .ReplacePathsAsync( changes, cancellationToken )
                .ConfigureAwait( false );
            // The parent itself may never have been observed. The ordered policy
            // lookup also finds descendants and scopes owned by external controls.
            var scopes = changes.Where( static change => change.RemoveDescendants ).Select( static change => change.Path );
            _files.PruneInputs( scopes, cancellationToken );

            return;
        }

        List<IndexedPathChange> pathChanges = new( batch.Count );

        foreach ( (var request, var changePath, var isDirectory) in batch )
        {
            var items = await IndexRequestedPathAsync( request, isDirectory, progress, cancellationToken )
                .ConfigureAwait( false );

            pathChanges.Add( new IndexedPathChange { Path = changePath, RemoveDescendants = request.RemoveDescendants || isDirectory, Items = items } );
        }

        await _catalog
            .ApplyPathChangesAsync( pathChanges, cancellationToken )
            .ConfigureAwait( false );
    }

    // Reads a path when its change is staged, in batch order.
    private async IAsyncEnumerable<IndexedItem> IndexPathItemsAsync( string path, [EnumeratorCancellation] CancellationToken cancellationToken )
    {
        foreach ( var item in await _files
                     .IndexPathAsync( path, cancellationToken )
                     .ConfigureAwait( false ) )
        {
            yield return item;
        }
    }

    private async ValueTask<IReadOnlyList<IndexedItem>> IndexRequestedPathAsync( IncrementalPathRequest request, bool isDirectory,
        IProgress<IndexProgress>? progress, CancellationToken cancellationToken )
    {
        if ( isDirectory )
        {
            return await _files
                .IndexDirectoryAsync( request.Path, progress, cancellationToken )
                .ConfigureAwait( false );
        }

        return await _files
            .IndexPathAsync( request.Path, cancellationToken )
            .ConfigureAwait( false );
    }

    private IAsyncEnumerable<IndexedItem> ScanRequestedItems( IncrementalPathRequest request, bool isDirectory, IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken )
    {
        if ( isDirectory )
        {
            return _files.ScanDirectoryAsync( request.Path, progress, cancellationToken );
        }

        return IndexPathItemsAsync( request.Path, cancellationToken );
    }
}
