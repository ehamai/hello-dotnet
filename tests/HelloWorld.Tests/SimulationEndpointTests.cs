/**
 * Integration tests for the troubleshooting simulator API, run against the real app via WebApplicationFactory.
 *
 * Behavior:
 * - Covers default-on behavior, explicit disablement, hosted access checks, and antiforgery
 * - Verifies the one-run gate (409), Stop and deadline cleanup, inline status codes, and the six-level log burst
 * - Captures only HelloWorld.Simulations log events, filtered by the app's real appsettings levels
 *
 * Notes:
 * - Durations are shortened through configuration, which can only lower the built-in presets
 */
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HelloWorld.Simulations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HelloWorld.Tests;

public sealed class SimulationEndpointTests
{
    [Fact]
    public async Task Explicitly_disabling_simulations_maps_no_simulation_endpoints()
    {
        using var factory = new SimulatorFactory(enabled: false);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/simulations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/simulations/log-burst", null)).StatusCode);

        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1700);
        Assert.DoesNotContain(factory.Logs.Entries, e => e.EventId is >= 1000 and < 1700);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    public async Task A_deployed_app_reports_that_access_is_not_configured_and_does_not_map_actions(string? accessKey)
    {
        using var factory = new SimulatorFactory(
            environment: "Production",
            settings: new() { ["Simulations:AccessKey"] = accessKey });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/simulations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/simulations/cpu-spike", null)).StatusCode);
        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1702 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Outside_development_requests_require_the_app_service_principal_header()
    {
        using var factory = new SimulatorFactory(
            environment: "Production",
            settings: new() { ["WEBSITE_INSTANCE_ID"] = "test-instance", ["WEBSITE_AUTH_ENABLED"] = "True" });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/simulations")).StatusCode);

        client.DefaultRequestHeaders.Add(SimulationEndpoints.PrincipalIdHeaderName, "00000000-0000-0000-0000-000000000001");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/simulations")).StatusCode);
    }

    [Fact]
    public async Task Development_rejects_non_loopback_callers()
    {
        using var factory = new SimulatorFactory(loopbackCaller: false);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/simulations")).StatusCode);
    }

    [Fact]
    public async Task An_app_service_slot_cannot_use_the_development_loopback_mode()
    {
        using var factory = new SimulatorFactory(settings: new() { ["WEBSITE_INSTANCE_ID"] = "test-instance" });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/simulations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/simulations/log-burst", null)).StatusCode);
    }

    [Fact]
    public async Task Local_development_does_not_accept_a_remote_hostname_on_a_loopback_connection()
    {
        using var factory = new SimulatorFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "public-test.example";

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/simulations")).StatusCode);
    }

    [Fact]
    public async Task Access_key_unlocks_a_deployment_without_platform_auth_only_on_https()
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var factory = new SimulatorFactory(
            environment: "Production",
            settings: new() { ["Simulations:AccessKey"] = key });
        using var httpClient = factory.CreateClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.Forbidden, (await httpClient.GetAsync("/api/simulations")).StatusCode);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
        });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        using var locked = await client.GetAsync("/api/simulations");
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Contains(locked.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/simulations/log-burst", null)).StatusCode);

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/simulations")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/simulations/log-burst", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "log-burst")).StatusCode);
        Assert.DoesNotContain(factory.Logs.Entries, entry => entry.Message.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Posts_without_a_valid_antiforgery_token_are_rejected()
    {
        using var factory = new SimulatorFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/simulations/log-burst", null)).StatusCode);

        await GetTokenAsync(client);
        using var forged = new HttpRequestMessage(HttpMethod.Post, "/api/simulations/log-burst");
        forged.Headers.Add(SimulationEndpoints.AntiforgeryHeaderName, "not-a-real-token");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(forged)).StatusCode);

        Assert.DoesNotContain(factory.Logs.Entries, e => e.EventId == 1000);
    }

    [Fact]
    public async Task The_default_simulator_emits_six_correlated_events_on_demand_only()
    {
        using var factory = new SimulatorFactory();
        using var client = factory.CreateClient();
        await client.GetAsync("/");
        Assert.DoesNotContain(factory.Logs.Entries, e => e.EventId is >= 1100 and <= 1105);

        var response = await PostAsync(client, "log-burst");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
        var burst = factory.Logs.Entries.Where(e => e.EventId is >= 1100 and <= 1105).ToList();
        Assert.Equal(
            [LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical],
            burst.Select(e => e.Level));
        Assert.All(burst, e => Assert.Contains(runId!, e.Message));
    }

    [Fact]
    public async Task Concurrent_start_is_rejected_and_stop_releases_the_gate()
    {
        using var factory = new SimulatorFactory(settings: new() { ["Simulations:MemoryHoldDuration"] = "00:00:30" });
        using var client = factory.CreateClient();

        var started = await PostAsync(client, "memory-pressure");
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, "cpu-spike")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, "log-burst")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, "runs/0123456789abcdef0123456789abcdef/stop")).StatusCode);

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, $"runs/{runId}/stop")).StatusCode);
        var last = await WaitForIdleAsync(client);

        Assert.Equal(runId, last.GetProperty("runId").GetString());
        Assert.Equal("stopped", last.GetProperty("outcome").GetString());
        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1002 && e.Message.Contains("stop requested"));
        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1301 && e.Message.Contains(runId));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "log-burst")).StatusCode);
    }

    [Fact]
    public async Task Background_cpu_run_completes_at_its_deadline_and_releases_the_gate()
    {
        using var factory = new SimulatorFactory(settings: new() { ["Simulations:CpuSpikeDuration"] = "00:00:00.300" });
        using var client = factory.CreateClient();

        var started = await PostAsync(client, "cpu-spike");
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);

        var last = await WaitForIdleAsync(client);

        Assert.Equal("cpu-spike", last.GetProperty("scenario").GetString());
        Assert.Equal("completed", last.GetProperty("outcome").GetString());
        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1201);
        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1001);
    }

    [Theory]
    [InlineData("slow-response", HttpStatusCode.OK, null)]
    [InlineData("http-500", HttpStatusCode.InternalServerError, "SIMULATED_SERVER_ERROR")]
    [InlineData("dependency-failure", HttpStatusCode.BadGateway, "DEPENDENCY_CONNECTION_REFUSED")]
    [InlineData("dependency-timeout", HttpStatusCode.GatewayTimeout, "DEPENDENCY_TIMEOUT")]
    public async Task Inline_scenarios_return_their_real_status_code_with_a_run_id(
        string scenario,
        HttpStatusCode expectedStatus,
        string? expectedErrorCode)
    {
        using var factory = new SimulatorFactory(settings: new()
        {
            ["Simulations:SlowResponseDelay"] = "00:00:00.200",
            ["Simulations:DependencyTimeout"] = "00:00:00.200",
        });
        using var client = factory.CreateClient();

        var response = await PostAsync(client, scenario);

        Assert.Equal(expectedStatus, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var runId = body.GetProperty("runId").GetString();
        Assert.False(string.IsNullOrEmpty(runId));
        if (expectedErrorCode is not null)
        {
            Assert.Equal(expectedErrorCode, body.GetProperty("errorCode").GetString());
            Assert.Contains(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(runId!) && e.Message.Contains(expectedErrorCode));
        }

        Assert.Contains(factory.Logs.Entries, e => e.EventId == 1001 && e.Message.Contains(runId!));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, "log-burst")).StatusCode);
    }

    [Fact]
    public void Presets_never_exceed_built_in_bounds()
    {
        var presets = SimulationPresets.From(
            new SimulationOptions
            {
                CpuSpikeDuration = TimeSpan.FromHours(1),
                SustainedCpuDuration = TimeSpan.FromHours(1),
                MemoryHoldDuration = TimeSpan.FromHours(1),
                SlowResponseDelay = TimeSpan.FromHours(1),
                DependencyTimeout = TimeSpan.FromHours(1),
            },
            processorCount: 64);

        Assert.Equal(SimulationPresets.MaxCpuSpikeDuration, presets.CpuSpikeDuration);
        Assert.Equal(SimulationPresets.MaxSustainedCpuDuration, presets.SustainedCpuDuration);
        Assert.Equal(SimulationPresets.MaxMemoryHoldDuration, presets.MemoryHoldDuration);
        Assert.Equal(SimulationPresets.MaxSlowResponseDelay, presets.SlowResponseDelay);
        Assert.Equal(SimulationPresets.MaxDependencyTimeout, presets.DependencyTimeout);
        Assert.Equal(2, presets.SustainedCpuWorkers);
        Assert.Equal(1, SimulationPresets.From(new SimulationOptions(), processorCount: 1).SustainedCpuWorkers);
        Assert.Equal(1, SimulationPresets.From(new SimulationOptions(), processorCount: 2).SustainedCpuWorkers);
    }

    private static async Task<string> GetTokenAsync(HttpClient client)
    {
        var state = await client.GetFromJsonAsync<JsonElement>("/api/simulations");
        return state.GetProperty("requestToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path)
    {
        var token = await GetTokenAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/simulations/{path}");
        request.Headers.Add(SimulationEndpoints.AntiforgeryHeaderName, token);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> WaitForIdleAsync(HttpClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var state = await client.GetFromJsonAsync<JsonElement>("/api/simulations");
            if (state.GetProperty("active").ValueKind == JsonValueKind.Null)
            {
                return state.GetProperty("lastResult");
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Simulation did not finish in time.");
    }

    private sealed class SimulatorFactory(
        bool? enabled = null,
        string environment = "Development",
        bool loopbackCaller = true,
        Dictionary<string, string?>? settings = null) : WebApplicationFactory<Program>
    {
        public CapturingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            if (enabled is bool enabledValue)
            {
                builder.UseSetting("Simulations:Enabled", enabledValue ? "true" : "false");
            }

            foreach (var (key, value) in settings ?? [])
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureLogging(logging => logging.AddProvider(Logs));
            if (loopbackCaller)
            {
                builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, LoopbackCallerStartupFilter>());
            }
        }
    }

    // TestServer leaves RemoteIpAddress null; mark callers as loopback to mirror a local browser.
    private sealed class LoopbackCallerStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    public sealed record LogEntry(string Category, LogLevel Level, int EventId, string Message);

    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        // Only simulation events are captured so event-ID assertions cannot collide with framework events.
        private sealed class CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => category == SimulationLog.Category;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    entries.Enqueue(new LogEntry(category, logLevel, eventId.Id, formatter(state, exception)));
                }
            }
        }
    }
}
