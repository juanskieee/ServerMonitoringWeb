# Project Context

Updated: December 13, 2026 (UTC+08:00).

See `AGENTS.md` for development rules, `OPERATIONS.MD` for setup and `DEBUGGING.MD` for diagnostics. This document describes the current implementation and serves as the primary technical reference.

---

# Application and Inventory

- One Windows .NET 8 application hosts both Razor Pages and the monitoring worker.
  Stopping or recycling the application stops monitoring; closing the browser does not.
  Resource collection uses an internal one-shot WMI child process by default. No separate monitoring service is required for ordinary WMI entries; an optional agent may report local metrics for opted-in entries.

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
- `PingIntervalSeconds` supports fractional seconds from 1 through 3600 and defaults to 1 second, matching appsettings.json. The existing PeriodicTimer uses that value directly; slow batches still coalesce missed ticks. Repository appsettings sets WMI details to 5s and per-address timeout to 60s; omitted values default to 10s and 20s respectively. Dashboard polling remains 3000ms. Settings are read at startup.
- Inventory validation uses separate helpers for identity, IP addresses, and optional fields.
  Errors retain their validation order, and non-null entries remain available for display
  even when invalid. Callers check `IsValid` before monitoring or rendering server cards.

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

## Current verification and open issues

- Operator reported srv01, srv02 and srv09 working with the local agent. The original remote WMI access-denied cause remains unconfirmed; WMI is retained for non-agent entries. Ping and metric collection remain independent.
- The operator confirmed IIS acquired the writer lease after a scoped data-directory permission correction. Actual credentials, effective remote authentication policy and approved network path remain operator-owned.
- Runtime validation is operator-owned. No live probes or Windows build performed for this cleanup. The standalone regression project and retired VB/collection prototype are no longer in the active tree. Prior source and safety review remain recoverable in Git history.

---

# Production Safety and Known Limits

- A prior source-based safety review is preserved in Git history; it is not deployment approval. Verify actual inventory, approved network scope, authentication/TLS, endpoint security, least-privilege permissions, backups and runtime/OS support. Do not disable security products or broaden policies to troubleshoot. For approved isolated validation, measure host/child CPU, private bytes, handles, process counts, disk writes and target/provider logs over a representative 24–72 hour soak; no fault injection on production.

- Ping and details use separate awaited batches, each with concurrency four under
  current settings. Slow cycles reduce cadence rather than queue unlimited batches.
- The one-shot collector uses redirected UTF-8 streams, explicit invalid-input exit
  codes, a shared collection deadline for input/exit/output and a five-second cleanup
  wait/drain budget. Output is limited to 256 Ki characters and stderr to 64 Ki
  characters; bounded stderr is discarded. Invalid metric ranges become unavailable.
  Synchronous Windows process start/kill and remote-provider cancellation are not
  guaranteed by that deadline. If direct child exit cannot be confirmed, further
  launches are suspended until host restart. No kill-on-parent-exit ownership exists.
- Optional `WmiHostName` selects one remote WMI attempt by DNS name per eligible
  details cycle, using the configured credentials and packet privacy.
  Ping continues to use inventory IPs. With the field absent, WMI retains
  its IP ordering and fallback, and local WMI is determined by comparing the
  selected normalized IP to local interfaces or loopback. One Connect call is
  made per attempt. If the existing formatted
  CPU counter and weighted processor fallback return invalid/missing data for a
  confirmed local target, the same child samples Windows GetSystemTimes twice
  500ms apart, for a single active processor group only. This uses kernel+user
  minus idle deltas; it does not use the process CPU or assume 0%. Remote targets
  never use host CPU. The local fallback requires the WMI connection to succeed
  and the WMI CPU method to return no usable value; a thrown exception from the
  processor fallback query can bypass it. Missing/invalid readings retain N/A;
  explicit credential rejection from the formatted query is not swallowed.
  Explicit WMI credential
  rejection/lockout suspends that inventory entry until revision changes, it is
  disabled/removed, or the host restarts. Other unsuccessful details attempts get
  a cooldown of max(30 seconds, configured details interval). Alternate IPs
  remain available when WMI uses IPs. State is in-memory and per entry, not per shared account.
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
- No standalone regression test project is present in the current tree.
  Development build verification and authorized runtime checks remain required.
- Dashboard access has no application-enforced authentication requirement. Production
  access control, HTTPS, private data paths, and inventory/deployment/backup ACLs must
  be supplied by the deployment. Plaintext inventory credentials are copied to
  build/publish output.
- Long-running resource use and target-provider impact remain unmeasured.
  No unattended production approval or measured safety score is established. Whole-file writes, repeated remote authentication, stale data, child lifetime, browser traffic and locked-file publishing remain operational risks. Tracked inventory/results and deployment metadata may expose infrastructure; restrict access, review history and rotate exposed secrets under company policy. Removing files from the current tree does not erase history.

---

# Dashboard

## Layout and Scaling

- The dashboard fills exactly `100dvh`, with `100vh` used as a fallback.
- `html`, `body`, and page overflow remain hidden.
- The header occupies the first row and the server grid fills the remaining height.
- Flex and grid descendants use `min-height: 0`.
- Server rows use `minmax(0, 1fr)` so content cannot expand the page vertically.

- At 1920×1080, the layout uses four columns; with eight cards this is two
  equal-height rows. The actual card count comes from the inventory.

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

- In Development, a successful remote WMI collection with usable metrics
  logs the configured username in the browser console. The line describes
  the username submitted by the collector. Windows Security logs identify
  the account accepted by the target. The password is never sent to the browser.
  Local WMI uses the host identity and omits the username diagnostic.

- No visible technical notice panel or refresh-error overlay. The existing card
  response carries Razor-encoded JSON with safe host type/PID, logical file names, monitoring settings, worker state, inventory, storage, freshness and live per-loop/per-entry failure summaries. The browser developer console logs new/changed diagnostics,
  clears and refresh failures/recovery; identical messages are not repeated on
  every three-second refresh. No extra endpoint or polling timer.
- Do not send raw server exception messages, credentials, filesystem paths, raw
  child output or historical CollectionWarning text to the browser. Full
  background collector diagnostics remain in authorized server logs. Current sanitized live warnings and stage failures are also retained in memory by loop/entry, cleared on recovery and pruned for disabled/removed entries; this is not a historical log stream. Browser
  console data is accessible to anyone who can load the dashboard; hiding a
  message from the layout is not access control.
- If refresh fails, the previous cards remain until refresh succeeds; consult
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

- Each card header vertically centers one connectivity status badge beside the
  server identity. Response times appear in the ping log.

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
  utilization with a centered inline SVG and a short message. Online cards
  without metrics use a larger green check-in-circle. Error icons are red, and
  waiting and paused icons are muted.

| Condition | Message and icon | Ping log |
|-----------|------------------|----------|
| Inventory entry disabled, even if saved readings exist | Monitoring Paused; existing pause-in-circle icon | Hidden |
| Enabled, with no ping result yet | Waiting for First Scan; crossed-out Wi-Fi icon | Hidden |
| Online, with no usable CPU, RAM, or drive percentage | Metrics Unavailable; large green check-in-circle | Visible |
| Enabled, ping failed, regardless of credentials or saved metrics | Ping Failed; red cross-in-circle icon matching the paused icon's outline | Visible |

- Only percentages from 0 through 100 are usable. Zero is valid; null, NaN,
  infinity, and out-of-range values do not prevent an empty state. A usable
  partial metric result keeps the active layout.
- Empty cards render no donut, metric labels, or drive placeholders. The server
  identity and connectivity status remain visible. Response times are shown in
  the ping log when available.
- Every error card shows the icon/message and ping log. No error card renders a
  donut, resource labels, or drive information, including servers with credentials
  and saved metrics. Error status/audio depend exclusively on failed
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
  its border blinks. Colors follow the current theme, including while
  switching themes.
  Only a numeric on/off phase is animated; background/border colors resolve from
  the current theme outside the keyframes, so active errors adapt immediately to
  a theme switch without retaining colors from the previous theme.
  All three stay synchronized through refreshes. Reduced motion keeps alerts static.
- Browser layout and live monitoring remain operator-validated.

## Drives

- WMI collects every fixed logical drive (`Win32_LogicalDisk`, `DriveType = 3`).
  Drive names and decimal GB capacities travel in a `Disks` list through collection,
  storage, and rendering; there are no C:/D: fields or assumed drive letters.
- Drives appear in name order in two columns. A single drive spans both columns.
  Additional drives wrap into more rows; the drive area scrolls above 11em to keep
  the dashboard within the viewport.
- On active cards, an empty list displays "Drive information unavailable" without inventing drives.
- Drive capacity labels use decimal TB when total capacity is 1,000 GB or
  more. Used and total capacity share the same display unit. Capacity rows can
  grow when labels wrap within the scrollable drive area. The final word
  "used" is hidden when it wraps below the unit and restored when space allows.
  Refreshes and resizes update this decision for the current label width.
- Each valid drive percentage renders a CSS fill with an accessible meter value.
  A reported drive with missing capacity displays an empty track, N/A, and
  "Capacity unavailable".
- The DISK gauge uses the arithmetic mean of valid per-drive used percentages
  (`ServerSnapshot.DiskUsedPercent`), not capacity-weighted utilization.
  Offline/paused readings remain hidden.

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
  user-validated; refresh and collection cadence are independent.

## Optional local metrics agent

- An enabled inventory entry with `UseAgent: true` uses the authenticated local agent rather than WMI; there is no automatic WMI fallback. Default false preserves existing behavior and revision fingerprints. The central ping and outage history remain authoritative and unchanged.
- `AgentTokens` maps server IDs to separate 64-hex-character shared signing secrets in protected host configuration, read at startup. With no valid token the receiver is disabled. Duplicate tokens are not usable. HTTPS by default; opt-in `AgentAllowHttp: true` permits signed HTTP on an approved private network. Both transports require HMAC-SHA256 over the route ID and exact body; the shared secret is never sent. HTTP does not encrypt metrics or authenticate the receiver, and a captured valid report could be replayed within the timestamp window after an inbox reset. No bearer fallback. Bounded 8 KiB JSON, 5-second read deadline, timestamp and metric validation, per-server latest-only inbox, rejection of old/replayed/overly frequent samples. No inbound listener or remote commands on the agent. A successful response means accepted in memory, not durable storage.
- An independent 5-second agent loop under the existing writer lease persists the latest samples, so slow WMI cannot block it. The dashboard masks agent metrics older than 35 seconds. Restart loses the inbox; a fresh agent report is required. Ping status is not inferred from agent reports. Single-processor-group CPU sampling uses GetSystemTimes; unsupported groups report no CPU instead of a misleading result. RAM and fixed disk usage are local.
- Agent sends a sample after each 5-second delay (plus collection/transmission time); failures back off 30 seconds. No persistent agent history. The agent project is excluded from web compilation/publish and published separately. The Windows service now uses ServiceBase directly, no generic host/DI/logging pipeline; source-generated JSON, workstation GC and memory-conservation setting aim to reduce working set. Same HMAC protocol and timings. One self-contained Windows executable has an interactive setup path (elevation requested only for setup) and a noninteractive SCM path that does not initialize WinForms. Setup selects a server from a private token map, copies itself and only that server's configuration with restricted ACLs, supports same-ID upgrades and service removal, and displays explicit result/error dialogs. Existing service paths without --service remain compatible. The publish target creates a placeholder setupsettings.json only if absent; private settings remain untracked. No real token is shipped in source or binary. Setup includes a local cryptographic 32-byte token generator (masked by default, explicit copy/reveal); it never reads host secrets or registers a server. Setup rejects placeholder .invalid website hosts.
- Operator reported all three pilot agents reporting. See DEBUGGING.MD for the URL, clock skew and inventory opt-in cases. The observed private committed memory was 33.99/37.42 MiB on Windows Server 2012 R2 and 11.51 MiB on Server 2022; comparable uptime and srv09 binary identity remain unverified. No memory leak or OS causation established. Token-generator UI and cleanup builds remain operator-validated. .NET 8 is retained per AGENTS.md; its Microsoft support ended November 10, 2026. Confirm approved OS/runtime compatibility and deployment controls; no new production approval is implied.

## Repository structure

- Web: Program.cs, Models, Services, Pages and wwwroot (custom CSS/JS, audio and active application icon).
- Agent: one separate project containing the service and interactive installer/token generator.
- Documentation: AGENTS.md (rules), CONTEXT.MD (technical behavior), OPERATIONS.MD (deployment/configuration), DEBUGGING.MD (diagnostics).
- Runtime inventory and results are retained in the working tree to avoid losing operator data; do not commit private changes. Logs are excluded from build/publish items and created by the worker when missing. The current cleanup removes unused template libraries, retired prototype files and empty tool manifest; the prior audit is retained in Git history.
