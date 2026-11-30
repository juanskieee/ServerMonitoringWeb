# Server Monitoring Web

Windows-based internal server monitoring dashboard built with ASP.NET Core Razor Pages and .NET 8. It combines the web dashboard and background ICMP/WMI monitoring worker in one application.

## Features

- Reachability and response-time monitoring across configured IP addresses.
- Read-only WMI collection of CPU, RAM and fixed-drive utilization using authorized accounts.
- Separate ping and resource collection cycles with bounded concurrency.
- Automatic dashboard refresh, light/dark themes, connectivity warning audio and per-server status.
- JSON snapshots and daily CSV outage/recovery history.
- IIS deployment as one application. No separate Windows Service, browser launcher or browser heartbeat shutdown.

## Requirements

- Windows and .NET 8 SDK for development (Visual Studio or .NET CLI).
- For IIS, the appropriate ASP.NET Core Hosting Bundle/runtime, approved dedicated application pool and access to inventory and monitoring data.
- Authorized access to monitoring targets and approved WMI/DCOM permissions. ICMP success does not establish WMI authorization.

## Getting started

Create a private `servers.json` in the project root using the format below. The live inventory is not included in Git.

```json
{
  "Servers": [
    {
      "Id": "example",
      "Name": "Example server",
      "IpAddresses": ["192.0.2.10"],
      "ComputerName": "EXAMPLE-SERVER",
      "Username": "",
      "Password": "",
      "Enabled": false
    }
  ]
}
```

This example is deliberately paused and uses a documentation-only IP address. Use only administrator-approved targets and accounts. Missing credentials skip WMI but do not disable ping for enabled entries.

From the repository root on an authorized Windows development machine:

```powershell
dotnet build .\ServerMonitoringWeb.sln
dotnet run --project .\ServerMonitoringWeb.csproj --no-build --launch-profile http
```

Open the reported local address. Do not run an additional instance against production data. Closing the browser does not stop collection; stopping the host does.

## Configuration

Repository defaults in `appsettings.json`:

| Setting | Default |
| --- | --- |
| PingIntervalSeconds | 1.5 (fractional seconds supported) |
| DetailsIntervalSeconds | 10 |
| PingTimeoutMilliseconds | 1000 |
| MetricsTimeoutSeconds | 20 (per attempted WMI child, not application shutdown) |
| MaxConcurrentChecks | 4 per loop |
| HistoryRetentionDays | 7 UTC dates, including today |

Inventory reloads each monitoring cycle and dashboard request. Monitoring options are read at startup. See [Operations](Documentation/OPERATIONS.MD) for validation rules and configuration details.

## Data and deployment

| File/directory | Purpose |
| --- | --- |
| servers.json | Private inventory and optional plaintext WMI credentials |
| appsettings.json | Monitoring options and logging |
| Logs/latest.json | Latest merged monitoring results |
| Logs/History/ | Daily Offline/Recovered event CSVs |

The default data directory is Logs beside the application. An absolute local `Monitoring:DataRoot` can override it. History records state transitions, not every metrics sample. Retention runs daily while collection is operating.

The current Visual Studio FolderProfile publishes a framework-dependent Release build to the configured destination with destination deletion disabled. Review the destination privately. Before approved deployment, preserve the existing inventory, configuration and history; publishing can still overwrite inventory and application files. Runtime Logs/** is excluded from default build/publish items; verify output and preserve existing destination data. Use the authorized application-specific maintenance and rollback procedure for locked binaries. Do not delete the site, mirror/purge its data, or reset shared IIS.

IIS hosts the worker and dashboard together; keep exactly one monitoring instance per data root. Upgraded workers acquire an exclusive writer handle and retry startup storage failures without deleting existing results. Use administrator-approved startup/preload and idle settings and verify the actual pool identity has read access to inventory/application files and appropriate Modify access to data. Do not manually launch the host EXE alongside IIS. No extra service installation is required.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Missing inventory or configuration errors | Verify the deployed private inventory and read permissions |
| Read/save results (storage) failed: access denied | Inspect effective data access; this does not establish a target connectivity failure |
| Metrics collection / collector warning | Use the stage and safe HRESULT/native code to distinguish launch, timeout, protocol and WMI failures |
| WMI access denied / metrics unavailable | Verify authorized WMI credentials and process/target permissions |
| Dashboard refreshes but data does not advance | Open F12 > Console for host type/PID, writer-lease state, live per-server collection/save failures, freshness/refresh diagnostics; check authorized worker logs and saved timestamps; HTTP refresh is not monitoring health |
| WMI suspended | Explicit credential rejection/lockout; verify and correct approved inventory, not repeated retries |
| Locked DLL or EXE during publish | Use approved maintenance; do not force a copy or kill shared IIS processes |

## Production safety

Read the [Production Safety Audit](Documentation/PRODUCTION-SAFETY-AUDIT.MD) before deploying. It is a source-based risk assessment, not production approval. Use scoped permissions and existing approved security controls. Do not commit inventory, monitoring data or sensitive infrastructure information; inspect previously tracked artifacts and repository history under company policy. Do not post credentials or raw production logs in public issues.

## Project layout

| Path | Responsibility |
| --- | --- |
| Program.cs | Host startup, one-shot collector entry and service registration |
| Models/ | Inventory configuration and snapshots |
| Services/ | Worker, ICMP/WMI collection and persistence |
| Pages/ | Razor dashboard |
| wwwroot/ | CSS, JavaScript, audio and icons |
| Legacy/ | Original implementation and collection prototypes |
| Documentation/ | Technical context, operations and safety assessment |

## Documentation

- [CONTEXT.MD](Documentation/CONTEXT.MD) — current technical behavior and known limitations.
- [OPERATIONS.MD](Documentation/OPERATIONS.MD) — setup, deployment and troubleshooting.
- [PRODUCTION-SAFETY-AUDIT.MD](Documentation/PRODUCTION-SAFETY-AUDIT.MD) — production risk review and validation criteria.
- [AGENTS.md](Documentation/AGENTS.md) — project rules and verification boundaries.

Run the isolated offline checks documented in Operations on the Windows development machine. Keep the test sources in Git; they are excluded from the application's default build/publish content and are not required on IIS. The operator reported a 2.4-second build and 26/26 passing checks without warnings for PR #20 on November 30, 2026. The subsequent browser-console diagnostic change requires its own build and browser verification. Keep changes focused and retain .NET 8. Build locally before deployment; production runtime validation belongs to the authorized operator.
