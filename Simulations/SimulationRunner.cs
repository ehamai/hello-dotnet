/**
 * Process-wide gate and lifecycle tracker for troubleshooting simulations.
 *
 * Behavior:
 * - Allows exactly one active simulation per process; concurrent starts are rejected, never queued
 * - Each run gets a run ID and a CancellationTokenSource linked to host shutdown (and, for
 *   inline scenarios, to the HTTP request's abort token)
 * - Background runs execute off the request thread; the gate is released only after the
 *   workload has fully exited, so cleanup (thread exit, buffer release) happens first
 * - Stop only applies to the currently active background run with the matching run ID
 * - Retains only the most recent finished result; no history or distributed state
 * - Logs started / completed / stopped / failed lifecycle events with elapsed time
 *
 * Notes:
 * - State is per process. With multiple App Service instances, each instance has its own gate
 */
using System.Diagnostics;

namespace HelloWorld.Simulations;

public enum SimulationOutcome
{
    Completed,
    Stopped,
    Failed,
}

public enum StopRequestResult
{
    Stopping,
    NotActive,
    NotStoppable,
}

public sealed record SimulationResult(
    string RunId,
    string Scenario,
    string Outcome,
    long ElapsedMs,
    int? StatusCode,
    DateTimeOffset FinishedAt);

public sealed record ActiveSimulation(
    string RunId,
    string Scenario,
    bool IsBackground,
    long ElapsedMs,
    long? ExpectedDurationMs);

public sealed record SimulationSnapshot(ActiveSimulation? Active, SimulationResult? LastResult);

public sealed class SimulationRun
{
    private readonly CancellationTokenSource _cts;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    internal SimulationRun(string scenario, bool isBackground, TimeSpan? expectedDuration, CancellationTokenSource cts)
    {
        Scenario = scenario;
        IsBackground = isBackground;
        ExpectedDuration = expectedDuration;
        _cts = cts;
        CancellationToken = cts.Token;
    }

    public string RunId { get; } = Guid.NewGuid().ToString("N");

    public string Scenario { get; }

    public bool IsBackground { get; }

    public TimeSpan? ExpectedDuration { get; }

    public CancellationToken CancellationToken { get; }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startTimestamp);

    internal string? StopReason { get; set; }

    internal bool Finished { get; set; }

    internal void Cancel() => _cts.Cancel();

    internal void DisposeCancellation() => _cts.Dispose();
}

public sealed class SimulationRunner : IDisposable
{
    private readonly object _sync = new();
    private readonly ILogger _logger;
    private readonly CancellationToken _hostStopping;
    private SimulationRun? _active;
    private SimulationResult? _lastResult;

    public SimulationRunner(ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime)
    {
        _logger = loggerFactory.CreateLogger(SimulationLog.Category);
        _hostStopping = lifetime.ApplicationStopping;
    }

    public SimulationSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            var active = _active is { } run
                ? new ActiveSimulation(
                    run.RunId,
                    run.Scenario,
                    run.IsBackground,
                    (long)run.Elapsed.TotalMilliseconds,
                    run.ExpectedDuration is { } expected ? (long)expected.TotalMilliseconds : null)
                : null;
            return new SimulationSnapshot(active, _lastResult);
        }
    }

    /// <summary>Claims the process-wide gate for an inline (request-scoped) scenario, or returns null if busy.</summary>
    public SimulationRun? TryBegin(string scenario, string parameters, CancellationToken requestAborted) =>
        TryBeginCore(scenario, parameters, isBackground: false, expectedDuration: null, requestAborted);

    /// <summary>Claims the gate and runs <paramref name="work"/> in the background, or returns null if busy.</summary>
    public SimulationRun? StartBackground(
        string scenario,
        string parameters,
        TimeSpan expectedDuration,
        Func<SimulationRun, Task> work)
    {
        var run = TryBeginCore(scenario, parameters, isBackground: true, expectedDuration, CancellationToken.None);
        if (run is null)
        {
            return null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await work(run);
                Finish(run, run.CancellationToken.IsCancellationRequested ? SimulationOutcome.Stopped : SimulationOutcome.Completed);
            }
            catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
            {
                Finish(run, SimulationOutcome.Stopped);
            }
            catch (Exception ex)
            {
                Finish(run, SimulationOutcome.Failed, error: ex);
            }
        });

        return run;
    }

    public void Finish(SimulationRun run, SimulationOutcome outcome, int? statusCode = null, Exception? error = null)
    {
        var elapsedMs = (long)run.Elapsed.TotalMilliseconds;
        lock (_sync)
        {
            if (run.Finished)
            {
                return;
            }

            run.Finished = true;
            if (ReferenceEquals(_active, run))
            {
                _active = null;
            }

            _lastResult = new SimulationResult(
                run.RunId,
                run.Scenario,
                outcome.ToString().ToLowerInvariant(),
                elapsedMs,
                statusCode,
                DateTimeOffset.UtcNow);
        }

        switch (outcome)
        {
            case SimulationOutcome.Completed:
                _logger.Completed(run.Scenario, run.RunId, "completed", elapsedMs, statusCode);
                break;
            case SimulationOutcome.Stopped:
                var reason = run.StopReason ?? (_hostStopping.IsCancellationRequested ? "host shutdown" : "request aborted");
                _logger.Stopped(run.Scenario, run.RunId, reason, elapsedMs);
                break;
            default:
                _logger.Failed(error ?? new InvalidOperationException("Unknown simulation failure."), run.Scenario, run.RunId, elapsedMs);
                break;
        }

        run.DisposeCancellation();
    }

    public StopRequestResult RequestStop(string runId)
    {
        SimulationRun? run;
        lock (_sync)
        {
            run = _active;
            if (run is null || !string.Equals(run.RunId, runId, StringComparison.Ordinal))
            {
                return StopRequestResult.NotActive;
            }

            if (!run.IsBackground)
            {
                return StopRequestResult.NotStoppable;
            }

            run.StopReason ??= "stop requested";
        }

        _logger.StopRequested(run.Scenario, run.RunId);
        try
        {
            run.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run finished between the check and the cancel; nothing left to stop.
        }

        return StopRequestResult.Stopping;
    }

    public void Dispose()
    {
        SimulationRun? run;
        lock (_sync)
        {
            run = _active;
        }

        if (run is not null)
        {
            run.StopReason ??= "host shutdown";
            try
            {
                run.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private SimulationRun? TryBeginCore(
        string scenario,
        string parameters,
        bool isBackground,
        TimeSpan? expectedDuration,
        CancellationToken requestAborted)
    {
        SimulationRun? run = null;
        SimulationRun? blocking;
        lock (_sync)
        {
            blocking = _active;
            if (blocking is null)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_hostStopping, requestAborted);
                run = new SimulationRun(scenario, isBackground, expectedDuration, cts);
                _active = run;
            }
        }

        if (run is null)
        {
            _logger.Rejected(scenario, blocking!.RunId, blocking.Scenario);
            return null;
        }

        _logger.Started(scenario, run.RunId, parameters);
        return run;
    }
}
