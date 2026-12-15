# Hello World Troubleshooting Simulator — ASP.NET Core (.NET 10)

A small ASP.NET Core web app targeting **.NET 10** for **Azure App Service (Web Apps)**.
Besides a landing page, it includes an opt-in **troubleshooting simulator**. It
deliberately causes bounded, real problems (CPU, memory, latency, errors, and
dependency failures) and writes correlated logs at every level. Use it to see
how monitoring and troubleshooting tools surface each issue.

> ⚠️ Simulations are **disabled by default**. Enable them only locally or on an
> isolated, access-protected test app or slot, never in production.

## Endpoints

| Method | Path                                     | Response                                                     |
| ------ | ---------------------------------------- | ------------------------------------------------------------ |
| GET    | `/`                                      | Landing page and diagnostics panel (`wwwroot/index.html`)    |
| GET    | `/healthz`                               | `{ "status": "healthy" }`; stays responsive during simulations |
| GET    | `/api/simulations`                       | Simulator status, presets, last result, antiforgery token    |
| POST   | `/api/simulations/{scenario}`            | Starts a scenario (see below)                                |
| POST   | `/api/simulations/runs/{runId}/stop`     | Stops the active CPU or memory run                           |

`/api/simulations/*` routes are **not mapped at all** unless simulations are
enabled and the access guard allows them, so they return 404. Every POST needs
the antiforgery token returned by the GET in the `X-CSRF-TOKEN` header, plus
the matching cookie. The diagnostics panel handles this automatically.

## Troubleshooting scenarios

Only **one simulation runs at a time per process**. Starting another while one
is active returns **409**, and nothing is queued. Each run gets a **run ID**,
which the panel shows with a copy button and every related log line includes.
Durations and sizes are fixed presets. No endpoint accepts load parameters.

| Scenario (`{scenario}`)        | What the server does                                                                 | Response | What to look for |
| ------------------------------ | ------------------------------------------------------------------------------------ | -------- | ---------------- |
| CPU spike (`cpu-spike`)        | Busy-loops 1 dedicated thread for 10 s                                               | 202      | Short CPU increase. 1-minute metric aggregation may smooth it out. |
| Sustained CPU (`cpu-sustained`) | Busy-loops up to 2 threads (always leaving one logical core free) for 120 s or until stopped | 202 | Clear CPU plateau in CPU metrics, then recovery |
| Memory pressure (`memory-pressure`) | Allocates and touches a 16 MiB buffer, holds it for 60 s or until stopped, then releases it (no forced GC) | 202 | Bounded memory increase. Working set may not drop immediately. |
| Slow response (`slow-response`) | Delays the request 5 s without blocking a thread                                    | 200 after 5 s | Response-time / latency metrics |
| HTTP 500 (`http-500`)          | Returns a synthetic problem response and logs an Error with an exception             | 500      | Http5xx metric, failed request, Error log with stack trace |
| Dependency failure (`dependency-failure`) | Calls an in-process fake `inventory-api` that fails immediately          | 502      | Failed request plus `DEPENDENCY_CONNECTION_REFUSED` Error log |
| Dependency timeout (`dependency-timeout`) | Calls the fake `inventory-api`, which hangs for 3 s and then times out | 504 after 3 s | Slow failed request plus `DEPENDENCY_TIMEOUT` Error log |
| Emit test logs (`log-burst`)   | Writes exactly one log at Trace, Debug, Information, Warning, Error, and Critical    | 200      | Six log lines sharing one run ID (subject to the sink's level filter) |

CPU and memory runs execute in the background and return the run ID right away.
The panel polls status and offers **Stop**. Runs also stop when the app shuts
down. The fake dependency makes **no network calls**, so it produces failed
requests and logs but no outbound dependency telemetry.

Out of scope by design: unbounded loops or allocations, crashes, restarts,
out-of-memory failures, arbitrary outbound URLs, and changes to real
dependencies.

## Logging

All simulator events use the `HelloWorld.Simulations` category. `appsettings.json`
raises only that category to `Trace`, so framework logs keep their usual
verbosity. Loading the page emits **no** simulator logs. The six-level burst runs
only from the **Emit test logs** button. Events use stable IDs:

| Event IDs | Meaning |
| --------- | ------- |
| 1000–1005 | Lifecycle: started, completed, stopped, failed, rejected (409), stop requested |
| 1100–1105 | On-demand burst: Trace, Debug, Information, Warning, Error, Critical |
| 1200–1201 | CPU worker started (Trace) / finished (Debug) |
| 1300–1301 | Memory buffer allocated / released (Debug) |
| 1400      | Slow-response delay (Debug) |
| 1500      | Synthetic HTTP 500 (Error, with exception) |
| 1600–1602 | Fake dependency call (Debug) / failure (Error) / timeout (Error) |
| 1700–1702 | Startup: simulations disabled / enabled (Warning) / blocked because platform authentication is off (Error) |
| 1800      | Request denied: no access or bad antiforgery token (Warning) |

Messages contain `RunId=<id>` and only preset values. They never include request
bodies or secrets. In Azure, the App Service diagnostics provider
(`AddAzureWebAppDiagnostics`) writes logs only when **App Service logs →
Application logging** is on. Its **Level** setting is a second filter, so set it
to **Verbose** to see Trace and Debug.

## Run locally

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run
```

Then open the URL printed in the console (e.g. `http://localhost:5194`) or:

```bash
curl http://localhost:5194/
```

### Enable the simulator locally

Use the `simulations` launch profile. It runs in `Development`, listens only
on `127.0.0.1`, and sets `Simulations__Enabled=true`:

```bash
dotnet run --launch-profile simulations
```

In `Development`, simulation requests from any non-loopback address get **403**.
Watch CPU and memory in Task Manager, `dotnet-counters monitor -n HelloWorld`,
or a similar tool.

### Run the tests

```bash
dotnet test tests/HelloWorld.Tests
```

The tests use shortened durations, which configuration may lower but never
raise above the presets.

## Enable the simulator on Azure (test app or slot only)

Outside `Development`, the simulator **fails closed**:

- Endpoints are mapped only when `Simulations__Enabled=true` **and** App Service
  Authentication is on (`WEBSITE_AUTH_ENABLED=true`). Otherwise startup logs
  event 1702, and every simulator route returns 404.
- Each request must carry the platform-injected `X-MS-CLIENT-PRINCIPAL-ID`
  header, or it gets **401**. App Service strips client-supplied copies of this
  header when authentication is on. The access boundary is the platform's
  authentication, not hidden UI.

Recommended setup:

1. Use a **dedicated test web app**, or an isolated deployment slot. Prefer its
   own App Service plan, because CPU and memory scenarios consume the plan's
   shared compute.
2. Turn on **Authentication** with Microsoft Entra ID and set unauthenticated
   requests to **HTTP 302 / 401** (not "allow"). Restrict access to approved
   testers, for example by assigning users to the app registration.
3. Add the app setting `Simulations__Enabled` = `true`. On a slot, mark it as a
   **deployment slot setting** so a swap never carries it into production.
4. Turn on **App Service logs → Application logging** with level **Verbose**.
   Optionally, add a diagnostic setting that sends `AppServiceAppLogs` and
   `AppServiceHTTPLogs` to Log Analytics.
5. Run acceptance checks on **one instance**. Run state, caps, and the
   one-at-a-time rule are per process, and the panel shows the instance it
   reached.

### Where to look

- **Metrics:** CPU Percentage (plan) / CPU Time, Memory working set / Private
  bytes, Http5xx, Response Time, Requests.
- **Logs:** Log stream, the filesystem application logs, or
  `AppServiceAppLogs | where ResultDescription has "<runId>"` in Log Analytics.
- **HTTP logs:** `AppServiceHTTPLogs` shows the real 500/502/504 statuses and
  the slow requests.

Caveats: short CPU spikes and the 16 MiB memory signal may fall below
1-minute metric granularity. Log pipelines can add delay or sampling, and the
working set might not fall right after a memory run is released.

### Stop or disable

- Click **Stop** in the panel, or `POST /api/simulations/runs/{runId}/stop`.
  Restarting the app also stops any run.
- Remove `Simulations__Enabled` or set it to `false`, and the routes disappear
  after restart.

## Deploy to Azure Web Apps (manual)

The app uses the default ASP.NET Core hosting model, so it automatically binds to
the port Azure App Service provides — no extra configuration needed.

### Option A — `az webapp up` (simplest)

From the project directory:

```bash
az login

az webapp up \
  --name <your-unique-app-name> \
  --resource-group <your-resource-group> \
  --runtime "DOTNETCORE:10.0" \
  --sku B1 \
  --location <azure-region>
```

`az webapp up` builds, packages, and deploys the app, creating the resource group,
App Service plan, and Web App if they don't already exist.

> If `DOTNETCORE:10.0` isn't yet listed, check available stacks with
> `az webapp list-runtimes --os linux` and use the matching .NET 10 value.

### Option B — publish + zip deploy

```bash
dotnet publish -c Release -o ./publish
cd publish && zip -r ../app.zip . && cd ..

az webapp deploy \
  --name <your-unique-app-name> \
  --resource-group <your-resource-group> \
  --src-path app.zip \
  --type zip
```

After deployment, browse to `https://<your-unique-app-name>.azurewebsites.net/`.
