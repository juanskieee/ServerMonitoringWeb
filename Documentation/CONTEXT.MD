# Project Context

Updated: November 30, 2026 (Asia/Taipei).

See `AGENTS.md` for development rules and `OPERATIONS.MD` for setup and troubleshooting. This document describes the current implementation and serves as the primary technical reference.

---

# Application and Inventory

- One Windows .NET 8 application hosts both Razor Pages and the monitoring worker.
  Stopping or recycling the application stops monitoring; closing the browser does not.
  The host does not launch a browser or depend on browser heartbeats. The internal
  one-shot WMI collector and its separate metrics timeout remain unchanged.

- `servers.json` in the content root is the only inventory source.
  The worker loads it every collection cycle and the dashboard loads it every request.
  Invalid inventory data stops checks for that cycle and reports configuration errors in the browser console.

- Read the current inventory file when investigating behavior. Do not rely on historical inventory snapshots documented elsewhere.

- Credentials are optional:
  - Missing or blank Username skips WMI collection.
  - Missing or empty Password skips WMI collection.
  - Ping continues normally.
  - Password whitespace is preserved.
  - `Enabled = false` pauses all checks for that server.

- Passwords remain plain text outside `wwwroot`.

- Inventory validation checks:
  - IDs
  - Names
  - IP addresses
  - Optional fields
  - Unknown JSON properties
  - 1 MiB maximum file size

- Inventory files are copied during build and publish and must be preserved during deployment. Runtime Logs/** is excluded from default build/publish items; the worker initializes missing data folders/files without replacing existing results.

- `Models/Configurations.cs` contains `MonitoringOptions`, `MonitoringConfiguration`, and
  `InventoryConfiguration`. Path resolution is defined in `Services/DataPaths.cs`.
- `PingIntervalSeconds` supports fractional seconds from 1 through 3600 and defaults to 1 second, matching appsettings.json. The existing PeriodicTimer uses that value directly; slow batches still coalesce missed ticks. Metrics remain 10s, per-address metrics timeout 20s, and dashboard polling 3000ms. Settings are read at startup.
- Visual Studio's JSON editor may request the external SchemaStore appsettings schema.
  Schema download failures are editor diagnostics; monitoring settings are validated
  independently at application startup. See `OPERATIONS.MD` for the editor setting.
- Inventory validation uses separate helpers for identity, IP addresses, and optional fields.
  Errors retain their validation order, and non-null entries remain available for display
  even when invalid. Callers check `IsValid` before monitoring or rendering server cards.

---

# Optional local agent pilot

- Existing WMI behavior is the default. An inventory entry with `UseAgent: true`
  receives resource metrics from the local agent inbox instead of remote WMI.
  The false/default property is omitted during serialization to preserve old WMI revisions.
- The pilot receiver is disabled unless `AgentPilot:ServerId` and a 64-character
  random hex `AgentPilot:Token` are configured privately on the central host.
  Only that enabled, opted-in entry can accept reports. HTTPS and its bearer token
  are required; the agent never bypasses certificate validation or follows redirects.
  Tokens are deployment secrets, not inventory values or Git content.
- POST /api/agent/metrics accepts only bounded validated CPU/RAM/fixed-drive measurements
  and sample UTC time; no remote commands, credentials or ping state. One latest report
  is held in memory, bound to inventory revision. Replays/out-of-order samples,
  invalid values and accepted reports less than five seconds apart are rejected.
  Sender clock must be synchronized (30s past / 5s future acceptance window).
- Only the existing metrics worker persists the report, under the existing writer
  lease and store lock; HTTP requests never write monitoring files. The dashboard
  masks agent readings older than 35s and the worker reports unavailable/stale data.
  Online/offline still depends solely on central ping. Receiver restart loses its inbox.
- Agent/ServerMonitoringAgent.csproj is a separate Windows .NET 8 worker, excluded
  from the web project's build/publish. It can run as a Windows Service under a
  dedicated least-privileged identity. Local CPU uses existing GetSystemTimes
  single-processor-group guard; memory uses GlobalMemoryStatusEx; fixed drives
  use DriveInfo. It samples approximately every 10s plus collection/send time,
  backs off 30s after send failure and sends no backlog. The HTTP timeout is 5s;
  local OS calls are not guaranteed to finish within that time.
- Pilot only; not enabled or installed by this change. HTTPS binding, certificate
  trust, IIS authorization for the endpoint, restricted secrets, approved network
  path, agent identity and actual Server 1 metrics must be validated by the operator.
  Synthetic inbox tests added; build and runtime validation pending.

---

# Monitoring Storage

- With `Monitoring:DataRoot` omitted, monitoring data defaults to `<ProjectRoot>\Logs`,
  where `ProjectRoot` is the application's content root containing `servers.json`.
- `DataPaths.DataDirectory` is the resolved data root without an additional `Data` subfolder.
- An explicit `Monitoring:DataRoot` overrides the default and must remain an absolute local path.
  For example, `D:\MonitoringData` stores results directly in that directory.
- Inventory always remains at `<ProjectRoot>\servers.json`, including when the data root is overridden.

Default structure:

```text
<ProjectRoot>\
    servers.json
    Logs\
        latest.json
        History\
            yyyy-MM-dd.metrics.csv
```

- `ResultStore.Initialize()` creates the data directory and `History` automatically,
  and creates `latest.json` containing `{}` if it is absent.
- Startup logs report `Inventory`, `Data Directory`, `Latest Results`, and `History Directory` paths.
- Each completed per-server ping or details result reads and rewrites the complete
  `latest.json` file through a same-directory temporary file and replacement move.
  A process-local semaphore serializes snapshot/history writes.
- `History/yyyy-MM-dd.metrics.csv` contains outage transitions only, with columns
  `Timestamp,ServerId,ServerName,Event`. A known Online to Error ping transition
  writes `Offline`; Error to Online writes `Recovered`. Timestamp and filename
  use the completed ping's UTC time (`yyyy-MM-dd HH:mm:ss` for the row).
- Repeated Online/Error results, metrics collection, and dashboard refreshes do not
  append CSV rows. A day without transitions creates no event CSV. WMI failures,
  missing credentials, and CPU/RAM/disk readings do not determine connectivity.
- The previous state comes from `latest.json` under the existing storage lock, so
  restarting preserves the baseline. A missing snapshot or changed configuration
  revision starts at Checking; the first ping establishes state without an event.
  An initially failing server can therefore have a later `Recovered` event without
  a recorded outage start. Paused/removed servers produce no observations; gaps
  while monitoring is stopped or paused cannot be reconstructed.
- History is appended before replacing the prepared latest-results file. An append
  failure leaves the previous snapshot in place so the next ping can retry the
  transition. These two files have no shared transaction: interruption can leave a
  partial CSV row or duplicate an event if history succeeds but snapshot replacement fails.
- On the first event for a date, an existing CSV with an incompatible header is
  preserved as `yyyy-MM-dd.metrics.legacy-<unique-id>.csv` before the new event CSV
  is created. Older dates are left untouched; legacy metrics are not converted
  into inferred outage events. CSV quoting and spreadsheet-formula protection remain.
- Retention runs after the first completed ping batch at startup and once per UTC
  day thereafter, even without transitions. Failed cleanup is retried on the next
  ping cycle. `HistoryRetentionDays` includes today and applies to dated event CSVs,
  old daily CSVs, and preserved legacy CSVs.
- Existing monitoring files are not automatically migrated from the previous location.
- Latest reported developer verification before the browser diagnostic change
  (November 30, 2026, PR #20): the operator reported a successful .NET 8 solution
  build (2.4 seconds), 26/26 offline checks passed and no CA1416 warnings in
  [Issue #17](https://github.com/juanskieee/ServerMonitoringWeb/issues/17#issuecomment-7265972494).
  The operator subsequently verified the IIS host and successful writer-lease acquisition after a scoped data-directory ACL correction. Remaining WMI access denials and a CPU-provider warning are unresolved. The local CPU fallback and updated configuration defaults have synthetic regression checks; the new build, checks and deployed CPU reading still need operator validation. The active inventory is private; the fallback is conditional on the selected address actually being local. No live probes were performed for this change.

---

# Production Safety and Known Limits

- The updated source/configuration audit in `PRODUCTION-SAFETY-AUDIT.MD`
  reviews the restored application after PR #15, current ten-second details cadence,
  three-second dashboard refresh, outage-only history and daily retention. It makes
  no application/configuration changes; no new build, production tests or resource
  measurements were performed. The current production inventory and effective
  deployment controls are not available for verification.
- Ping and details use separate awaited batches, each with concurrency four under
  current settings. Slow cycles reduce cadence rather than queue unlimited batches.
- The one-shot collector uses redirected UTF-8 streams, explicit invalid-input exit
  codes, a shared collection deadline for input/exit/output and a five-second cleanup
  wait/drain budget. Output is limited to 256 Ki characters and stderr to 64 Ki
  characters; bounded stderr is discarded. Invalid metric ranges become unavailable.
  Synchronous Windows process start/kill and remote-provider cancellation are not
  guaranteed by that deadline. If direct child exit cannot be confirmed, further
  launches are suspended until host restart. No kill-on-parent-exit ownership exists.
- Local WMI uses the selected normalized IP against local interface addresses or
  loopback, not ComputerName. One Connect call is made. If the existing formatted
  CPU counter and weighted processor fallback return invalid/missing data for a
  confirmed local target, the same child samples Windows GetSystemTimes twice
  500ms apart, for a single active processor group only. This uses kernel+user
  minus idle deltas; it does not use the process CPU or assume 0%. Remote targets
  never use host CPU. Missing/invalid data retains N/A and safe source-specific
  diagnostics; credential rejection from the formatted query is not swallowed. Explicit WMI credential
  rejection/lockout suspends that inventory entry until revision changes, it is
  disabled/removed, or the host restarts. Other unsuccessful details attempts get
  a cooldown of max(30 seconds, configured details interval); alternate IPs remain
  available. State is in-memory and per entry, not per shared account.
- LastMetricsUtc is nullable and preserves the most recent usable metrics time;
  old JSON remains readable. Browser-console diagnostics flag stale saved ping/metrics,
  unknown metric age and unavailable metrics on credentialed online entries.
  Thresholds allow for batch size, concurrency, address count and timeouts.
  Status, outage history and audio still depend on observed ping state; HTTP
  refresh alone does not establish monitoring health.
- Removed server IDs are not pruned from `latest.json`; malformed results block
  subsequent updates until operator repair. CSV date retention has no byte quota
  and depends on completed ping cycles, valid inventory, and successful file deletion.
- Monitoring diagnostics distinguish inventory, ping collection, metrics collection,
  snapshot read/save, startup storage and history retention failures. Logs use the
  server ID (where applicable), stage, exception type/HRESULT and native Win32
  code when available, rather than arbitrary exception messages or raw inventory
  errors. Collector warnings identify child launch, pipe, exit, timeout, cleanup,
  JSON and WMI stages without printing credentials, addresses or raw child output.
  Inventory validation reports field rules and zero-based entry indices, not raw inventory values or filesystem paths. WMI target identification, local host-identity connection and remote configured-credential connection have distinct stage labels. WMI authentication behavior is unchanged.
- Each upgraded worker holds an exclusive collector.lock file handle in its local
  data root until collection stops. The file itself remains. Storage initialization,
  lease contention and malformed existing JSON are retried every 15 seconds with
  a safe browser-console startup diagnostic; the worker does not collect until ready. It
  never repairs/overwrites malformed JSON automatically. An older binary or a
  different data root can still duplicate polling; retain one-instance operations.
- Offline regression checks live under Tests/ and are excluded from the main
  application's default build/publish content. Keep the test sources in Git for
  future regressions; the test project is not needed at runtime. The operator's
  PR #20 build and 26/26 passing checks are recorded above; production verification
  remains pending.
- Dashboard access has no application-enforced authentication requirement. Production
  access control, HTTPS, private data paths, and inventory/deployment/backup ACLs must
  be supplied by the deployment. Plaintext inventory credentials are copied to
  build/publish output.
- No ordinary unbounded task/listener/handle retention pattern was found, but 24/7
  resource use and target-provider impact remain unmeasured. The audit rates the
  supplied implementation 6/10 and does not approve unattended production operation.

---

# Dashboard

## Layout and Scaling

- The dashboard fills exactly `100dvh`, with `100vh` used as a fallback.
- `html`, `body`, and page overflow remain hidden.
- The header occupies the first row and the server grid fills the remaining height.
- Flex and grid descendants use `min-height: 0`.
- Server rows use `minmax(0, 1fr)` so content cannot expand the page vertically.

- At 1920×1080:
  - Eight cards display in four columns and two equal-height rows.
  - The grid remains fixed within the viewport.

- Below 1280px width:
  - The dashboard uses two columns.
  - Server ordering remains unchanged.
  - Cards compact to fit the viewport rather than switching to a scrolling single-column layout.

- Root typography is defined exclusively in `:root`.
  Typography tokens control:
  - Page title
  - Card headings
  - KPI values
  - Labels
  - Status badges
  - Ping logs
  - Theme controls

- Card-level font overrides are intentionally avoided.

- Root font-size scales using viewport height and is capped at 95% of the browser default size on desktop.

- Both themes define a matching browser `color-scheme`. Light mode supplies darker
  muted text, accent/status colors, utilization strokes, and error borders for
  readable controls, empty states, badges, ping logs, and gauges on light surfaces.

## Browser diagnostics

- No visible technical notice panel or refresh-error overlay. The existing card
  response carries Razor-encoded JSON with safe host type/PID, logical file names, monitoring settings, worker state, inventory, storage, freshness and live per-loop/per-entry failure summaries. The browser developer console logs new/changed diagnostics,
  clears and refresh failures/recovery; identical messages are not repeated on
  every three-second refresh. No extra endpoint or polling timer.
- Do not send raw server exception messages, credentials, filesystem paths, raw
  child output or historical CollectionWarning text to the browser. Full
  background collector diagnostics remain in authorized server logs. Current sanitized live warnings and stage failures are also retained in memory by loop/entry, cleared on recovery and pruned for disabled/removed entries; this is not a historical log stream. Browser
  console data is accessible to anyone who can load the dashboard; hiding a
  message from the layout is not access control.
- Server cards, connectivity states, gauges, ping logs and audio remain unchanged.
  If refresh fails, the previous cards remain until refresh succeeds; consult
  the console rather than assuming the displayed data is current.

---

## Connectivity and Status

Connectivity depends exclusively on ping results.

| Ping State | Dashboard State |
|------------|----------------|
| Successful ping | Online |
| Failed ping | Error |
| No ping result | Checking |
| Disabled entry | Paused |

Additional notes:

- Metrics collection does not affect connectivity status.
- CPU, RAM, and disk readings cannot force a server Offline.
- Collection warnings do not affect connectivity.
- Audio alerts trigger only when one or more servers are in the Error state.

### Status Badges

Status badges are the primary health indicator.

- Online → Success color
- Error → Danger color
- Checking → Accent color
- Paused → Muted color

Implementation principles:

- Tinted backgrounds
- Tinted borders
- No glow effects
- No badge shadows

### Ping Badges

- A green ping badge displays a real response time only for enabled, online servers.
- Error cards retain the original red N/A ping badge with crossed-out signal bars.
- Paused/checking cards and online cards without a response time omit the ping
  badge. Real zero remains a valid `0 ms`.
- A reserved header grid row keeps status badges and heading dividers aligned with
  active cards when the ping badge is absent.

---

## Card Structure

Active server cards contain three primary sections:

1. Heading
2. Utilization
3. Information

Spacing between sections is controlled by:

```css
--card-section-gap
```

### Empty States

- Paused/checking cards and online cards without usable resource readings replace
  utilization with a centered inline SVG and a short message. Icons and messages
  use the existing muted theme color in both themes, except the red icon on
  all error cards.

| Condition | Message and icon | Ping log |
|-----------|------------------|----------|
| Inventory entry disabled, even if saved readings exist | Monitoring Paused; existing pause-in-circle icon | Hidden |
| Enabled, with no ping result yet | Waiting for First Scan; crossed-out Wi-Fi icon | Hidden |
| Online, with no usable CPU, RAM, or drive percentage | Metrics Unavailable; crossed-out Wi-Fi icon | Visible |
| Enabled, ping failed, regardless of credentials or saved metrics | Ping Failed; red cross-in-circle icon matching the paused icon's outline | Visible |

- Only percentages from 0 through 100 are usable. Zero is valid; null, NaN,
  infinity, and out-of-range values do not prevent an empty state. A usable
  partial metric result keeps the active layout.
- Empty cards render no donut, metric labels, or drive placeholders. The server
  identity, connectivity status, and any real online ping time remain visible.
- Every error card shows the icon/message and ping log. No error card renders a
  donut, resource labels, or drive information, including servers with credentials
  and saved metrics. Credential-dependent error presentation and red alert-ring
  rendering have been removed. Error status/audio still depend exclusively on failed
  ping. Recovery without metrics shows Online/Metrics Unavailable; usable metrics
  restore the active layout. Missing credentials alone never cause Error.
- Paused/checking content spans both body rows. Online Metrics Unavailable and
  all error cards keep the ping-log section below the icon/message. Card
  dimensions, header placement, padding, and viewport layout are preserved.
- Refreshes rebuild card content when the gauge/empty-state layout or ping-log
  presence changes. Within a stable layout, headings, empty-state messages and
  ping logs update independently. Active-to-active refreshes preserve SVG nodes.
- Error cards blink their red border and tinted background on an 800ms CSS cycle.
  The same animation supplies the ping-log panel's border color and the icon's
  opacity. The panel keeps its normal theme background throughout the cycle; only
  its border blinks. The crossed-out ping badge's backing matches the animated card
  surface. Colors follow the current theme, including while switching themes.
  Only a numeric on/off phase is animated; background/border colors resolve from
  the current theme outside the keyframes, so active errors adapt immediately to
  a theme switch without retaining colors from the previous theme.
  All three stay synchronized through refreshes. Reduced motion keeps alerts static.
- Verification: one `dotnet build ServerMonitoringWeb.sln --no-restore`, JavaScript
  syntax validation, and source inspection cover the unified error presentation.
  Theme refinements use focused palette/contrast checks and source inspection of
  the numeric-only blink keyframes and theme-dependent color declarations;
  no rebuild is needed for CSS and a static SVG stroke-value change.
  Browser layout and live monitoring remain user-validated; no application,
  collector, intranet probes, or IIS checks were run.

## Drives

- WMI collects every fixed logical drive (`Win32_LogicalDisk`, `DriveType = 3`).
  Drive names and decimal GB capacities travel in a `Disks` list through collection,
  storage, and rendering; there are no C:/D: fields or assumed drive letters.
- Drives appear in name order in two columns. A single drive spans both columns.
  Additional drives wrap into more rows; the drive area scrolls above 11em to keep
  the dashboard within the viewport.
- On active cards, an empty list displays "Drive information unavailable" without inventing drives.
  A reported drive with missing capacity displays N/A and "Capacity unavailable".
- The DISK gauge uses combined used capacity divided by combined total capacity
  across drives with valid readings. Offline/paused readings remain hidden.
- Cached results using the previous C:/D: fields show unavailable drive information
  on otherwise active cards, or an empty state when no resource metrics are usable,
  until the next successful metrics collection supplies the `Disks` list.

## Ping Log

- Each server stores one pair of completed ping checks, newest first.
- Each completed ping prepends the new entry and retains the preceding newest entry,
  forming a rolling latest-two list. Both successful and failed pings follow this behavior.
- Dashboard refreshes run every 3000ms; ping collection defaults to 1000ms.
  Each successful dashboard update replaces every displayed ping list, including
  identical pairs, to restart all flashes together within the same page. This
  applies to active, error and online Metrics Unavailable cards; layout transitions
  may rebuild the card. Saved values and timestamps are never fabricated.
- A finite 3600ms CSS flash runs on initial/new list markup: newest real entry
  visible immediately, second at 1800ms, both hidden at 2700ms, both visible again
  at 3600ms if the next refresh is delayed or fails. The normal 3000ms refresh
  restarts the flash before its final visibility restoration. Placeholder rows
  remain static; visibility preserves layout. Reduced-motion mode disables the
  flash. No new timers, requests, storage changes or deferred data updates.
- The error card, icon, and ping-log panel border retain their synchronized CSS blink.
  The panel background stays steady in both themes.
- Refreshes do not create stored entries or reset a stored pair. Metrics updates
  preserve the pair; only a completed ping result advances it.
- Ping logs are present on active/error cards and online Metrics Unavailable
  cards; paused/checking cards omit them. Browser animation timing remains
  user-validated; refresh and collection cadence are independent. Synthetic DOM
  branch checks cover unchanged and changed list replacement and layout transitions.
