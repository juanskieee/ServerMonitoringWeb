# Server Monitoring — Debugging Guide

Use this runbook for the existing IIS application, central ping/WMI collector, and local Windows agent. Run commands only on authorized machines, with appropriate permissions. Start with read-only checks. Do not post raw configuration, signing tokens, credentials, internal addresses, source names or unfiltered logs in public issues. Replace any exposed secret under the approved rotation procedure. See OPERATIONS.MD for deployment; CONTEXT.MD for architecture.

## 1. Identify the failing layer

| Symptom | First check |
|---|---|
| Dashboard unreachable | IIS site/pool, deployment, HTTP response |
| Online but Metrics Unavailable | Collection warning: WMI versus agent |
| Agent service stopped | Service status and Application log |
| Agent stale while service running | Endpoint, recent agent warnings, IIS POST status |
| HttpRequestException | Full URL, TCP, HTTP, service-context transport |
| HTTP 400 | UTC clock offset, JSON or metrics validation |
| HTTP 401 | Effective per-server secret, HMAC, IIS authentication |
| HTTP 403 | Approved HTTP transport setting or IIS policy |
| HTTP 404 | Application path, enabled inventory, UseAgent, receiver configured |
| HTTP 409 | Old/replayed/too-frequent reports |
| HTTP 413 / 415 / 408 | Body size, JSON content type, request read timeout |
| HTTP 503 | Monitoring storage/worker readiness |
| WMI 0x80070005 | Credentials, authorization, DCOM/WMI namespace access |
| WMI 0x800706BA | RPC reachability, WMI service, approved firewall/network policy |

Status codes above describe the application receiver; IIS/intermediaries can also generate errors. Running service or ping success does not establish accepted metrics. The website masks readings older than 35 seconds; agent failures back off 30 seconds.

## 2. Installed agent configuration, service and recent warnings

Run on the affected target in elevated Windows PowerShell. Enter the actual approved site base URL including the IIS application path, not the metrics route. No secrets printed.

```powershell
& {
    $ErrorActionPreference = 'Stop'
    $id = (Read-Host 'Expected server ID').Trim()
    $base = (Read-Host 'Actual approved website base URL').TrimEnd('/')
    Get-Service ServerMonitoringAgent | Select-Object Name,Status,StartType
    $path = Join-Path $env:ProgramFiles 'ServerMonitoringAgent\agentsettings.json'
    $cfg = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $uri = [Uri]$cfg.Agent.Endpoint
    $expected = [Uri]($base + '/api/agent/metrics/' + $id)
    'Placeholder hostname: ' + $uri.Host.EndsWith('.invalid',[StringComparison]::OrdinalIgnoreCase)
    'Full endpoint correct: ' + ($uri.AbsoluteUri -ieq $expected.AbsoluteUri)
    'Token format valid: ' + ($cfg.Agent.Token -cmatch '^[0-9a-fA-F]{64}$')
    'UTC: ' + [DateTimeOffset]::UtcNow.ToString('o')
    $events = @(Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='ServerMonitoringAgent'; StartTime=(Get-Date).AddMinutes(-5)} -MaxEvents 12 -ErrorAction SilentlyContinue)
    if ($events.Count -eq 0) { 'No recent agent warnings found' }
    foreach ($event in $events) {
        $m = [regex]::Match([string]$event.Message,'Agent report rejected: HTTP \d{3}|Agent sample/send failed: [A-Za-z0-9_.]+|Local metric unavailable: [A-Za-z0-9_.]+|Invalid or unreadable agent configuration|Local disk reading unavailable')
        if ($m.Success) { $event.TimeCreated.ToString('s') + ' ' + $m.Value }
        else { 'Agent event ID: ' + $event.Id }
    }
}

```

If provider-filtered Get-WinEvent fails with "The parameter is incorrect" or no registered manifest provider is found, use the classic Application event source instead. This does not require reading the protected token file:

```powershell
Get-Service ServerMonitoringAgent | Format-List Name,Status,StartType
Get-EventLog -LogName Application -Source ServerMonitoringAgent -After (Get-Date).AddMinutes(-10) -ErrorAction Stop |
    Select-Object -First 12 | ForEach-Object {
        $m = [regex]::Match([string]$_.Message,'Agent report rejected: HTTP \d{3}|Agent sample/send failed: [A-Za-z0-9_.]+|Local metric unavailable: [A-Za-z0-9_.]+|Invalid or unreadable agent configuration|Local disk reading unavailable')
        if ($m.Success) { $_.TimeGenerated.ToString('s') + ' ' + $m.Value }
        else { 'Agent event ID: ' + $_.EventID }
    }
```

An ordinary account may receive access denied when reading installed agentsettings.json. This is expected for the protected secret; use authorized elevated PowerShell or request an administrator. Do not loosen ACLs. An event query failure does not prove there were no warnings.

If URL wrong, edit the external private setupsettings.json, select the existing ID and use Install / Update. Do not uninstall a working agent. Valid token format does not prove matching secrets. If 401, compare the installed token and current effective host token privately; account for environment overrides and previously exposed secrets. Correct only the affected configuration.

## 3. TCP and HTTP connectivity

Run on the affected agent target. Use the installed endpoint only after validating it in section 2. These checks use the administrator session, not LocalService, and do not send a token or metrics.

```powershell
& {
    $cfg = Get-Content -LiteralPath (Join-Path $env:ProgramFiles 'ServerMonitoringAgent\agentsettings.json') -Raw | ConvertFrom-Json
    $uri = [Uri]$cfg.Agent.Endpoint
    $tcp = New-Object Net.Sockets.TcpClient
    try {
        $ar = $tcp.BeginConnect($uri.DnsSafeHost,$uri.Port,$null,$null)
        if (-not $ar.AsyncWaitHandle.WaitOne(5000)) { throw 'TCP timeout' }
        $tcp.EndConnect($ar)
        'TCP: Connected'
    } catch { 'TCP: Failed' }
    finally { $tcp.Close() }
    try {
        $res = Invoke-WebRequest -Uri $uri.AbsoluteUri -Method Get -UseBasicParsing -TimeoutSec 8 -MaximumRedirection 0 -ErrorAction Stop
        'HTTP GET: ' + [int]$res.StatusCode
    } catch {
        if ($_.Exception.Response) { 'HTTP GET: ' + [int]$_.Exception.Response.StatusCode }
        else { 'HTTP GET failed: ' + $_.Exception.GetType().Name }
    }
}

```

GET 405 is expected for the POST-only route. If administrator GET works but the agent fails, investigate LocalService network/proxy behavior with the administrator; do not weaken firewall or authentication.

## 4. HTTP 400: clock and disk checks

Compare target UTC with the HTTP Date header. The receiver accepts samples at most 30 seconds old or 5 seconds ahead; clock skew can cause a healthy service to be rejected. HTTP Date may come from IIS or an intermediary, so verify against the actual host and approved time source.

```powershell
& {
    $cfg = Get-Content -LiteralPath (Join-Path $env:ProgramFiles 'ServerMonitoringAgent\agentsettings.json') -Raw | ConvertFrom-Json
    $uri = [Uri]$cfg.Agent.Endpoint
    $req = [Net.HttpWebRequest]::Create($uri)
    $req.Method = 'GET'
    $req.AllowAutoRedirect = $false
    $req.Timeout = 8000
    $before = [DateTimeOffset]::UtcNow
    $response = $null
    try { $response = $req.GetResponse() }
    catch [Net.WebException] { $response = $_.Exception.Response }
    $after = [DateTimeOffset]::UtcNow
    if ($response) {
        try {
            'GET status: ' + [int]$response.StatusCode
            $date = $response.Headers['Date']
            if ($date) {
                $hostUtc = [DateTimeOffset]::Parse($date,[Globalization.CultureInfo]::InvariantCulture).ToUniversalTime()
                $mid = $before.AddTicks([long](($after-$before).Ticks/2))
                'Target minus HTTP server seconds: ' + [Math]::Round(($mid-$hostUtc).TotalSeconds,2)
                'Request duration seconds: ' + [Math]::Round(($after-$before).TotalSeconds,2)
            } else { 'HTTP Date missing' }
        } finally { $response.Close() }
    } else { 'No HTTP response' }
    foreach ($drive in [IO.DriveInfo]::GetDrives()) {
        try {
            if ($drive.DriveType -ne [IO.DriveType]::Fixed -or -not $drive.IsReady) { continue }
            $size = $drive.TotalSize
            $free = $drive.TotalFreeSpace
            [pscustomobject]@{ Drive=$drive.Name.Substring(0,2); SizePositive=($size -gt 0); FreeValid=($free -ge 0 -and $free -le $size) }
        } catch { 'Local drive unreadable' }
    }
}

```

Check host UTC separately: 

```powershell
[DateTimeOffset]::UtcNow.ToString('o')
Get-Service W32Time | Format-List Name,Status,StartType
w32tm /query /source
w32tm /query /status
(Get-CimInstance Win32_ComputerSystem).PartOfDomain
w32tm /query /configuration
w32tm /query /peers
Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-Time-Service'; StartTime=(Get-Date).AddDays(-2)} -MaxEvents 10 -ErrorAction SilentlyContinue | Select-Object TimeCreated,Id,LevelDisplayName

```

Run time checks on the target too. Review configuration/source names privately. If the configured time source is approved and the server owner authorizes normal synchronization, run on the affected server:

```powershell
w32tm /resync

```

If no time data is available, ask the authorized Windows/domain administrator to restore approved synchronization. Do not manually set the clock or modify NTP/domain/firewall policy blindly. Recheck offset (aim within two seconds), allow normal agent retries, verify fresh readings. Do not relax replay/freshness limits. If clock and disks pass but 400 persists, investigate actual receiver validation and IIS status; administrator drive readings may differ from LocalService.

## 5. Published IIS host: site, pool, inventory and request logs

Run on the published IIS host, not the targets. Use the actual site and dedicated pool names. Do not restart shared IIS or disclose operational settings.

```powershell
Import-Module WebAdministration -ErrorAction Stop
Get-Website | Select-Object Name,State
Get-WebAppPoolState -Name 'ServerMonitoringWebPool'

```

Read effective deployed appsettings and inventory privately. Confirm enabled server ID, UseAgent true, a unique 64-hex token for that ID, approved AgentAllowHttp if needed, and no configuration overrides. Never dump raw files.

Inspect recent W3C access logs by status only. Default per-site logging example; use the actual approved location if logging is customized. A missing module/path or disabled logging is not evidence of absent requests.

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Import-Module WebAdministration
    $siteName = Read-Host 'Actual IIS site name'
    $site = Get-Item -LiteralPath ('IIS:\Sites\' + $siteName)
    $dir = Join-Path ([Environment]::ExpandEnvironmentVariables([string]$site.logFile.directory)) ('W3SVC' + $site.id)
    if (-not (Test-Path -LiteralPath $dir)) { throw 'Site log directory unavailable' }
    $files = @(Get-ChildItem -LiteralPath $dir -Filter '*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 2)
    if ($files.Count -eq 0) { throw 'No site log files found' }
    $cutoff = [DateTime]::UtcNow.AddMinutes(-45)
    $rows = @(foreach ($file in $files) {
        $fields = @()
        foreach ($line in (Get-Content -LiteralPath $file.FullName)) {
            if ($line.StartsWith('#Fields: ')) { $fields = $line.Substring(9).Split(' '); continue }
            if ($line.StartsWith('#') -or $fields.Count -eq 0 -or $line -notmatch '/api/agent/metrics/') { continue }
            $row = $line.Split(' ')
            if ($row.Count -ne $fields.Count) { continue }
            $v = @{}
            for ($i=0; $i -lt $fields.Count; $i++) { $v[$fields[$i]] = $row[$i] }
            if ($v['cs-method'] -ne 'POST' -or $v['cs-uri-stem'] -notmatch '/api/agent/metrics/([A-Za-z0-9_-]+)$') { continue }
            $id = $Matches[1]
            $stamp = [DateTime]::MinValue
            if (-not [DateTime]::TryParseExact(($v['date']+' '+$v['time']),'yyyy-MM-dd HH:mm:ss',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal,[ref]$stamp)) { continue }
            if ($stamp.ToUniversalTime() -lt $cutoff) { continue }
            [pscustomobject]@{ Server=$id; Status=$v['sc-status']; Substatus=$v['sc-substatus']; Win32=$v['sc-win32-status'] }
        }
    })
    if ($rows.Count -eq 0) { 'No matching recent POSTs in inspected logs' }
    else { $rows | Group-Object Server,Status,Substatus,Win32 | Select-Object Count,Name }
}

```

A 204 means accepted in memory, not necessarily persisted. Check dashboard worker readiness, writer lease, inventory revision and freshness. Log buffering can delay entries. Only recycle the dedicated pool when approved host config changes require it. Preserve private inventory, config and history.

## 6. WMI / RPC and access denied

Run read-only service checks locally on affected target; approved connectivity test from published host. Avoid repeated authentication attempts, weakening DCOM permissions, or credential changes without the server administrator.

```powershell
Get-Service Winmgmt | Select-Object Status,StartType
Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version

```

From the published host, where authorized:

```powershell
$target = Read-Host 'Approved WMI target address'
Test-NetConnection -ComputerName $target -Port 135

```

TCP 135 alone does not establish dynamic RPC or WMI namespace access. Inspect recent DCOM/WMI events privately:

```powershell
Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-WMI-Activity/Operational'; StartTime=(Get-Date).AddHours(-1)} -MaxEvents 20 -ErrorAction SilentlyContinue | Select-Object TimeCreated,Id,LevelDisplayName
Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-DistributedCOM'; StartTime=(Get-Date).AddHours(-1)} -MaxEvents 20 -ErrorAction SilentlyContinue | Select-Object TimeCreated,Id,LevelDisplayName
Get-WinEvent -FilterHashtable @{LogName='Security'; Id=4625; StartTime=(Get-Date).AddHours(-1)} -MaxEvents 20 -ErrorAction SilentlyContinue | Select-Object TimeCreated,Id

```

Correlate only approved attempts with target time/source; event absence is not proof of access. Original WMI access denied cause was not established. Agent opt-in is an alternative, not a WMI repair.

## 7. Build, install, removal and memory

On development PC:

```powershell
git status --short
dotnet build .\ServerMonitoringWeb.sln --nologo
dotnet publish .\Agent\ServerMonitoringAgent.csproj -c Release -r win-x64 --self-contained true -o .\artifacts\agent-v3

```

Preserve local operational changes; do not reset or commit live logs/inventory. Agent publish is separate from web build. CS0104 TimeoutException was resolved by qualifying System.TimeoutException. Use a clean output folder; existing private setupsettings.json is not overwritten.

On target:

```powershell
Get-Service ServerMonitoringAgent -ErrorAction SilentlyContinue
Test-Path (Join-Path $env:ProgramFiles 'ServerMonitoringAgent')
Get-Process ServerMonitoringAgent -ErrorAction SilentlyContinue | Select-Object Name,Id,@{N='WorkingSetMB';E={[math]::Round($_.WorkingSet64/1MB,2)}},@{N='PrivateMB';E={[math]::Round($_.PrivateMemorySize64/1MB,2)}}

```

Use external installer for same-ID update/uninstall; inspect explicit result dialog. If deletion pending, close Services and retry after deletion; do not force-remove unknown/recovery files. Measure service process only, after closing setup, under comparable steady-state load. Running does not prove metrics acceptance.

### Compare actual service memory

Run on each target with the setup UI closed. Compare identical binaries, similar uptime and healthy report cadence. The service PID excludes the interactive setup process. If the protected EXE cannot be hashed, ask an authorized administrator rather than changing ACLs.

```powershell
& {
    $s = Get-CimInstance Win32_Service -Filter "Name='ServerMonitoringAgent'"
    if ($s.State -ne 'Running' -or $s.ProcessId -eq 0) { throw 'Agent service not running' }
    $p = Get-Process -Id $s.ProcessId
    $os = Get-CimInstance Win32_OperatingSystem
    $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$($s.ProcessId)"
    $hash = 'Unavailable'
    try { $hash = (Get-FileHash -LiteralPath (Join-Path $env:ProgramFiles 'ServerMonitoringAgent\ServerMonitoringAgent.exe') -Algorithm SHA256 -ErrorAction Stop).Hash } catch {}
    [pscustomobject]@{
        OS = $os.Caption
        OSBuild = $os.BuildNumber
        AgentSHA256 = $hash
        UptimeMinutes = if ($proc.CreationDate) { [math]::Round(((Get-Date)-$proc.CreationDate).TotalMinutes,1) }
        WorkingSetMiB = [math]::Round($p.WorkingSet64/1MB,2)
        PeakWorkingSetMiB = [math]::Round($p.PeakWorkingSet64/1MB,2)
        PrivateMiB = [math]::Round($p.PrivateMemorySize64/1MB,2)
        Threads = $p.Threads.Count
        Handles = $p.HandleCount
    } | Format-List
}
```

Working set is resident memory, peak is a lifetime high-water mark, and private bytes are private committed memory. Compare repeated healthy snapshots; a single snapshot does not establish a leak. Do not force GC, trim working sets, cap memory, or restart solely to reduce a displayed number.

## 8. Confirmed troubleshooting cases

- srv01 and srv02: installed endpoint retained placeholder hostname, causing repeated HttpRequestException and no recent matching POSTs. Correcting the URL and updating same-ID installation restored srv01.
- srv02: after URL correction, HTTP 400 persisted. GET 405, valid fixed-drive readings and approximately -111 seconds clock offset were observed. W32Time reported Free-running System Clock and resync initially failed. Operator subsequently reported recovery; exact remediation not supplied. Clock skew was the leading explanation, not independently confirmed by receiver logs.
- srv09: service installed and reachable; classic Application log reported 401. Operator reported recovery after adding UseAgent true to the published inventory entry. In current source HMAC is checked before inventory matching (an unmatched inventory entry returns 404); the exact cause of earlier 401 was not independently established. Verify all prerequisites (enabled entry, UseAgent true, unique matching host/installer token, correct URL, synchronized clock, running service and fresh dashboard metrics).
- Memory baseline: srv01 and srv02 had identical EXE hashes on Server 2012 R2, private bytes 33.99/37.42 MiB after roughly 45–47 minutes. srv09 (Server 2022) reported 11.51 MiB after 8.9 minutes; hash unavailable. OS, uptime and version differences are confounders; no leak established.
- Both original WMI access denied and RPC unavailability remain separate from local agent reporting. Do not infer root cause from agent success.

Keep this guide updated when new failures are diagnosed. No credentials, production endpoints or raw incident transcripts belong here.
