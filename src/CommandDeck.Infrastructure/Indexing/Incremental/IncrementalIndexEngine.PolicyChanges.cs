namespace CommandDeck;

// Policy changes applied without a full scan: rules edited while stopped,
// and excluded folder changes.
internal sealed partial class IncrementalIndexEngine
{
    public int PolicyRestoreRescans => _policyState.ChangedScopes.Length;
    public int PolicyRestoreAddedFolders => _policyState.AddedFolders;

    // Rules that changed while stopped rescan only the folders they govern,
    // journaled before any save records the new rules as current.
    private void JournalOfflinePolicyChanges( )
    {
        var scopes = _policyState.ChangedScopes;
        if ( scopes.Length == 0 )
        {
            return;
        }

        Interlocked.Increment( ref _policyChanges );
        foreach ( var scope in scopes )
        {
            RecordAccepted( IncrementalEventKind.PolicyChanged, scope, null );
        }
    }

    // An excluded folder change keeps the roots, so the watches and the policy
    // inputs carry over and only the changed folders need work. Anything that
    // already waits for a full scan, or a host without tree watchers, takes one.
    public bool CanReplaceExcludedFolders =>
        _started && _options.EnableIncrementalIndexing && OperatingSystem.IsLinux( ) && CanMutateCatalog && !PolicyReconciliationRequired &&
        !IsPausedUntilFullScan && !_journal.IsCorrupted && !_journal.UnsyncedWindowLost;

    // Called under the coordinator's catalog gate, before the commit, so a
    // change the watcher cannot take still commits a full scan request. The new
    // policy reads the current inputs again, except those inside a newly
    // excluded folder. Null when an input changed in a way only a full scan
    // covers: no known folder, at or above a root, or too many folders.
    public ExcludedFolderChange? PrepareExcludedFolders( IndexExclusionPolicy exclusions, IReadOnlyList<string> changedFolders, CancellationToken token )
    {
        var admitted = changedFolders.Where( exclusions.ShouldObserve ).ToArray( );
        var excluded = changedFolders.Except( admitted, StringComparer.Ordinal ).ToArray( );
        var inputs = _exclusions.SnapshotInputs( out _ ).Where( input => !IndexExclusionPolicy.IsRetiredBy( input, excluded ) ).ToArray( );
        string[]? scopes = [];

        bool Accept( IReadOnlyList<PolicyInputChange> changed ) =>
            (scopes = exclusions.OfflineChangeScopes( changed, IndexPolicyStateStore.MaximumChangedScopes )) is not null;

        if ( !exclusions.RestoreInputs( inputs, Accept, out var changedInputs, token ) )
        {
            return null;
        }

        return new ExcludedFolderChange( exclusions, changedInputs, scopes ?? [], admitted, excluded );
    }

    // Called under the coordinator's catalog gate, after the purge committed.
    // The watchers take the new policy, and folders it admits or whose inputs
    // changed since they were read rescan through the journal before the
    // snapshot records the new configuration.
    public void ApplyExcludedFolders( ExcludedFolderChange change, CancellationToken token )
    {
        var exclusions = change.Exclusions;
        exclusions.Inputs.ObserveChanged( change.ChangedInputs.Select( static input => input.Current ) );

        lock ( _watcherLock )
        {
            _exclusions = exclusions;
            foreach ( var watcher in _treeWatchers )
            {
                watcher.ReplacePolicy( exclusions );
            }
        }

        // The purge removed the rows below a newly excluded folder; its watches
        // go without a walk, since everything below it is excluded too.
        foreach ( var folder in change.Excluded )
        {
            foreach ( var watcher in _treeWatchers.Where( watcher => IndexExclusionPolicy.IsWithin( folder, watcher.RootPath ) ) )
            {
                watcher.RemoveWatchedSubtree( folder );
            }
        }

        if ( change.InputScopes.Length > 0 )
        {
            Interlocked.Increment( ref _policyChanges );
        }

        foreach ( var scope in change.Admitted.Concat( change.InputScopes ) )
        {
            RecordAccepted( IncrementalEventKind.PolicyChanged, scope, null );
        }

        RefreshPolicyWatchers( token: token );
        _policyState.Write( exclusions, force: true );
    }
}

// An excluded folder change read before its commit. Excluded holds changed
// folders the new policy rejects, Admitted those it lets in, and InputScopes
// the folders whose rules changed since the running policy read them.
internal sealed record ExcludedFolderChange( IndexExclusionPolicy Exclusions, PolicyInputChange[] ChangedInputs, string[] InputScopes, string[] Admitted,
    string[] Excluded );
