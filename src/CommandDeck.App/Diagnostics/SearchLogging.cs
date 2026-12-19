using System.Diagnostics;

namespace CommandDeck;

// Bounded search timing lines. Fast searches and providers stay at debug so the
// default info level only carries the stalls worth diagnosing. No line carries
// query text; see docs/16-observability.md.
internal static class SearchLogging
{
    public const long SlowThresholdMilliseconds = 100;

    // Recent durations for Settings → Diagnostics; never any query text.
    public static SearchTimingRecorder Timings { get; } = new( );

    public const string CompletedStatus = "completed";
    public const string CancelledStatus = "cancelled";
    public const string FailedStatus = "failed";

    public static void LogSearchCompletion( SearchRequest request, long requestId, long started, int resultCount, string status, string? errorType = null )
    {
        if ( !request.IsPrivacyClassified || request.ContainsPrivateQuery )
        {
            return;
        }

        LogSearchCompletion( requestId, request.Query.Length, started, resultCount, status, errorType );
    }

    public static void LogSearchCompletion( long requestId, int queryLength, long started, int resultCount, string status, string? errorType = null )
    {
        var durationMilliseconds = ( long ) Stopwatch.GetElapsedTime( started ).TotalMilliseconds;
        if ( status == CompletedStatus )
        {
            Timings.RecordSearch( durationMilliseconds );
        }

        if ( status == FailedStatus )
        {
            AppLog.Warning( FormatSearchCompletion( requestId, queryLength, durationMilliseconds, resultCount, status, errorType ) );
        }
        else if ( IsSlowSearch( status, durationMilliseconds ) )
        {
            AppLog.Info( FormatSearchCompletion( requestId, queryLength, durationMilliseconds, resultCount, status, errorType ) );
        }
        else if ( AppLog.Verbose )
        {
            AppLog.Debug( FormatSearchCompletion( requestId, queryLength, durationMilliseconds, resultCount, status, errorType ) );
        }
    }

    public static void LogProviderDiagnostic( SearchProviderDiagnostic diagnostic )
    {
        ArgumentNullException.ThrowIfNull( diagnostic );
        Timings.RecordProvider( diagnostic.ProviderId, diagnostic.DurationMilliseconds, diagnostic.Outcome );

        if ( diagnostic.Outcome is SearchProviderOutcomes.TimedOut or SearchProviderOutcomes.Failed )
        {
            AppLog.Warning( FormatProviderDiagnostic( diagnostic ) );
        }
        else if ( IsSlowProvider( diagnostic ) )
        {
            AppLog.Info( FormatProviderDiagnostic( diagnostic ) );
        }
        else if ( AppLog.Verbose )
        {
            AppLog.Debug( FormatProviderDiagnostic( diagnostic ) );
        }
    }

    private static string FormatSearchCompletion( long requestId, int queryLength, long durationMilliseconds, int resultCount, string status,
        string? errorType )
    {
        var error = errorType is null ? string.Empty : $" error_type={errorType}";

        return $"event=search.complete request_id={requestId} query_chars={queryLength} " +
               $"duration_ms={durationMilliseconds} result_count={resultCount} status={status}{error}";
    }

    private static string FormatProviderDiagnostic( SearchProviderDiagnostic diagnostic )
    {
        var error = diagnostic.ErrorType is null ? string.Empty : $" error_type={diagnostic.ErrorType}";

        return $"event=provider.{diagnostic.Outcome} provider={diagnostic.ProviderId} " +
               $"duration_ms={diagnostic.DurationMilliseconds} " +
               $"result_count={diagnostic.ResultCount}{error}";
    }

    public static void LogIndexDiagnostic( IndexDiagnostic diagnostic )
    {
        if ( diagnostic.Severity == IndexDiagnosticSeverity.Warning )
        {
            AppLog.Warning( diagnostic.Message );
        }
        else
        {
            AppLog.Info( diagnostic.Message );
        }
    }

    private static bool IsSlowSearch( string status, long durationMilliseconds )
    {
        return status == CompletedStatus && durationMilliseconds >= SlowThresholdMilliseconds;
    }

    private static bool IsSlowProvider( SearchProviderDiagnostic diagnostic )
    {
        return diagnostic is { Outcome: SearchProviderOutcomes.Completed, DurationMilliseconds: >= SlowThresholdMilliseconds };
    }
}
