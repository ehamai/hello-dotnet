/**
 * Configures the troubleshooting simulator web app: static diagnostics page, health endpoint,
 * Azure App Service logging, and the opt-in simulation API.
 *
 * Behavior:
 * - Uses the Azure App Service diagnostics provider when hosted in Azure
 * - Serves the static landing page / diagnostics panel and exposes the /healthz endpoint
 * - Maps /api/simulations only when Simulations:Enabled is true and the access guard allows it
 * - Loading the page emits no simulation logs; the six-level log burst is an on-demand action
 */
using HelloWorld.Simulations;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddAzureWebAppDiagnostics();
builder.Services.AddSimulations(builder.Configuration);

var app = builder.Build();

// Serve wwwroot/index.html at "/" and other static assets.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new { status = "healthy" }));

app.MapSimulations();

app.Run();
