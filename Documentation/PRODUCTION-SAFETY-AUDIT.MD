# Production Safety and Server Impact Audit

Reviewed: November 30, 2026 (Asia/Manila).  
Source baseline: `3d10301421f309b4c36b3a49abb43eab2ea381db` (merged PR #15).

**Production decision: conditional supervised internal use; not approved by this audit for unattended 24/7 operation. Overall safety score: 6/10 (engineering judgment, not a measured reliability score). Monitored-server impact: expected Low during healthy normal operation; Moderate during repeated authentication failures, unhealthy providers or duplicate monitoring.**

The current version retains one .NET 8 application, IIS hosting, read-only resource collection, separate ping/details loops and bounded per-loop concurrency. The abandoned desktop browser launcher and heartbeat shutdown have been removed. This addresses an application-controlled shutdown path, not all IIS lifetime, permission or WMI failures. The operator reported normal operation following rollback; that is useful feedback, not an independently verified soak test.

Issue #17 follow-up: targeted reliability changes after the audited baseline add stage-specific diagnostics, connection rejection suspension/cooldown, IP-based locality, freshness notices, bounded child protocol/cleanup waits, exclusive writer ownership and storage startup retry. The load tables below reflect current repository intervals and remain nominal successful-cycle estimates. The source changes are not a new production audit or a revised safety score. No deployment settings changed. On November 30, 2026 the operator reported a successful solution build (3.6 seconds) and 26/26 passing offline checks in [Issue #17](https://github.com/juanskieee/ServerMonitoringWeb/issues/17#issuecomment-7265876822). Four CA1416 warnings in the separate test project prompted an explicit Windows-only assembly annotation; the operator confirmed a 2.4-second build and 26/26 passing checks without warnings in [Issue #17](https://github.com/juanskieee/ServerMonitoringWeb/issues/17#issuecomment-7265972494). The subsequent browser diagnostic presentation change moves safe summaries to the browser console without changing monitoring; its build/browser check and authorized IIS/soak validation remain pending.

The operator subsequently reported IIS monitoring stops unless the standalone EXE runs, along with WMI and storage access denials. Current browser diagnostics distinguish the serving process, writer-lease readiness and live stage failures; runtime Logs/** is excluded from default publishing. No IIS/ACL changes, access grants, process restarts or credential changes are made by this patch. The operator subsequently reported successful IIS writer-lease acquisition after a scoped data-directory ACL correction. WMI authorization and CPU-provider issues remain unresolved, and the deployed fractional interval and unattended reliability remain unverified.

## Scope and evidence limits

Source/configuration review only. Reviewed startup, worker, WMI subprocess and queries, persistence, inventory models, Razor card handler, dashboard refresh, theme, project settings, publish profile and operating documentation. The active production servers.json is not available in Git. Enabled counts, address counts, credentials, target hardware, effective access, production configuration and actual load are unknown. Do not reuse the historical inventory counts from the earlier audit as current values.

No build, application launch, intranet probe, remote WMI query, IIS test, security scan, load test or production change was performed for this update. The later operator-reported build and offline checks validate the development version from PR #19, not the live production deployment or the subsequent annotation change. No new external API/vendor documentation verification or package vulnerability assessment was performed. Examples below are calculated from repository defaults, not telemetry.

## Architecture assessment

- IIS hosts Razor Pages and MonitoringWorker together. Program.cs registers the worker and calls app.Run; no browser heartbeat endpoint, automatic Edge launch or browser-driven Environment.Exit remains. Closing a browser does not stop collection. Stopping or recycling the host still interrupts collection.
- Independent awaited PeriodicTimer loops load inventory and run ping and details batches. Each permits four concurrent server checks by default; slow batches reduce achieved cadence rather than creating an unlimited queue. A pending tick can lead to an immediate next batch.
- All addresses within a ping check are pinged concurrently. Details prefer the last successful ping address, then try other addresses sequentially until any usable metric is returned. Missing credentials skip WMI; WMI can otherwise run even when ping fails.
- Each attempted WMI address uses a separate one-shot child, not an additional service. Credentials travel in redirected stdin JSON rather than arguments; collector mode branches before building the web host. Child isolation is useful for local cleanup, not a guarantee of remote provider cancellation.
- Each result updates a shared JSON snapshot under a process-local semaphore. CSV history records outage/recovery transitions only. Dashboard handlers read saved data, not live targets; extra browser clients do not multiply target probes.

## Current default configuration

| Setting | Value | Interpretation |
| --- | ---: | --- |
| PingIntervalSeconds | 1 | Nominal cadence, per completed batch |
| DetailsIntervalSeconds | 10 | Nominal CPU/RAM/disk batch cadence |
| PingTimeoutMilliseconds | 1000 | Per address ping timeout |
| MetricsTimeoutSeconds | 20 | Child deadline per attempted address; not host shutdown |
| MaxConcurrentChecks | 4 | Independently applied to each loop |
| HistoryRetentionDays | 7 | UTC dates including today |
| Browser refresh | 3000 ms | One scheduled refresh chain per page |
| Browser fetch abort | 8000 ms | Client-side fetch timeout |

Source: [appsettings.json](../appsettings.json), [MonitoringWorker.cs](../Services/MonitoringWorker.cs), [dashboard.js](../wwwroot/js/dashboard.js). Deployed settings can differ.

## Ranked findings

| Priority | Finding and production consequence | Evidence |
| --- | --- | --- |
| High | Explicit connection credential rejection/lockout suspends the affected entry; other unsuccessful batches cool down. Shared accounts, restarts and unclassified errors still pose lockout risk. | ServerCollector.CollectMetricsAsync; WmiCollector.Collect |
| High | Browser-console freshness/unavailable diagnostics now use LastPingUtc and nullable LastMetricsUtc with batch-aware thresholds. Status is intentionally unchanged; successful HTTP refresh is not proof of collection health. | ServerSnapshot; ResultStore.ReadLatest; IndexModel/ServerCard |
| High, deployment-dependent | No application-enforced authentication policy or HTTPS redirect. Production HSTS alone is not access control or a TLS configuration. Inventory contains plaintext credentials and is copied into build/publish output. | Program.ConfigurePipeline; project file; ServerDefinition |
| High, deployment-dependent | The current folder profile targets a network share, with deletion disabled. It may still overwrite inventory/configuration or tracked results, and copying locked running binaries may yield inconsistent deployment. The repository is public and contains tracked historical Logs and legacy configuration. | FolderProfile.pubxml; project file; Git tree |
| Medium | An exclusive file handle guards upgraded writers sharing a data root. Old binaries or different roots can still duplicate polling. | ResultStore.UpdateAsync; OPERATIONS.MD |
| Medium | Worker retries storage initialization and lease acquisition every 15 seconds with a browser-console diagnostic. Malformed latest.json still blocks updates; approved recovery is required, not automatic reset. | MonitoringWorker.ExecuteAsync/RunServerChecksAsync; ResultStore.ReadAll |
| Medium | Protocol reads and cleanup waits are bounded; unconfirmed child exit suspends further launches. Synchronous start/kill and parent death remain outside an absolute lifetime guarantee. | CollectorProcess.RunAsync |
| Medium | Local WMI now uses selected normalized IP and loopback/interface matches; one Connect call. NAT/virtualized topology and effective authorization remain deployment concerns. | WmiCollector.Collect |
| Medium | Whole-file rewrites per result serialize storage operations and scale poorly. Removed IDs are retained. History and snapshot updates are not transactional. | ResultStore.UpdateAsync/AppendHistoryAsync |

## Monitoring host impact

| Resource | Expected behavior and limits |
| --- | --- |
| CPU | Event-driven waits, but continuous inventory reads, JSON serialization, child startup and antivirus scanning create recurring work even with no browser. No CPU quota or measured peak. |
| Memory | Normal active WMI children are limited to four per instance. Per-request rendering and full snapshot serialization allocate transient data. Unbounded retained IDs and uncapped saved result size can grow memory requirements; child output is capped. |
| Handles/processes | Ping, streams, process wrappers, timers and WMI query objects are disposed on normal paths. Exceptional cleanup and parent death may leave surviving children or held resources. |
| Threads/tasks | Two awaited loops, bounded server batches and a single refresh chain; no ordinary unbounded scheduled-task pattern identified. Ping fan-out is per address, not strictly four packets at a time. |
| Disk | Frequent snapshot replacements and conditional history writes. Contention on the shared semaphore can slow both loops. Actual I/O, endurance, log volume and latency are unmeasured. |

No source-based CPU percentage, RAM ceiling or device-wear estimate is defensible without measurements.

## Ping collection and monitored-server traffic

Let A be the total number of configured addresses across enabled entries. At a one-second cadence with all batches completing on schedule, A requests/second, 60A/minute and 86,400A/day are sent. Successful replies add the same number of packets. With one address per enabled server:

| Enabled servers (illustrative) | Requests/s | Requests/min | Requests/day |
| ---: | ---: | ---: | ---: |
| 8 | 8 | 480 | 691,200 |
| 25 | 25 | 1,500 | 2,160,000 |
| 50 | 50 | 3,000 | 4,320,000 |
| 100 | 100 | 6,000 | 8,640,000 |

A hypothetical IPv4 request/reply pair with 32-byte payloads is 120 IP-layer bytes (excluding link, VPN and other overhead). Eight addresses would consume about 0.96 kB/s; 100 about 12 kB/s. Actual bytes were not captured. Ordinary ICMP at this rate is expected to be light for healthy targets, but policy can block/log it and fleet-wide probes can resemble discovery. Four server slots and one-second timeouts mean 100 fully timing-out one-address servers can take roughly 25 seconds per batch plus overhead; no per-second guarantee applies.

## WMI collection and target load

The read-only query set is CPU formatted performance counters (with processor fallback), visible/free physical memory, and fixed logical disk capacity/free space. No target files are scanned, services restarted or remote commands executed by these query paths. Remote connections use inventory credentials, Impersonate and PacketPrivacy; local connections use process identity based on selected normalized IP. One Connect call is made. A confirmed local single-group target with invalid CPU data can use two read-only GetSystemTimes calls 500ms apart within the existing child deadline. This adds a short sampling wait only on that fallback path, no remote queries, and no new dependencies or authorization changes. Production behavior is unverified.

At the current ten-second cadence, one credentialed server with one successful first-address attempt per cycle has the following nominal load:

| Operation | Per minute | Per hour | Per day |
| --- | ---: | ---: | ---: |
| Child/collection attempts | 6 | 360 | 8,640 |
| Three normal WMI queries | 18 | 1,080 | 25,920 |
| Four queries with CPU fallback | 24 | 1,440 | 34,560 |

At 100 credentialed servers, the nominal aggregate is 30–40 queries/s if the host actually sustains that cadence. Exact RPC session/authentication counts and bytes are unknown. Without cooldown, a two-address entry with fast failures on both addresses would nominally attempt 12 children/minute or 17,280/day. The new per-entry cooldown and explicit rejection suspension reduce that failure load. This is not a count of Windows security events; multiple calls and transport behavior can vary.

Expected normal target impact is low for narrow queries on healthy providers, not zero. Repeated failed authentication, provider problems and duplicate monitors can increase target work or affect accounts shared with other applications. Local child termination does not guarantee remote WMI work stops. Consider a 30-second details cadence (one-third of nominal ten-second attempt/query volume) or 60 seconds for fragile targets, after approval. Keep the current four slots initially; cadence alone does not resolve authentication failures.

## Child process isolation

- The 20-second linked deadline is started before launch and covers stdin, exit and normal pipe completion per address. Synchronous launch cannot be interrupted by that token. Two fully timed-out addresses can take about 40 seconds plus cleanup; it is not a total server deadline. The apparent three-second ConnectionOptions timeout should not be relied on as a hard WMI deadline.
- On timeout/cancellation the parent attempts Kill(entireProcessTree:true). Exit wait and drains share a five-second cleanup budget; unconfirmed child exit suspends further launches. Synchronous kill may exceed the wait budget. No job object or independent child watchdog enforces cleanup after abrupt parent exit.
- Both pipes are drained concurrently with character limits (256 Ki stdout, 64 Ki stderr). Bounded stderr is discarded; valid successful JSON determines success. Direct UTF-8 redirected streams avoid console code-page changes; actual IIS behavior still requires operator validation.
- Credentials are supplied via stdin, not the command line, but exist in process memory and dumps. One-shot mode exits after collection; it never registers a second web worker. Keep this isolation separate from the removed browser-launcher logic.

## File system writes, growth, and interruption safety

Let N be the enabled server count and K the number of entries retained in latest.json. Under nominal successful batches, snapshot replacement rate is N/1 + N/10 = 1.1N/second. Each details result (including a credential-skip result) also saves its snapshot. Only a known ping-state change appends an outage CSV row. There is no fixed metrics CSV write rate.

| Enabled servers (illustrative) | Replacements/min | Replacements/hour | Replacements/day | Logical JSON written/day at 1 kB per retained entry, K=N |
| ---: | ---: | ---: | ---: | ---: |
| 8 | 528 | 31,680 | 760,320 | 6.08 GB |
| 25 | 1,650 | 99,000 | 2,376,000 | 59.4 GB |
| 50 | 3,300 | 198,000 | 4,752,000 | 237.6 GB |
| 100 | 6,600 | 396,000 | 9,504,000 | 950.4 GB |

Decimal units; assumed sizes and successful on-schedule cycles, not actual throughput or physical SSD writes. Each replacement writes the full temporary JSON and moves it over latest.json. Retained capacity is the current file, not the sum of all replacements. Full-file serialization scales approximately O(NK), quadratic when K=N. Details and dashboard requests also read the complete file.

History format: Timestamp,ServerId,ServerName,Event. Only Offline and Recovered transitions are written; first observation establishes baseline, and uninterrupted stable connectivity produces no event rows. Existing incompatible daily headers are preserved under legacy filenames. With an illustrative 64 bytes/row, 100 transitions/day would yield about 6.4 kB/day before headers; actual growth depends on outages, not the details interval.

Retention runs after the first successful ping batch and once per UTC day thereafter, including dates with no events. It retains today and six prior dates by default, including dated legacy CSVs. A failed cleanup pass is retried on the next ping cycle. It is a date limit, not a byte quota. Other logs and malformed/future-dated filenames are not controlled by this policy.

The same-directory temporary-file replacement and delete-sharing readers support normal concurrent reads. No durable flush or backup recovery is present. An exclusive file handle protects upgraded writers sharing the same local root. An append failure leaves the old snapshot; a successful append followed by failed replacement can duplicate a history row. Crashes may leave partial CSV data. Invalid JSON blocks further updates; removed IDs persist. Never treat missing observation periods as proof of target downtime.

## Network, security products, and dashboard traffic

Dashboard refresh is approximately once every three seconds per active tab. For C tabs and H transferred bytes per refresh, nominal traffic is C*H/3 bytes/s and 28,800*C*H bytes/day. A hypothetical 50 kB response transfers 1.44 GB/day per continuously refreshing tab, or 14.4 GB/day for ten, excluding headers. The application configures no response compression or rate limiting; IIS/proxy behavior is unverified. Slow requests reduce cadence; an 8-second client abort does not guarantee server-side work stops.

ICMP, DCOM/RPC and authentication activity can generate firewall, endpoint and security logs. Defender, Sophos, FortiGate, Palo Alto and Cisco Firepower policy behavior depends on the actual rules and cannot be inferred from the source. Ask the network/security team to approve the monitor scope, traffic and expected events. Do not disable security products, broaden firewall rules indiscriminately or infer target health from denied traffic.

## Browser runtime

One refresh chain prevents overlapping fetches per tab; a timeout is cleared in finally. The UI reuses cards/SVG nodes where possible, replaces changed fragments and renders the latest ping pair. Theme selection is stored locally; existing audio listeners support autoplay restrictions. No accumulating browser-heartbeat timer remains after PR #15. Refreshes still parse HTML and perform layout work, and the fixed viewport is intended for a small fleet. Source review does not establish browser memory/CPU stability over days or with many cards.

## Failure modes and containment

| Failure | Current behavior / operational response |
| --- | --- |
| Browser closed | No application-driven shutdown; IIS lifetime governs collection. |
| IIS idle/recycle/stop | Worker pauses or stops with host. Configure approved dedicated pool startup/preload and appropriate idle/recycle policy; expect gaps. |
| Invalid/missing inventory | Validation prevents that cycle; the browser console reports safe configuration errors. Restore authorized configuration privately. |
| WMI denied or timeout | Metrics may be missing, partial or stale; repeated attempts remain possible. Review authorized identity and existing logs; do not repeatedly test credentials on production. |
| Storage denied/locked | Initialization retries with a browser-console diagnostic; stage-specific read/save/retention diagnostics distinguish storage errors from probe failures. Inspect effective access and writer ownership. |
| Corrupt results | Reads fail; the browser console reports a safe storage diagnostic, and saves cannot recover automatically. Preserve evidence and restore approved data during maintenance. |
| Competing collectors | Upgraded workers sharing a root contend on the exclusive file handle; stop only the authorized duplicate through approved procedure. Never start the manual EXE alongside IIS against the same data root. |
| Publish over running binaries | File locks or partial updates possible. Use approved application-specific maintenance, backup and rollback. Never delete the entire deployed directory or reset shared IIS. |

## Credential and data security

- Inventory is outside the normal static wwwroot but plaintext credentials are copied during build and publish. Restrict inventory, artifact, backup, dump and data ACLs. A configuration revision is a hash of the full definition including credentials, not secret protection.
- The application does not require authenticated access to dashboard routes. Production access controls and HTTPS must be enforced by the approved IIS/network configuration. HSTS in production does not redirect HTTP or configure TLS.
- The repository is public at review time. Git ignores servers.json, but historical result files are already tracked; a legacy configuration file and an internal publish destination are also tracked. Ignoring a previously tracked file does not remove it or its history. Their sensitive contents have not been reproduced here. Restrict repository access under company policy, review the full history/issue attachments and rotate any actually exposed secrets through approved procedures. A documentation update does not remediate disclosure.
- Razor encodes ordinary inventory values; CSV strings are escaped and formula-leading values prefixed. Logs and output may still reveal infrastructure metadata; avoid sharing raw production logs or credentials publicly.
- DataRoot must be absolute and rejects UNC paths, but that check does not establish a safe nonserved, local physical volume. Verify actual filesystem mapping and ACLs privately.
- No source review substitutes for package/runtime patch review or a deployment security assessment.

## Production risk table

| Area | Risk | Reason |
| --- | --- | --- |
| Monitoring host | Medium | Process churn, residual process-lifetime risks, JSON contention and IIS lifetime |
| Monitored servers | Low normally / Moderate in failures | Read-only probes; repeated authentication/provider and duplicate-monitor risks |
| WMI collection | Medium | Frequent new child attempts, residual shared-account and topology risk |
| Network | Low normally | Small ICMP; unknown RPC/logging overhead and external policies |
| Disk I/O | Medium | Whole-file rewrite per result; conditional High concern at large fleet sizes |
| Browser | Low normally | Bounded refresh structure; long-running performance unmeasured |
| Security | High until controls verified | Plaintext publish copies, public tracked artifacts, access controls unverified |
| Deployment | Medium–High | Live network-share copying, file locking and preservation risks |

## Final decisions

**Unattended 24/7 production approval: not established.** The current code is reasonable for a supervised small internal deployment when permissions, hosting, operational monitoring and security controls are approved. Removal of the browser watchdog is a meaningful improvement, and the current ten-second details cadence and outage-only history reduce overhead compared with the old audit. Neither improvement establishes reliability or safety for every production workload.

**Overall score: 6/10**, retained as a qualitative source-review judgment. Normal read-only collection is not designed to change remote systems. Actual impact can still arise from authentication lockout, provider load, storage errors and duplicate collection.

### Top five risks

1. Repeated invalid/denied authentication and possible shared-account lockout.
2. Stale data presented as current after stopped or failed collection.
3. Plaintext credentials, tracked infrastructure artifacts, and unverified access control.
4. Child failure cleanup and multiple writers without enforceable ownership.
5. Whole-file persistence, storage startup failures and live-publish interruption.

### Top five improvements, preserving the architecture

These are recommendations, not changes in this audit. Prioritize approved operational controls before changing the restored working application.

1. Control repeated authentication failures; add targeted cooldown/backoff only if approved. Consider slower WMI cadence based on measured need.
2. Make monitoring freshness and storage failures distinguishable from target status, with clear last-success times.
3. Confirm access control, HTTPS, least privilege, confidential inventory/publish artifacts and repository policy.
4. Validate single-instance IIS hosting, bound child cleanup, and protect deployment against overlap; retain one-shot collection.
5. Measure JSON I/O; consider batching, size/pruning limits and recoverable snapshots only if justified. Preserve outage-only CSV and daily retention.

### User-run validation needed before approval

- The operator-reported PR #19 development build and offline checks passed. The PR #20 rerun confirmed warning cleanup. Build the browser diagnostic change and verify it in developer tools, then verify the intended publish profile. Use a backup and approved maintenance/rollback plan; preserve inventory and results.
- Observe that ping and resource readings advance through IIS without a manually launched EXE. Inspect existing timestamps and logs privately; dashboard refresh alone is insufficient.
- Confirm dedicated pool identity, read access to inventory, Modify access to DataRoot, approved WMI authorization, single writer, authentication/TLS, runtime patches and endpoint/network policy.
- In an isolated authorized test environment, run a 24–72 hour soak with representative inventory and clients; measure host/child CPU, private bytes, handles, child counts, writes, and target provider/security logs. Test faults only with a dedicated test account and approved isolated fixtures. No invalid-credential injection, disk-full tests, forced restarts, or remote probes on the live production server as part of this audit.

## Evidence index

| Source | Relevant implementation |
| --- | --- |
| [Program.cs](../Program.cs) | Host lifecycle, one-shot mode, DI registration, pipeline |
| [MonitoringWorker.cs](../Services/MonitoringWorker.cs) | ExecuteAsync, RunChecksAsync, RunServerChecksAsync, daily retention |
| [ServerCollector.cs](../Services/ServerCollector.cs) | PingAsync, CollectMetricsAsync |
| [CollectorProcess.cs](../Services/CollectorProcess.cs) | RunAsync, CreateStartInfo |
| [WmiCollector.cs](../Services/WmiCollector.cs) | Collect, CPU/RAM/disk queries, disposal |
| [ResultStore.cs](../Services/ResultStore.cs) | Initialize, ReadAll, SavePingAsync, UpdateAsync, AppendHistoryAsync, DeleteExpiredAsync |
| [DataPaths.cs](../Services/DataPaths.cs) | Inventory and data-root resolution |
| [Configurations.cs](../Models/Configurations.cs) | MonitoringOptions, inventory validation and 1 MiB limit |
| [ServerSnapshot.cs](../Models/ServerSnapshot.cs), [ServerDefinition.cs](../Models/ServerDefinition.cs) | LastPingUtc, resource readings, revision fingerprint |
| [SnapshotStore.cs](../Services/SnapshotStore.cs), [Index.cshtml.cs](../Pages/Index.cshtml.cs) | Read-only dashboard, storage fallback and card state |
| [dashboard.js](../wwwroot/js/dashboard.js), [theme.js](../wwwroot/js/theme.js) | Refresh, DOM updates, audio, theme |
| [appsettings.json](../appsettings.json), [project file](../ServerMonitoringWeb.csproj), [publish profile](../Properties/PublishProfiles/FolderProfile.pubxml), [.gitignore](../.gitignore) | Current defaults, build/publish, tracked-artifact boundary |
| [CONTEXT.MD](CONTEXT.MD), [OPERATIONS.MD](OPERATIONS.MD) | Technical and operating context |

This document supersedes the earlier five-second/continuous CSV audit. It does not authorize production changes.
