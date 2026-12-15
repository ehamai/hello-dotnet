/**
 * Structured, source-generated log events for the troubleshooting simulations.
 *
 * Behavior:
 * - All events use the "HelloWorld.Simulations" category, which appsettings raises to Trace
 * - Event IDs are stable so they can be queried in App Service / Log Analytics
 * - Every per-run event carries the run ID and scenario so one run can be correlated end to end
 *
 * Notes:
 * - Event ID ranges: 1000 lifecycle, 1100 on-demand log burst, 1200 CPU, 1300 memory,
 *   1400 latency, 1500 HTTP 500, 1600 dependency, 1700 configuration, 1800 access
 * - Messages only include preset values and identifiers; never request bodies or secrets
 */
namespace HelloWorld.Simulations;

public static partial class SimulationLog
{
    public const string Category = "HelloWorld.Simulations";

    [LoggerMessage(1000, LogLevel.Information, "Simulation {Scenario} started. RunId={RunId} Parameters={Parameters}")]
    public static partial void Started(this ILogger logger, string scenario, string runId, string parameters);

    [LoggerMessage(1001, LogLevel.Information, "Simulation {Scenario} completed. RunId={RunId} Outcome={Outcome} ElapsedMs={ElapsedMs} StatusCode={StatusCode}")]
    public static partial void Completed(this ILogger logger, string scenario, string runId, string outcome, long elapsedMs, int? statusCode);

    [LoggerMessage(1002, LogLevel.Warning, "Simulation {Scenario} stopped before completion. RunId={RunId} Reason={Reason} ElapsedMs={ElapsedMs}")]
    public static partial void Stopped(this ILogger logger, string scenario, string runId, string reason, long elapsedMs);

    [LoggerMessage(1003, LogLevel.Error, "Simulation {Scenario} failed unexpectedly. RunId={RunId} ElapsedMs={ElapsedMs}")]
    public static partial void Failed(this ILogger logger, Exception exception, string scenario, string runId, long elapsedMs);

    [LoggerMessage(1004, LogLevel.Warning, "Simulation {Scenario} rejected because run {ActiveRunId} ({ActiveScenario}) is still active.")]
    public static partial void Rejected(this ILogger logger, string scenario, string activeRunId, string activeScenario);

    [LoggerMessage(1005, LogLevel.Information, "Stop requested for simulation {Scenario}. RunId={RunId}")]
    public static partial void StopRequested(this ILogger logger, string scenario, string runId);

    [LoggerMessage(1100, LogLevel.Trace, "Synthetic test log at Trace level. RunId={RunId}")]
    public static partial void BurstTrace(this ILogger logger, string runId);

    [LoggerMessage(1101, LogLevel.Debug, "Synthetic test log at Debug level. RunId={RunId}")]
    public static partial void BurstDebug(this ILogger logger, string runId);

    [LoggerMessage(1102, LogLevel.Information, "Synthetic test log at Information level. RunId={RunId}")]
    public static partial void BurstInformation(this ILogger logger, string runId);

    [LoggerMessage(1103, LogLevel.Warning, "Synthetic test log at Warning level. RunId={RunId}")]
    public static partial void BurstWarning(this ILogger logger, string runId);

    [LoggerMessage(1104, LogLevel.Error, "Synthetic test log at Error level. RunId={RunId}")]
    public static partial void BurstError(this ILogger logger, string runId);

    [LoggerMessage(1105, LogLevel.Critical, "Synthetic test log at Critical level. RunId={RunId}")]
    public static partial void BurstCritical(this ILogger logger, string runId);

    [LoggerMessage(1200, LogLevel.Trace, "CPU worker {Worker} started. RunId={RunId}")]
    public static partial void CpuWorkerStarted(this ILogger logger, int worker, string runId);

    [LoggerMessage(1201, LogLevel.Debug, "CPU worker {Worker} finished after {Batches} work batches. RunId={RunId} ElapsedMs={ElapsedMs}")]
    public static partial void CpuWorkerFinished(this ILogger logger, int worker, long batches, string runId, long elapsedMs);

    [LoggerMessage(1300, LogLevel.Debug, "Allocated and touched {Bytes} bytes. RunId={RunId} ManagedHeapBytes={ManagedHeapBytes}")]
    public static partial void MemoryAllocated(this ILogger logger, int bytes, string runId, long managedHeapBytes);

    [LoggerMessage(1301, LogLevel.Debug, "Released {Bytes} byte buffer for collection. RunId={RunId}")]
    public static partial void MemoryReleased(this ILogger logger, int bytes, string runId);

    [LoggerMessage(1400, LogLevel.Debug, "Delaying response by {DelayMs} ms. RunId={RunId}")]
    public static partial void SlowResponseDelaying(this ILogger logger, long delayMs, string runId);

    [LoggerMessage(1500, LogLevel.Error, "Synthetic server error returned as HTTP {StatusCode}. RunId={RunId} ErrorCode={ErrorCode}")]
    public static partial void SyntheticServerError(this ILogger logger, Exception exception, int statusCode, string runId, string errorCode);

    [LoggerMessage(1600, LogLevel.Debug, "Calling fake dependency {Dependency} in mode {Mode}. RunId={RunId}")]
    public static partial void DependencyCallStarting(this ILogger logger, string dependency, string mode, string runId);

    [LoggerMessage(1601, LogLevel.Error, "Fake dependency {Dependency} failed; returning HTTP {StatusCode}. RunId={RunId} ErrorCode={ErrorCode} ElapsedMs={ElapsedMs}")]
    public static partial void DependencyFailed(this ILogger logger, Exception exception, string dependency, int statusCode, string runId, string errorCode, long elapsedMs);

    [LoggerMessage(1602, LogLevel.Error, "Fake dependency {Dependency} timed out after {TimeoutMs} ms; returning HTTP {StatusCode}. RunId={RunId} ErrorCode={ErrorCode}")]
    public static partial void DependencyTimedOut(this ILogger logger, Exception exception, string dependency, long timeoutMs, int statusCode, string runId, string errorCode);

    [LoggerMessage(1700, LogLevel.Information, "Troubleshooting simulations are disabled; no simulation endpoints are mapped.")]
    public static partial void Disabled(this ILogger logger);

    [LoggerMessage(1701, LogLevel.Warning, "Troubleshooting simulations are enabled in environment {Environment}. Access mode: {AccessMode}")]
    public static partial void Enabled(this ILogger logger, string environment, string accessMode);

    [LoggerMessage(1702, LogLevel.Error, "Simulations:Enabled is true but App Service Authentication (WEBSITE_AUTH_ENABLED) is not on in environment {Environment}; simulation endpoints are NOT mapped.")]
    public static partial void BlockedWithoutPlatformAuth(this ILogger logger, string environment);

    [LoggerMessage(1800, LogLevel.Warning, "Simulation request denied with HTTP {StatusCode}: {Reason}. Path={Path}")]
    public static partial void AccessDenied(this ILogger logger, int statusCode, string reason, string path);
}
