# Running and Configuring the Monitor

Updated: November 30, 2026 (Asia/Taipei).

See `CONTEXT.MD` for implementation details and known limitations.
See `AGENTS.md` for development rules and project constraints.

---

# Start and Deploy

Run from the repository root on Windows using .NET 8:

```powershell
dotnet build .\ServerMonitoringWeb.sln --nologo -m:1 -p:UseSharedCompilation=false
dotnet run --project .\ServerMonitoringWeb.csproj --no-build --launch-profile http
```

The application hosts both:

- Razor Pages dashboard
- Monitoring worker

Stopping or recycling the application stops monitoring. Opening or closing a browser
does not control the worker. The application does not automatically launch a browser;
IIS hosts the dashboard and worker together. Visual Studio may still open a browser
when debugging or publishing, according to its existing profile settings.

## IIS Deployment

Configure:

- AlwaysRunning
- Application preload
- Appropriate idle timeout settings

Grant the application identity:

- Read access to inventory files
- Write access to the configured data directory

Run only one application instance per data root. An upgraded worker acquires an
exclusive collector.lock handle. Never delete the file while monitoring; a
remaining file does not mean a worker owns the handle. The pool requires Modify
access to the data root (including the lock), not write access to the entire site.
If the dashboard reports lease contention, verify another collector is not
running. The worker retries storage/lease initialization every 15 seconds; a
corrupt results file is preserved for approved recovery from backup.

### When collection only works with the manual EXE

Do not run the standalone host alongside IIS: they compete for the same exclusive
writer lease. The standalone application's listening-on-localhost message is not
proof of IIS worker startup. Open the actual IIS dashboard and F12 > Console:
check Host (HTTP server type and PID), Worker state, Monitoring settings, and
current per-server/loop diagnostics. An IIS in-process server type is distinct
from Kestrel; Kestrel can also be an IIS out-of-process backend, so verify the
actual IIS binding/application/hosting model privately. The console reports
logical file names rather than physical paths and does not expose account names.

Have the authorized operator verify the actual application/pool identity and
effective Modify access on the configured data root (including latest.json,
temporary replacement, History and collector.lock); access to read a file is
not proof of permission to replace it. Use the existing IIS Manager application
and pool settings read-only first; check the actual application path, pool
state, worker lifetime, and existing authorized logs. Do not change shared
pools, authentication policy, target permissions, or restart IIS from this
checklist. A local WMI connection uses the host identity; remote WMI uses the
configured account and still depends on host/target policy. Access denied is
not proof that credentials are wrong. WMI access failures and save failures
require separate investigation. The source does not resolve an external ACL.

### Deployment checklist (operator-owned)

- Confirm the approved destination, Release profile and deletion disabled; keep
  the existing publish workflow. Back up current inventory, appsettings and Logs
  before any copy. Runtime Logs/** is excluded from default build/publish items. Verify the actual publish output and preserve destination runtime files; existing profiles still have deletion disabled.
- Use application-specific approved maintenance for locked binaries; never kill
  shared IIS processes, reset IIS, or purge the production site.
- Verify one monitoring host, dedicated pool identity, read/execute application
  access, read inventory access, Modify data access, and approved WMI permissions.
- Verify IIS/network authentication and TLS, protected inventory/artifacts/backups,
  and repository access under company policy. No automatic ACL or IIS changes.
- Observe saved ping/metrics timestamps and browser-console diagnostics after deployment;
  do not inject failures or launch another collector against production.

### Offline regression checks

Keep the test sources in the development repository. The separate Windows-only
project is not part of the main solution and is excluded from the application's
default build/publish content. It is not required on IIS. Generated test bin/obj
folders may be removed and regenerated.

Latest operator-reported result (November 30, 2026, PR #20): solution build
succeeded in 2.4 seconds; all 26 offline checks passed with no CA1416 warnings.
The browser-console diagnostic change requires a fresh build and browser check.

Run only on the Windows development machine, from the repository root:

```powershell
dotnet build .\ServerMonitoringWeb.sln
dotnet run --project .\Tests\OfflineChecks\OfflineChecks.csproj
```

The checks use synthetic local child processes, injected synthetic WMI results,
documentation-only addresses and an isolated temporary directory. They do not start the monitoring host or
contact production targets. A nonzero exit indicates a failure; do not deploy
until resolved.

## Reading monitoring diagnostics

Use F12 > Console for the current host, worker and safe live warnings/errors, and existing authorized application logs for complete history and physical paths. The stage labels distinguish a probe from storage and child-process failures:

| Log stage | What to inspect |
| --- | --- |
| Inventory load / Inventory failed | Presence, read access, JSON validity and indexed field validation errors; inspect privately |
| Storage initialization | Configured data root, directory existence and effective access |
| Ping collection | Probe exception; routine unsuccessful replies still follow the existing connectivity rules |
| Metrics collection / WMI connection, CPU, RAM, Disks | WMI authorization, provider/query errors or partial metrics |
| WMI CPU sources / Local CPU fallback | Invalid formatted or processor data; local fallback only for a confirmed local single-group machine |
| Collector start / launch configuration | Application binaries, execution permissions, hosting configuration |
| Collector stdin / pipe setup / output read / JSON / exit / stderr | Child process protocol, launch result and exit code; raw output is withheld |
| Collector timeout / cleanup | Per-address deadline, protocol size limit, or bounded cleanup failure; if launches are suspended, confirm child exit before approved restart |
| Read latest results / Save ping results / Save metrics results (storage) | Result file access, locks, valid JSON and disk space; not evidence of target failure |
| History retention (storage) | History directory access and file deletion errors |

Exception type, HRESULT and native Win32 code (if available) are safe diagnostic
fields; server IDs and even sanitized operational logs remain internal. Do not
post raw logs, inventory values, child output or production paths publicly.
Expected host cancellation is not logged as a failed collection. The configured
collection intervals and per-address WMI deadline are unchanged. Child cleanup
has a separate five-second wait/drain budget. Synchronous process start/kill may
exceed it; an unconfirmed child exit suspends further launches for this host.
Investigate privately and confirm no surviving child before an approved restart.

### CPU unavailable while RAM or disk data is present

A successful connection does not guarantee valid CPU counters. The collector first
uses formatted _Total and weighted Win32_Processor readings. If both provide
invalid/missing values for a confirmed local target, it tries a read-only Windows
system-time sample over 500ms. Remote targets never use the monitoring host's CPU.

On the authorized target, a one-time read-only comparison is:

```powershell
Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" |
    Select-Object Name, PercentProcessorTime
Get-CimInstance Win32_Processor |
    Format-Table LoadPercentage, NumberOfLogicalProcessors
```

Interactive results do not prove the IIS identity's provider access. If CPU remains
N/A, inspect the safe WMI CPU sources/local fallback messages and verify the actual
selected address privately. Do not rebuild performance counters, restart WMI or
broaden permissions based solely on N/A. Do not substitute a fake reading.

## Data Storage

Deployment output contains the inventory file.

Preserve:

```text
servers.json
```

With `Monitoring:DataRoot` omitted (the repository default), monitoring data is stored in
`<ProjectRoot>\Logs`, beside `servers.json`. `ProjectRoot` is the application's content root:

```text
<ProjectRoot>\
    servers.json
    Logs\
        latest.json
        History\
            yyyy-MM-dd.metrics.csv
```

The data directory and `History` are created automatically on startup, along with
`latest.json` if it does not exist. Grant the application identity write access to `Logs`
and preserve it during deployments.

To override the data directory, configure an absolute local path:

```json
"Monitoring": {
  "DataRoot": "D:\\MonitoringData"
}
```

This stores `latest.json` directly in `D:\MonitoringData` and CSV files in
`D:\MonitoringData\History`, without an additional `Data` subfolder.
Inventory remains at `<ProjectRoot>\servers.json`.

Startup logs show the resolved paths under `Inventory:`, `Data Directory:`,
`Latest Results:`, and `History Directory:`.

Existing files are not automatically migrated. To retain previous results, stop the
application and copy `latest.json` and `History` from the previous data directory
(formerly `C:\ProgramData\ServerMonitoring\Data` by default) into `Logs` or the configured
data directory before restarting.

### latest.json

Contains:

- Latest merged server snapshot
- Current pair of ping-log entries per server (up to two)

### History

Files use the format:

```text
yyyy-MM-dd.metrics.csv
```

History files use UTC dates and record only observed outage/recovery transitions.
See "Outage History CSV Files" below for the schema, upgrade behavior, and retention.

---

# Managing Inventory

## Edit servers.json

Modify the inventory file in either:

- The repository content root
- The deployed application's content root

The active path is written to startup logs.

Changes are automatically applied:

- On the next monitoring cycle
- On the next dashboard request

Inventory must contain a non-empty top-level `Servers` array.

Example:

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
      "Enabled": true
    }
  ]
}
```

---

## Inventory Rules

### Required

Enabled servers must have:

- Unique ID
- Name
- At least one valid IP address

### Disabled Entries

```json
"Enabled": false
```

Disabled entries:

- Remain in inventory
- Skip ping collection
- Skip metrics collection
- Display as Paused

### Validation

Inventory validation rejects:

- Unknown JSON properties
- Misspelled field names
- Invalid IDs
- Invalid IP addresses
- Duplicate IDs
- Obsolete fields

### Credentials

Credentials are optional.

Behavior:

| Configuration | Result |
|--------------|---------|
| Username missing | WMI skipped |
| Username blank | WMI skipped |
| Password missing | WMI skipped |
| Password empty | WMI skipped |
| Ping available | Ping still runs |

Notes:

- Password whitespace is preserved.
- Credentials remain plain text.
- Inventory must remain outside `wwwroot`.

Supported account formats:

```text
COMPUTER\User
DOMAIN\User
```

JSON requires escaped backslashes:

```json
"Username": "DOMAIN\\User"
```

---

## IP Order

IP ordering is significant.

Collection behavior:

1. All configured IPs are pinged concurrently.
2. The first successful IP wins according to inventory order.
3. Metrics prefer the winning IP.
4. Additional IPs may be attempted when no usable metric data is returned.

WMI may run even when ping fails.

---

## ComputerName

`ComputerName` is optional metadata.

It is not required for connectivity.

Bandwidth collection and the previous:

```json
"NetworkInterface"
```

setting have been removed.

Remove obsolete fields from both:

- Repository inventory
- Deployed inventories

Strict validation rejects unsupported fields.

---

# Server Ordering

Cards remain sorted by existing server IDs.

Preserve:

```text
srv09
```

Do not rename it to:

```text
srv08
```

---

# Monitoring Configuration

## Edit appsettings.json

Modify the `Monitoring` section and restart the application.

If Visual Studio reports a SchemaStore download error while editing
`appsettings.json` or `appsettings.Development.json`, open the affected file and
select **<No Schema Selected>** in the **Schema** dropdown above the JSON editor.
Apply the selection to each affected file. Close and reopen the file if an old
diagnostic remains. This turns off schema-based IntelliSense/validation for that
file; JSON syntax checking and application startup validation remain available.
This is a Visual Studio editor preference, not a project configuration change.
See [Microsoft's JSON editor guidance](https://devblogs.microsoft.com/dotnet/intellisense-for-json-schema-in-the-json-editor/).

Current repository configuration:

| Setting | Value | Purpose |
|----------|----------|----------|
| DataRoot | Omitted; defaults to `<ProjectRoot>\Logs` | Optional monitoring storage directory |
| PingIntervalSeconds | 1 | Ping cycle interval in seconds; fractional values from 1 through 3600 |
| DetailsIntervalSeconds | 10 | Metrics collection interval |
| PingTimeoutMilliseconds | 1000 | Maximum wait per ping |
| MetricsTimeoutSeconds | 20 | Per-address child protocol/exit deadline; separate cleanup budget |
| MaxConcurrentChecks | 4 | Maximum concurrent checks |
| HistoryRetentionDays | 7 | Outage/legacy CSV retention, including today (UTC) |

Monitoring defaults and validation ranges are defined by `MonitoringOptions` in:

```text
Models/Configurations.cs
```

If omitted:

```text
MetricsTimeoutSeconds = 10
```

Repository configuration currently uses:

```text
MetricsTimeoutSeconds = 20
```

---

## Collection Timers

Ping and metrics collection run independently.

Rules:

- Separate timers
- Separate concurrency limits
- Each timer waits for its previous cycle to complete
- Slow metrics collection cannot block ping collection

The former:

```text
StaleAfterSeconds
```

setting remains removed. Freshness thresholds are derived from the current batch
size, address count, concurrency and timeouts; a console diagnostic does not change
connectivity state or generate outage events.

Confirmed invalid credentials/account lockout suspend WMI for the unchanged
inventory entry. Correct the approved inventory configuration; disabling/removing
the entry or restarting clears in-memory suspension. Do not restart merely to
retry known invalid credentials. Other unsuccessful WMI batches wait at least
30 seconds or the configured details interval, whichever is longer. Ping is
unaffected. Shared accounts still require administrator-managed lockout policy.

---

# Dashboard Configuration

## Typography

Edit the typography tokens in:

```text
wwwroot/css/site.css
```

All dashboard text derives from root typography tokens.

Cards do not override font sizes.

| Variable | Usage |
|-----------|---------|
| --font-sm | Labels, IPs, status, ping logs, theme selector |
| --font-base | Body text and spacing baseline |
| --font-md | Server names and drive percentages |
| --font-lg | Dashboard title |
| --font-xl | CPU/RAM/Disk KPI values |

Example:

```css
--font-xl: 1.75rem;
```

Increase to:

```css
--font-xl: 2rem;
```

for larger KPI values.

### Scaling

Root font-size:

- Scales with viewport height
- Caps at 95% browser default size on desktop
- Shrinks proportionally on smaller screens

The two-column layout uses a reduced scale so four rows continue fitting inside the viewport.

Individual components should not be manually resized unless a design change requires it.

---

## Layout Spacing

The primary card spacing token is:

```css
--card-section-gap
```

Example:

```css
--card-section-gap: 0.75rem;
```

This controls spacing between:

- Heading
- Utilization section
- Information section

Badge padding is controlled independently through:

```css
.status
```

and does not affect section spacing.

---

## Color System

Theme tokens are defined in:

```text
wwwroot/css/site.css
```

Dark mode:

```css
:root
```

Light mode:

```css
:root[data-theme="light"]
```

### Shared Semantic Tokens

| Token | Purpose |
|---------|---------|
| --page | Background |
| --surface | Card surface |
| --surface-2 | Secondary panels |
| --line | Borders, guides, tracks |
| --muted | Secondary text |
| --accent | Interactive emphasis |

Component styling derives from these shared tokens.

Cards use:

- 1px borders
- No shadows

Status badges use:

- Tinted backgrounds
- Tinted borders
- No glow effects

---

## Utilization Colors

CPU, RAM, C: donuts, and disk meters share one utilization palette.

Metric-specific utilization colors have been removed.

Current thresholds:

| Usage | State |
|---------|---------|
| 0-44% | Good |
| 45-64% | Elevated |
| 65-79% | Warning |
| 80-89% | High |
| 90-100% | Critical |

`dashboard.js` applies utilization classes using:

```javascript
getUsageState()
```

Design rules:

- Connectivity state remains visually stronger than utilization.
- Healthy utilization remains visually quiet.
- Warning and critical utilization draw attention.
- Missing values use neutral tracks.

### Connector Guides

Connector guides:

- Use neutral `--line`
- Never inherit utilization colors
- Never inherit status colors
- Have no arrowheads
- Render even when metrics are unavailable

---

# Status and Troubleshooting

| State / Symptom | Meaning / Action |
|-----------------|------------------|
| Online | At least one configured IP replied to ping. |
| Error | Ping failed. Verify network reachability from the monitoring host. |
| Checking | No ping result yet. |
| Paused | Inventory entry is disabled. |
| N/A metrics | Check credentials, WMI permissions, and logs. |
| Measurements not updating | Verify worker operation and DataRoot write access. |
| Configuration error | Verify inventory structure, settings, and validation rules. |
| No warning audio | Interact with the page to satisfy browser autoplay policies. |

Additional notes:

- Metrics failures do not affect connectivity.
- Metrics failures do not trigger audio.
- No visible technical notice or refresh-error overlay. Open browser developer tools (F12 > Console) for safe inventory, storage, startup, freshness and refresh diagnostics. New or changed warnings and recovery are logged without repeating identical messages at each refresh. Current safe collector warnings and stage-specific save/read/retention failures are available in the console; raw saved warnings and full log history remain server-side.
- Failures remain available in logs.

---

# Dashboard Behavior

The dashboard displays:

- CPU usage
- RAM usage
- Combined fixed-drive usage
- Disk capacity information
- Ping history

Removed features:

- Bandwidth monitoring
- Last Checked display
- Stale metrics indicators

## Disk Display

Only fixed drives reported by the server appear, in name order.
Drives use two columns; a single drive fills both columns. Additional drives wrap
into more rows, with scrolling inside the drive area when needed.

If no drive information is available, the card shows "Drive information unavailable".
A reported drive without a usable capacity reading shows N/A and an empty track.
The DISK gauge shows combined utilization across drives with valid readings.

After upgrading from the C:/D: format, drive information appears after the next
successful metrics collection. Servers without WMI credentials show no drive list.

---

## Ping Log

The ping log displays:

- Up to two entries, with space reserved for both rows
- Newest first
- On initial load and each successful dashboard refresh: first row immediately,
  second after 1800ms, both hidden at 2700ms. If the next refresh is delayed or
  fails, both return at 3600ms. All displayed logs restart together on the same
  dashboard update. Reduced-motion mode disables the flash.
- Dashboard refresh interval: 3000ms; the visual effect does not delay requests
- Collection interval: 1 second by default; it does not control the animation

Each entry contains:

- UTC+08 timestamp (Taipei)
- Connected / Not connected
- Response time or N/A

`latest.json` stores only the current pair of ping entries for each server.
Each completed ping prepends its observation and keeps the previous newest entry;
the browser animation does not change stored results.

Rules:

- Refreshing the page does not generate ping data.
- Refreshing the page does not append history.
- New stored entries appear only after completed ping checks. Every successful
  refresh replays the displayed pair, even if unchanged; saved timestamps and
  readings remain truthful.
- Missing history displays static placeholders; paused/checking cards omit the log.

---

## Viewport Behavior

The dashboard always remains constrained to the viewport.

At 1920×1080:

- Four columns
- Two rows
- Compact header

Smaller widths:

- Two columns
- Same ordering
- Fixed viewport height

No page scrollbar is used.

---

# Outage History CSV Files

`History/yyyy-MM-dd.metrics.csv` records ping connectivity changes:

```csv
Timestamp,ServerId,ServerName,Event
2026-11-19 14:33:01,srv01,RAIS_SERVER_MACHINE,Offline
2026-11-19 14:41:15,srv01,RAIS_SERVER_MACHINE,Recovered
```

Both timestamps and filenames use UTC. The timestamp is when the ping completed.
Names and IDs are quoted/escaped in actual files for safe CSV use.

| Observed change | CSV event |
|-----------------|-----------|
| Online to Error | Offline |
| Error to Online | Recovered |
| Still Online or still Error | No row |
| First observation (Checking to Online/Error) | No row; establishes the baseline |

Metrics collection never appends history, including successful collections and WMI
failures. A day without state transitions creates no new event file. Dashboard
refreshes do not write history. The `.metrics.csv` filename is retained for compatibility;
new rows contain no CPU or RAM samples.

Keep `latest.json` when restarting or deploying to retain the previous connectivity
state. Deleting it or changing a server's configuration establishes a new baseline
on the next ping. An initially failing server may later record `Recovered` without
an earlier `Offline` row. Paused servers and stopped monitoring provide no observations
during the gap.

When a transition first needs to write into an existing daily file with the old
header, the application preserves that file as
`yyyy-MM-dd.metrics.legacy-<unique-id>.csv` and starts a new event CSV. No manual
conversion is needed. Older daily files retain their original schema; inspect their
headers before importing. Historical metrics are not converted into outage events.

`HistoryRetentionDays` includes today: the default of seven retains today and the
preceding six UTC dates. Cleanup runs after the first completed ping cycle at startup and
once per UTC day, including days without outages. It removes expired dated CSVs,
including preserved legacy files; failed cleanup is retried on the next ping cycle.
Keep separate backups if outage history must outlive that retention period.

If an expected transition is missing, check that the application was running, the
inventory was valid/enabled, and the data directory was writable. See application
logs for storage errors. Two-file persistence is not transactional; interruption
can leave a partial or duplicate event, so inspect the final row after a storage failure.

---

# Monitoring Scope

The monitor performs read-only operations.

Collection methods:

- ICMP
- WMI

The application does not modify target systems.

The current editing session uses a hotspot and cannot validate intranet connectivity.

Runtime network and IIS verification remains the responsibility of the user.


---

# Server 1 local agent pilot (opt-in, approval required)

Do not deploy until the owner approves the new service and authenticated HTTPS
path. Preserve existing inventory, data directory and IIS settings. No changes to
other servers. Never reuse a Windows password as the agent token.

## Development-only validation and publish

```powershell
dotnet build .\ServerMonitoringWeb.sln
dotnet run --project .\Tests\OfflineChecks\OfflineChecks.csproj
dotnet publish .\Agent\ServerMonitoringAgent.csproj -c Release -r win-x64 --self-contained false -o .\artifacts\ServerMonitoringAgent
```

The separate agent requires a supported x64 .NET 8 runtime on the target; verify
OS/runtime compatibility privately. Do not publish the agent into the IIS site.
These build/test commands do not contact monitored targets. Restore may need NuGet.

## Approved configuration and installation

1. Confirm trusted HTTPS to the actual central app, including its virtual path if
   applicable, and that IIS permits the agent's authenticated POST. Do not disable TLS
   verification or broaden site-wide access. If the app is HTTP-only, stop here;
   ask the administrator to provide approved HTTPS and endpoint authorization.
2. Generate a unique cryptographically random 32-byte token using approved secret
   tooling (64 hex characters), distribute privately, and configure central settings
   `AgentPilot:ServerId` = `srv01` and `AgentPilot:Token` = that token via approved
   protected deployment configuration. Never commit it or place it in wwwroot.
3. Copy only the agent publish output into a dedicated administrator-owned directory
   on Server 1. Place a protected `agentsettings.json` beside the executable:
   `{"Agent":{"Endpoint":"https://monitor.example.invalid/api/agent/metrics","Token":"REPLACE_PRIVATELY"}}`.
   Substitute the actual approved endpoint including app path and token. Restrict
   read access to admins and the approved service identity; no Windows passwords.
4. Under the approved application deployment process, set only srv01's `UseAgent`
   to true in the deployed inventory and activate the new central settings. This
   resets its snapshot revision; ping resumes normally and remote WMI for that entry
   stops. Other entries omit UseAgent and retain WMI. Do not modify their passwords.
5. Have the authorized Windows administrator register only the new
   ServerMonitoringAgent Windows Service with the published EXE as its binary,
   automatic startup and a dedicated least-privileged service identity. Do not
   use LocalSystem or a shared administrator account. Grant only required directory
   read/execute and approved logon-as-service rights. Confirm file ACLs and certificate
   trust for that identity before starting. No broad ACL, policy or firewall changes.
6. Start the approved pilot service and observe the existing dashboard after normal
   metrics cycles. CPU/RAM/disk should show real local readings; central ping and
   outage history remain independent. A stopped/expired agent results in unavailable
   metrics after 35s, not a fabricated offline ping. Verify the other servers remain
   unaffected. Inspect the new service's own logs privately; never log the token.

## Rollback

Stop only the new agent service, set srv01 UseAgent false (or remove the property),
and remove the pilot token/server ID from protected central configuration using
the approved deployment procedure. The original WMI path resumes on the next
metrics cycle; its pre-existing remote access issue may remain. Revoke the token
and remove the service/files only with approval. No IIS reset or shared service changes.
