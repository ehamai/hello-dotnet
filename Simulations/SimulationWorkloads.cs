/**
 * Bounded workloads that produce real resource signals for the troubleshooting simulations.
 *
 * Behavior:
 * - CPU: runs N dedicated (LongRunning) threads doing floating-point work in small batches until
 *   a monotonic deadline passes or the run is cancelled; never uses request or thread-pool threads
 * - Memory: allocates one fixed-size buffer, writes every page so it is committed, holds it until
 *   the hold period ends or the run is cancelled, then drops the reference (no forced GC)
 * - Fake dependency: an in-process stand-in for a downstream call that either fails immediately
 *   or hangs until a bounded timeout; it makes no network calls
 *
 * Notes:
 * - Per-batch progress is intentionally not logged; only worker start/finish and buffer lifecycle
 */
using System.Diagnostics;

namespace HelloWorld.Simulations;

public static class CpuWorkload
{
    private const int IterationsPerBatch = 50_000;

    public static async Task RunAsync(SimulationRun run, int workers, TimeSpan duration, ILogger logger)
    {
        var start = Stopwatch.GetTimestamp();
        var tasks = new Task[workers];
        for (var worker = 0; worker < workers; worker++)
        {
            var workerId = worker;
            tasks[worker] = Task.Factory.StartNew(
                () => Spin(run, workerId, start, duration, logger),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        await Task.WhenAll(tasks);
    }

    private static void Spin(SimulationRun run, int worker, long start, TimeSpan duration, ILogger logger)
    {
        logger.CpuWorkerStarted(worker, run.RunId);
        var token = run.CancellationToken;
        var accumulator = 0d;
        long batches = 0;
        while (!token.IsCancellationRequested && Stopwatch.GetElapsedTime(start) < duration)
        {
            for (var i = 1; i <= IterationsPerBatch; i++)
            {
                accumulator += Math.Sqrt(i) * Math.Sin(accumulator + i);
            }

            batches++;
        }

        GC.KeepAlive(accumulator);
        logger.CpuWorkerFinished(worker, batches, run.RunId, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
}

public static class MemoryWorkload
{
    private const int PageSize = 4096;

    public static async Task RunAsync(SimulationRun run, int bytes, TimeSpan hold, ILogger logger)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(bytes);
        try
        {
            for (var offset = 0; offset < buffer.Length; offset += PageSize)
            {
                buffer[offset] = 0xA5;
            }

            logger.MemoryAllocated(bytes, run.RunId, GC.GetTotalMemory(forceFullCollection: false));
            await Task.Delay(hold, run.CancellationToken);
            GC.KeepAlive(buffer);
        }
        finally
        {
            // The buffer becomes unreachable once this method returns.
            logger.MemoryReleased(bytes, run.RunId);
        }
    }
}

public enum FakeDependencyMode
{
    Failure,
    Timeout,
}

public sealed class SimulatedDependencyException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

/**
 * In-process stand-in for a downstream service ("inventory-api").
 * Failure throws immediately; Timeout waits for the bounded timeout and then throws TimeoutException.
 */
public static class FakeDependency
{
    public const string Name = "inventory-api";

    public static async Task CallAsync(FakeDependencyMode mode, TimeSpan timeout, CancellationToken cancellationToken)
    {
        switch (mode)
        {
            case FakeDependencyMode.Failure:
                throw new SimulatedDependencyException(
                    "DEPENDENCY_CONNECTION_REFUSED",
                    $"Simulated failure: connection to {Name} was refused.");
            case FakeDependencyMode.Timeout:
                await Task.Delay(timeout, cancellationToken);
                throw new TimeoutException($"Simulated timeout: {Name} did not respond within {timeout.TotalMilliseconds:F0} ms.");
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
    }
}
