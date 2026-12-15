# Simulations

## Description

Default-on troubleshooting simulator for the app. It produces bounded, real CPU,
memory, latency, error, and dependency-failure signals, with correlated
structured logs, so monitoring and troubleshooting tools can be exercised safely
on a test app.

## Architecture

- **Endpoints** are the entry point. Registration adds options, the runner, and
  antiforgery. Mapping selects an access mode: Development loopback, App
  Service Authentication, or an access key over HTTPS. On deployments without
  one of those methods, only a status route is available. The access filter
  protects all scenario routes, and an antiforgery filter protects every POST.
- **Options** bind the `Simulations` configuration section. They become
  **presets**, the only source of durations, sizes, and worker counts.
  Configuration can shorten presets but never lengthen them.
- **Runner** is a process-wide singleton gate. It allows one active run at a
  time, issues run IDs, links each run's cancellation to host shutdown (and to
  the request for inline scenarios), and keeps only the most recent result.
  Background runs release the gate only after their workload has exited.
- **Workloads** do the actual work: dedicated CPU threads with a monotonic
  deadline, a page-touched memory buffer held for a fixed time, and an
  in-process fake dependency that fails or times out.
- **Log** defines every event as a source-generated message with a stable event
  ID under the `HelloWorld.Simulations` category. Endpoints, runner, and
  workloads all log through it, using the run ID for correlation.
- The diagnostics panel in `wwwroot/index.html` is the client. It reads status
  and the antiforgery token from the GET endpoint, starts scenarios with POST,
  and polls while a background run is active.

## Known Gaps

- Run state is per process. Scale-out instances each have their own gate and
  results, so acceptance checks should run against a single instance.
- The fake dependency makes no outbound calls, so it produces no dependency
  telemetry in APM tools. Add a real outbound call to a controlled test endpoint
  if dependency telemetry is needed.
- When using App Service Authentication, restrict it to approved testers at the
  platform level; the app does not maintain a second allowlist.
