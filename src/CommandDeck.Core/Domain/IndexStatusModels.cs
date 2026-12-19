using System.Text.Json.Serialization;

namespace CommandDeck;

public static class IndexProgressStages
{
    public const string Complete = "complete";
    public const string ScanFiles = "scan-files";
    public const string Write = "write";
}

public sealed class IndexProgress
{
    public string Stage { get; init; } = "idle";
    public long Discovered { get; init; }
    public long Indexed { get; init; }
    public long Skipped { get; init; }
    public long Failed { get; init; }
    public string? CurrentPath { get; init; }
    public string? RootId { get; init; }
    public string? RootPath { get; init; }
}

public sealed class IndexRootStatus
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public bool Watched { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int WatchedDirectoryCount { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public long UnwatchedDirectoryCount { get; init; }

    public bool Paused { get; init; }
    public long PendingEventCount { get; init; }
    public long IndexedItemCount { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastError { get; init; }

    // The folder doesn't exist; the launcher offers to stop indexing it.
    public bool Missing { get; init; }
    public string? Remediation { get; init; }
}

public sealed class IncrementalIndexStatus
{
    public bool Started { get; init; }
    public bool Reconciling { get; init; }
    public bool ReconciliationRequired { get; init; }
    public string? ReconciliationReason { get; init; }
    public int WatchedRootCount { get; init; }
    public List<string> UnwatchedRoots { get; init; } = [];
    public long PendingEventCount { get; init; }
    public DateTimeOffset? LastEventAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastError { get; init; }
    public required string ExtractorVersion { get; init; }
    public List<IndexRootStatus> Roots { get; init; } = [];
    public IndexActivity Activity { get; init; } = new( );
    public IndexPublication Publication { get; init; } = new( );
    public long IgnoredEventCount { get; init; }
    public int MaximumObservedBatchCount { get; init; }
    public int LastReconciledRootCount { get; init; }
    public IndexMaintenanceStatus Maintenance { get; init; } = new( );
}

public sealed class IndexMaintenanceStatus
{
    public bool Enabled { get; init; }
    public bool Running { get; init; }
    public DateTimeOffset? LastStartedAt { get; init; }
    public DateTimeOffset? LastCompletedAt { get; init; }
    public DateTimeOffset? NextRunAt { get; init; }
    public string? LastError { get; init; }
    public long DurationMilliseconds { get; init; }
    public long? CleanupMilliseconds { get; init; }
    public long? SqliteIntegrityMilliseconds { get; init; }
    public long? ProjectionConsistencyMilliseconds { get; init; }
    public DateTimeOffset? LastIntegrityCompletedAt { get; init; }
    public long? IntegrityMilliseconds { get; init; }
    public long? OptimizationMilliseconds { get; init; }
    public string? OptimizationDeferredReason { get; init; }
    public DateTimeOffset? LastOptimizedAt { get; init; }
    public long RemovedStalePathCount { get; init; }
}

public static class RuntimeHealthStates
{
    public const string Available = "available";
    public const string Disabled = "disabled";
    public const string Unavailable = "unavailable";
    public const string Degraded = "degraded";
    public const string Inactive = "inactive";
}

public sealed class ProviderHealthStatus
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string State { get; init; }
    public string? Detail { get; init; }
    public string? Remediation { get; init; }
}

public sealed record IndexStatusResult(
    string Source,
    [property: JsonIgnore( Condition = JsonIgnoreCondition.Never )] int? ProcessId,
    [property: JsonIgnore( Condition = JsonIgnoreCondition.Never )] DateTimeOffset? StartedAt,
    IncrementalIndexStatus Indexing );

public sealed class RuntimeStatusSnapshot
{
    public required CatalogStats Catalog { get; init; }
    public required IncrementalIndexStatus Indexing { get; init; }
    public required CatalogInspection Inspection { get; init; }
    public List<ProviderHealthStatus> Providers { get; init; } = [];
    public string? Version { get; init; }
    public int ProcessId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? SocketPath { get; init; }
    public SearchTimingSummary? SearchTimings { get; init; }

    // The socket is known to the server that answers, not to the runtime.
    public RuntimeStatusSnapshot WithSocketPath( string socketPath ) => new( )
    {
        Catalog = Catalog,
        Indexing = Indexing,
        Inspection = Inspection,
        Providers = Providers,
        Version = Version,
        ProcessId = ProcessId,
        StartedAt = StartedAt,
        SocketPath = socketPath,
        SearchTimings = SearchTimings
    };
}

public sealed class ReindexReport
{
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public long Discovered { get; init; }
    public long Indexed { get; init; }
    public long Skipped { get; init; }
    public long Failed { get; init; }
    public string Scope { get; init; } = IndexReindexScopeKinds.Full;
    public string? Target { get; init; }
    public List<string> Warnings { get; init; } = [];
}

public static class IndexReindexScopeKinds
{
    public const string Full = "full";
    public const string Root = "root";
    public const string Directory = "directory";
    public const string File = "file";
}

public sealed class IndexReindexScope
{
    public string Kind { get; init; } = IndexReindexScopeKinds.Full;
    public string? RootId { get; init; }
    public string? Path { get; init; }
}

public sealed record IndexPublication
{
    public long StageWrittenBytes { get; init; }
    public long ScheduledMergeBytes { get; init; }
    public long ScheduledMergeMilliseconds { get; init; }
    public long WriterWaitMilliseconds { get; init; }
    public long WriterHeldMilliseconds { get; init; }
    public long WriterPacingMilliseconds { get; init; }
    public string? LastGenerationKind { get; init; }
    public long Generations { get; init; }
    public long GenerationItems { get; init; }
    public long GenerationStageBytes { get; init; }
    public long GenerationStageWrittenBytes { get; init; }
    public long GenerationStagingMilliseconds { get; init; }
    public long GenerationTransactionMilliseconds { get; init; }
    public long GenerationWalPages { get; init; }
    public long GenerationPublicationBytes { get; init; }
    public long GenerationCacheSpills { get; init; }
    public long GenerationCheckpointMilliseconds { get; init; }
    public long GenerationCheckpointBytes { get; init; }
    public long GenerationPacingMilliseconds { get; init; }
    public long DirectoryScans { get; init; }
    public long Inspected { get; init; }
    public long Unchanged { get; init; }
    public long Inserted { get; init; }
    public long Updated { get; init; }
    public long Removed { get; init; }
    public long SearchMutations { get; init; }
    public long StagedItems { get; init; }
    public long StageBytes { get; init; }
    public long TransactionMilliseconds { get; init; }
    public long WalPagesWritten { get; init; }
    public long CacheSpills { get; init; }
    public long CheckpointMilliseconds { get; init; }
    public long EstimatedWalBytes { get; init; }
    public long CheckpointFrames { get; init; }
    public long CheckpointedFrames { get; init; }
    public long RemainingCheckpointFrames { get; init; }
    public long StagingMilliseconds { get; init; }
    public long RecoveryBatches { get; init; }
    public long PacingMilliseconds { get; init; }
}

public sealed record IndexActivity
{
    public long Received { get; init; }
    public long Coalesced { get; init; }
    public long Applied { get; init; }
    public long LostSignals { get; init; }
    public long KernelOverflows { get; init; }
    public long HandlerFailures { get; init; }
    public long WatcherRestarts { get; init; }
    public long PolicyChanges { get; init; }
    public long JournalFailures { get; init; }
    public long PolicyBytes { get; init; }
    public int PolicyInputs { get; init; }
    public long OldestPendingMilliseconds { get; init; }
    public long MaximumReaderMilliseconds { get; init; }
    public long Retries { get; init; }
    public long Cancellations { get; init; }
    public long ManualReindexes { get; init; }
    public long ScheduledMaintenance { get; init; }
    public string? LastRecoveryReason { get; init; }
    public string[] LastRecoveryRootIds { get; init; } = [];
}
