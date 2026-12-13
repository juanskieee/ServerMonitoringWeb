# Server Monitoring Web

Windows-based internal server monitoring with ASP.NET Core Razor Pages and .NET 8. One web application hosts the dashboard and background ICMP/WMI worker; an optional single-executable Windows agent reports authenticated local CPU, RAM and fixed-drive readings.

## Start

On the authorized Windows development machine:

```powershell
dotnet build .\ServerMonitoringWeb.sln
dotnet run --project .\ServerMonitoringWeb.csproj --no-build --launch-profile http

```

The active inventory is servers.json beside the application. Use only approved targets/accounts; preserve live inventory, appsettings and Logs when publishing. Closing the browser does not stop monitoring. Do not launch another host against production data. The operator validates builds and runtime behavior.

For the optional agent, see the separate publish, token registration and install instructions in Operations. No separate installer executable is needed.

## Structure

| Path | Purpose |
| --- | --- |
| Program.cs | Host startup and isolated one-shot WMI collection |
| Models/ | Configuration, snapshots and metrics contracts |
| Services/ | Ping, WMI, agent receiver, worker and storage |
| Pages/ | Razor dashboard and error page |
| wwwroot/ | Custom CSS/JS, audio and icon |
| Agent/ | Local metrics service, installer and token generator |
| Documentation/ | Rules, current design, operations and debugging |

## Documentation

- [AGENTS.md](Documentation/AGENTS.md) — project rules and verification boundaries.
- [CONTEXT.MD](Documentation/CONTEXT.MD) — technical behavior, architecture and safety limits.
- [OPERATIONS.MD](Documentation/OPERATIONS.MD) — setup, configuration and deployment.
- [DEBUGGING.MD](Documentation/DEBUGGING.MD) — reusable diagnostics and resolved incidents.

## Safety

Keep one monitoring instance per data root, preserve approved IIS/network access controls and review runtime/OS support before deployment. The .NET 8 framework is retained by project requirement; a source review is not production approval. Protect private inventory, token files, results and backups; do not commit live operational changes or publish raw logs/credentials. Previously tracked data and retired source remain in Git history. Review repository access and any exposed secrets under company policy. Runtime data is not a build artifact.
