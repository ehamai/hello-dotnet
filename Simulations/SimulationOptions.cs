/**
 * Configuration for the troubleshooting simulations, bound from the "Simulations" section.
 *
 * Behavior:
 * - Enabled defaults to true; set it to false as an emergency stop for the feature
 * - AccessKey optionally authorizes remote access without App Service Authentication
 * - Duration settings exist so tests and short local runs can use shorter presets
 * - Every configured duration is clamped to (0, built-in preset], so configuration can only
 *   shorten a scenario, never lengthen it; non-positive values fall back to the preset
 */
namespace HelloWorld.Simulations;

public sealed class SimulationOptions
{
    public const string SectionName = "Simulations";

    public bool Enabled { get; init; } = true;

    public string? AccessKey { get; init; }

    public TimeSpan? CpuSpikeDuration { get; init; }

    public TimeSpan? SustainedCpuDuration { get; init; }

    public TimeSpan? MemoryHoldDuration { get; init; }

    public TimeSpan? SlowResponseDelay { get; init; }

    public TimeSpan? DependencyTimeout { get; init; }
}

/**
 * Effective, bounded scenario presets derived from SimulationOptions.
 * Callers never supply load parameters; these values are the only knobs.
 */
public sealed record SimulationPresets(
    TimeSpan CpuSpikeDuration,
    TimeSpan SustainedCpuDuration,
    int SustainedCpuWorkers,
    TimeSpan MemoryHoldDuration,
    int MemoryBytes,
    TimeSpan SlowResponseDelay,
    TimeSpan DependencyTimeout)
{
    public static readonly TimeSpan MaxCpuSpikeDuration = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxSustainedCpuDuration = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan MaxMemoryHoldDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxSlowResponseDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxDependencyTimeout = TimeSpan.FromSeconds(3);
    public const int MemoryBufferBytes = 16 * 1024 * 1024;
    public const int CpuSpikeWorkers = 1;
    public const int MaxSustainedCpuWorkers = 2;

    public static SimulationPresets From(SimulationOptions options, int processorCount) => new(
        Clamp(options.CpuSpikeDuration, MaxCpuSpikeDuration),
        Clamp(options.SustainedCpuDuration, MaxSustainedCpuDuration),
        // Reserve one logical core on multi-core hosts; a single-core host still gets one worker.
        Math.Clamp(processorCount - 1, 1, MaxSustainedCpuWorkers),
        Clamp(options.MemoryHoldDuration, MaxMemoryHoldDuration),
        MemoryBufferBytes,
        Clamp(options.SlowResponseDelay, MaxSlowResponseDelay),
        Clamp(options.DependencyTimeout, MaxDependencyTimeout));

    private static TimeSpan Clamp(TimeSpan? configured, TimeSpan max) =>
        configured is { } value && value > TimeSpan.Zero && value < max ? value : max;
}
