/**
 * Registers and maps the troubleshooting simulation API under /api/simulations.
 *
 * Behavior:
 * - Maps nothing unless Simulations:Enabled is true (fail closed)
 * - Access mode is chosen at startup:
 *   - Development: only loopback callers are allowed (403 otherwise)
 *   - Any other environment: endpoints are mapped only when App Service Authentication is on
 *     (WEBSITE_AUTH_ENABLED=true), and each request must carry the platform-injected
 *     X-MS-CLIENT-PRINCIPAL-ID header (401 otherwise). App Service strips client-supplied
 *     X-MS-CLIENT-PRINCIPAL* headers when authentication is enabled, so the header is trustworthy only then
 * - GET returns status, presets, and an antiforgery request token; every POST validates that token
 * - CPU spike, sustained CPU, and memory pressure return 202 with a run ID and run in the background
 * - Slow response, HTTP 500, dependency failure/timeout, and log burst run inline and return the
 *   real status code (200 / 500 / 502 / 504) with the run ID in the body
 * - A second start while any run is active returns 409; nothing is queued
 *
 * Notes:
 * - No endpoint accepts load parameters; durations and sizes come from SimulationPresets
 */
using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace HelloWorld.Simulations;

public static class SimulationEndpoints
{
    public const string RoutePrefix = "/api/simulations";
    public const string AntiforgeryHeaderName = "X-CSRF-TOKEN";
    public const string PrincipalIdHeaderName = "X-MS-CLIENT-PRINCIPAL-ID";

    private enum AccessMode
    {
        LocalLoopback,
        AppServiceAuthentication,
    }

    public static IServiceCollection AddSimulations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SimulationOptions>(configuration.GetSection(SimulationOptions.SectionName));
        services.AddSingleton<SimulationRunner>();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = AntiforgeryHeaderName;
            options.Cookie.Name = ".HelloWorld.Simulations.Antiforgery";
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.HttpOnly = true;
        });
        return services;
    }

    public static WebApplication MapSimulations(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<SimulationOptions>>().Value;
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(SimulationLog.Category);
        var environmentName = app.Environment.EnvironmentName;

        if (!options.Enabled)
        {
            logger.Disabled();
            return app;
        }

        AccessMode accessMode;
        if (app.Environment.IsDevelopment())
        {
            accessMode = AccessMode.LocalLoopback;
        }
        else if (string.Equals(app.Configuration["WEBSITE_AUTH_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
        {
            accessMode = AccessMode.AppServiceAuthentication;
        }
        else
        {
            logger.BlockedWithoutPlatformAuth(environmentName);
            return app;
        }

        logger.Enabled(environmentName, accessMode.ToString());

        var presets = SimulationPresets.From(options, Environment.ProcessorCount);
        var runner = app.Services.GetRequiredService<SimulationRunner>();
        var antiforgery = app.Services.GetRequiredService<IAntiforgery>();

        var group = app.MapGroup(RoutePrefix)
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                // Match antiforgery's own values so it doesn't log a header-override warning on every GET.
                http.Response.Headers.CacheControl = "no-cache, no-store";
                http.Response.Headers.Pragma = "no-cache";
                var denial = CheckAccess(http, accessMode);
                if (denial is { } failure)
                {
                    logger.AccessDenied(failure.StatusCode, failure.Reason, http.Request.Path);
                    return Results.Problem(statusCode: failure.StatusCode, title: failure.Reason);
                }

                return await next(context);
            });

        group.MapGet("/", (HttpContext http) =>
        {
            var snapshot = runner.GetSnapshot();
            var tokens = antiforgery.GetAndStoreTokens(http);
            return Results.Ok(new
            {
                enabled = true,
                accessMode = accessMode.ToString(),
                instance = Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID") ?? Environment.MachineName,
                presets = new
                {
                    cpuSpikeSeconds = presets.CpuSpikeDuration.TotalSeconds,
                    cpuSpikeWorkers = SimulationPresets.CpuSpikeWorkers,
                    sustainedCpuSeconds = presets.SustainedCpuDuration.TotalSeconds,
                    sustainedCpuWorkers = presets.SustainedCpuWorkers,
                    memoryMiB = presets.MemoryBytes / (1024 * 1024),
                    memoryHoldSeconds = presets.MemoryHoldDuration.TotalSeconds,
                    slowResponseSeconds = presets.SlowResponseDelay.TotalSeconds,
                    dependencyTimeoutSeconds = presets.DependencyTimeout.TotalSeconds,
                },
                active = snapshot.Active,
                lastResult = snapshot.LastResult,
                requestToken = tokens.RequestToken,
            });
        });

        var actions = group.MapGroup(string.Empty)
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                try
                {
                    await antiforgery.ValidateRequestAsync(http);
                }
                catch (AntiforgeryValidationException)
                {
                    logger.AccessDenied(StatusCodes.Status400BadRequest, "Antiforgery validation failed", http.Request.Path);
                    return Results.Problem(
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Missing or invalid antiforgery token. Reload the page and try again.");
                }

                return await next(context);
            });

        actions.MapPost("/cpu-spike", () => StartBackground(
            runner,
            "cpu-spike",
            $"workers={SimulationPresets.CpuSpikeWorkers} durationSeconds={presets.CpuSpikeDuration.TotalSeconds:F1}",
            presets.CpuSpikeDuration,
            run => CpuWorkload.RunAsync(run, SimulationPresets.CpuSpikeWorkers, presets.CpuSpikeDuration, logger)));

        actions.MapPost("/cpu-sustained", () => StartBackground(
            runner,
            "cpu-sustained",
            $"workers={presets.SustainedCpuWorkers} durationSeconds={presets.SustainedCpuDuration.TotalSeconds:F1}",
            presets.SustainedCpuDuration,
            run => CpuWorkload.RunAsync(run, presets.SustainedCpuWorkers, presets.SustainedCpuDuration, logger)));

        actions.MapPost("/memory-pressure", () => StartBackground(
            runner,
            "memory-pressure",
            $"bytes={presets.MemoryBytes} holdSeconds={presets.MemoryHoldDuration.TotalSeconds:F1}",
            presets.MemoryHoldDuration,
            run => MemoryWorkload.RunAsync(run, presets.MemoryBytes, presets.MemoryHoldDuration, logger)));

        actions.MapPost("/runs/{runId}/stop", (string runId) => runner.RequestStop(runId) switch
        {
            StopRequestResult.Stopping => Results.Accepted(RoutePrefix, new { runId, status = "stopping" }),
            StopRequestResult.NotStoppable => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Only background simulations (CPU and memory) can be stopped."),
            _ => Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "No active simulation has that run ID."),
        });

        actions.MapPost("/slow-response", (CancellationToken requestAborted) => RunInlineAsync(
            runner,
            requestAborted,
            "slow-response",
            $"delaySeconds={presets.SlowResponseDelay.TotalSeconds:F1}",
            async run =>
            {
                logger.SlowResponseDelaying((long)presets.SlowResponseDelay.TotalMilliseconds, run.RunId);
                await Task.Delay(presets.SlowResponseDelay, run.CancellationToken);
                return (Results.Ok(InlineBody(run, StatusCodes.Status200OK)), StatusCodes.Status200OK);
            }));

        actions.MapPost("/http-500", (CancellationToken requestAborted) => RunInlineAsync(
            runner,
            requestAborted,
            "http-500",
            "statusCode=500",
            run =>
            {
                const string errorCode = "SIMULATED_SERVER_ERROR";
                Exception error;
                try
                {
                    throw new InvalidOperationException("Simulated server error triggered from the diagnostics panel.");
                }
                catch (InvalidOperationException ex)
                {
                    error = ex;
                }

                logger.SyntheticServerError(error, StatusCodes.Status500InternalServerError, run.RunId, errorCode);
                return Task.FromResult<(IResult, int?)>((
                    Problem(run, StatusCodes.Status500InternalServerError, "Simulated server error", errorCode),
                    StatusCodes.Status500InternalServerError));
            }));

        actions.MapPost("/dependency-failure", (CancellationToken requestAborted) => RunInlineAsync(
            runner,
            requestAborted,
            "dependency-failure",
            $"dependency={FakeDependency.Name} mode=failure",
            run => CallDependencyAsync(run, FakeDependencyMode.Failure, presets.DependencyTimeout, logger)));

        actions.MapPost("/dependency-timeout", (CancellationToken requestAborted) => RunInlineAsync(
            runner,
            requestAborted,
            "dependency-timeout",
            $"dependency={FakeDependency.Name} mode=timeout timeoutSeconds={presets.DependencyTimeout.TotalSeconds:F1}",
            run => CallDependencyAsync(run, FakeDependencyMode.Timeout, presets.DependencyTimeout, logger)));

        actions.MapPost("/log-burst", (CancellationToken requestAborted) => RunInlineAsync(
            runner,
            requestAborted,
            "log-burst",
            "levels=Trace,Debug,Information,Warning,Error,Critical",
            run =>
            {
                logger.BurstTrace(run.RunId);
                logger.BurstDebug(run.RunId);
                logger.BurstInformation(run.RunId);
                logger.BurstWarning(run.RunId);
                logger.BurstError(run.RunId);
                logger.BurstCritical(run.RunId);
                return Task.FromResult<(IResult, int?)>((Results.Ok(InlineBody(run, StatusCodes.Status200OK)), StatusCodes.Status200OK));
            }));

        return app;
    }

    private static (int StatusCode, string Reason)? CheckAccess(HttpContext http, AccessMode mode)
    {
        if (mode == AccessMode.LocalLoopback)
        {
            var remote = http.Connection.RemoteIpAddress;
            return remote is not null && IPAddress.IsLoopback(remote)
                ? null
                : (StatusCodes.Status403Forbidden, "Simulations are only available to local (loopback) callers in Development");
        }

        return string.IsNullOrWhiteSpace(http.Request.Headers[PrincipalIdHeaderName].ToString())
            ? (StatusCodes.Status401Unauthorized, "Sign-in through App Service Authentication is required")
            : null;
    }

    private static IResult StartBackground(
        SimulationRunner runner,
        string scenario,
        string parameters,
        TimeSpan expectedDuration,
        Func<SimulationRun, Task> work)
    {
        var run = runner.StartBackground(scenario, parameters, expectedDuration, work);
        return run is null
            ? Busy(runner)
            : Results.Accepted(RoutePrefix, new
            {
                runId = run.RunId,
                scenario,
                status = "running",
                expectedDurationMs = (long)expectedDuration.TotalMilliseconds,
            });
    }

    private static async Task<IResult> RunInlineAsync(
        SimulationRunner runner,
        CancellationToken requestAborted,
        string scenario,
        string parameters,
        Func<SimulationRun, Task<(IResult Result, int? StatusCode)>> body)
    {
        var run = runner.TryBegin(scenario, parameters, requestAborted);
        if (run is null)
        {
            return Busy(runner);
        }

        try
        {
            var (result, statusCode) = await body(run);
            runner.Finish(run, SimulationOutcome.Completed, statusCode);
            return result;
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            runner.Finish(run, SimulationOutcome.Stopped);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Simulation was cancelled.");
        }
        catch (Exception ex)
        {
            runner.Finish(run, SimulationOutcome.Failed, StatusCodes.Status500InternalServerError, ex);
            throw;
        }
    }

    private static async Task<(IResult Result, int? StatusCode)> CallDependencyAsync(
        SimulationRun run,
        FakeDependencyMode mode,
        TimeSpan timeout,
        ILogger logger)
    {
        logger.DependencyCallStarting(FakeDependency.Name, mode.ToString().ToLowerInvariant(), run.RunId);
        try
        {
            await FakeDependency.CallAsync(mode, timeout, run.CancellationToken);
            return (Results.Ok(InlineBody(run, StatusCodes.Status200OK)), StatusCodes.Status200OK);
        }
        catch (SimulatedDependencyException ex)
        {
            logger.DependencyFailed(ex, FakeDependency.Name, StatusCodes.Status502BadGateway, run.RunId, ex.ErrorCode, (long)run.Elapsed.TotalMilliseconds);
            return (Problem(run, StatusCodes.Status502BadGateway, "Downstream dependency failed", ex.ErrorCode), StatusCodes.Status502BadGateway);
        }
        catch (TimeoutException ex)
        {
            const string errorCode = "DEPENDENCY_TIMEOUT";
            logger.DependencyTimedOut(ex, FakeDependency.Name, (long)timeout.TotalMilliseconds, StatusCodes.Status504GatewayTimeout, run.RunId, errorCode);
            return (Problem(run, StatusCodes.Status504GatewayTimeout, "Downstream dependency timed out", errorCode), StatusCodes.Status504GatewayTimeout);
        }
    }

    private static object InlineBody(SimulationRun run, int statusCode) => new
    {
        runId = run.RunId,
        scenario = run.Scenario,
        outcome = "completed",
        statusCode,
        elapsedMs = (long)run.Elapsed.TotalMilliseconds,
    };

    private static IResult Problem(SimulationRun run, int statusCode, string title, string errorCode) => Results.Problem(
        statusCode: statusCode,
        title: title,
        detail: "This failure was triggered intentionally by the troubleshooting simulator.",
        extensions: new Dictionary<string, object?>
        {
            ["runId"] = run.RunId,
            ["scenario"] = run.Scenario,
            ["errorCode"] = errorCode,
            ["elapsedMs"] = (long)run.Elapsed.TotalMilliseconds,
        });

    private static IResult Busy(SimulationRunner runner)
    {
        var active = runner.GetSnapshot().Active;
        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Another simulation is already running. Wait for it to finish or stop it first.",
            extensions: new Dictionary<string, object?>
            {
                ["activeRunId"] = active?.RunId,
                ["activeScenario"] = active?.Scenario,
            });
    }
}
