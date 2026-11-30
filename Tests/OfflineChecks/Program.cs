using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ServerMonitoringWeb.Models;
using ServerMonitoringWeb.Services;

[assembly: SupportedOSPlatform("windows")]

// Synthetic fixture only. Never invokes WMI, pings or starts the web host.
if (args.FirstOrDefault() == "--fixture")
{
    var mode = args.ElementAtOrDefault(1);
    using var input = Console.OpenStandardInput();
    await input.CopyToAsync(Stream.Null);
    using var output = Console.OpenStandardOutput();
    if (mode == "hang")
        await Task.Delay(TimeSpan.FromSeconds(60));
    if (mode == "stderr")
    {
        using var error = Console.OpenStandardError();
        await error.WriteAsync(Encoding.UTF8.GetBytes("synthetic diagnostic"));
    }
    if (mode == "oversize")
        await output.WriteAsync(Encoding.UTF8.GetBytes(new string('x', 300_000)));
    else if (mode == "malformed")
        await output.WriteAsync(Encoding.UTF8.GetBytes("{invalid"));
    else
        await JsonSerializer.SerializeAsync(output, new CollectionMetrics { CpuPercent = 42 });
    return mode == "nonzero" ? 7 : 0;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Run offline checks on Windows.");
    return 1;
}

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException("FAIL: " + description);
    Console.WriteLine("PASS: " + description);
}

static ProcessStartInfo Fixture(string mode)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8
    };
    if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    info.ArgumentList.Add("--fixture");
    info.ArgumentList.Add(mode);
    return info;
}

// Exercise the same configuration binding and validation as web startup.
static MonitoringOptions BindPingInterval(string value)
{
    using var json = new MemoryStream(Encoding.UTF8.GetBytes(
        $"{{\"Monitoring\":{{\"PingIntervalSeconds\":{value}}}}}"));
    var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();
    var options = new MonitoringOptions();
    configuration.GetSection("Monitoring").Bind(options);
    return options;
}

var fractional = BindPingInterval("1.5");
Check(new MonitoringOptions().PingIntervalSeconds == 1 &&
    new MonitoringOptions().MetricsTimeoutSeconds == 20 &&
    fractional.PingIntervalSeconds == 1.5 &&
    TimeSpan.FromSeconds(fractional.PingIntervalSeconds).TotalMilliseconds == 1500 &&
    Validator.TryValidateObject(fractional, new ValidationContext(fractional), null, true),
    "fractional ping interval binds and validates as 1500ms");
var integer = BindPingInterval("1");
Check(integer.PingIntervalSeconds == 1 &&
    Validator.TryValidateObject(integer, new ValidationContext(integer), null, true),
    "existing integer ping interval remains valid");
foreach (var invalid in new[] { "0.99", "3600.01" })
{
    var invalidOptions = BindPingInterval(invalid);
    Check(!Validator.TryValidateObject(invalidOptions, new ValidationContext(invalidOptions), null, true),
        "out-of-range fractional ping interval rejected: " + invalid);
}

Check(CollectionFailure.IsCredentialRejection(0x8007052Eu), "invalid credentials");
Check(CollectionFailure.IsCredentialRejection(0x80070775u), "locked account");
Check(!CollectionFailure.IsCredentialRejection(0x80070005u), "access denied is not invalid credentials");
Check(!CollectionFailure.IsCredentialRejection(0x80041003u), "WMI permission denial is not invalid credentials");
Check(WmiCollector.IsLocalAddress(IPAddress.Parse("::ffff:192.0.2.10"),
    [IPAddress.Parse("192.0.2.10")]), "mapped IPv4 local address");
Check(WmiCollector.IsLocalAddress(IPAddress.Loopback, []), "loopback");
Check(!WmiCollector.IsLocalAddress(IPAddress.Parse("192.0.2.20"),
    [IPAddress.Parse("192.0.2.10")]), "different address remains remote");

// Synthetic CPU times only: do not sample the actual host or contact WMI.
Check(LocalCpu.CalculatePercent((0, 0, 0), (50, 80, 20)) == 50,
    "local CPU uses kernel plus user minus idle");
Check(LocalCpu.CalculatePercent((10, 20, 30), (110, 120, 30)) == 0,
    "local CPU fully idle is valid zero");
Check(LocalCpu.CalculatePercent((10, 20, 30), (10, 70, 80)) == 100,
    "local CPU fully busy");
Check(LocalCpu.CalculatePercent((10, 20, 30), (9, 40, 50)) is null,
    "local CPU rejects regressing counters");
Check(LocalCpu.CalculatePercent((0, 0, 0), (80, 70, 40)) is null,
    "local CPU rejects inconsistent idle and kernel deltas");
Check(LocalCpu.CalculatePercent((10, 20, 30), (10, 20, 30)) is null,
    "local CPU rejects zero elapsed processor time");

// Synthetic pilot messages only; never start an agent or contact a server.
var agentNow = DateTimeOffset.UtcNow;
var agentToken = new string('a', 64);
var agentServer = new ServerDefinition { Id = "pilot", Name = "Pilot", Enabled = true, UseAgent = true };
var inbox = new AgentInbox("pilot", agentToken);
var report = new AgentReport(agentNow, 25, 50, [new DiskMetrics { Name = "C:", SizeGb = 100, FreeGb = 50 }]);
Check(!new AgentInbox(null, null).Configured, "agent receiver disabled by default");
Check(inbox.Authenticate("Bearer " + agentToken) && !inbox.Authenticate("Bearer " + new string('b', 64)), "agent token verification");
Check(!inbox.TryAccept(agentServer with { UseAgent = false }, report, agentNow), "WMI entries reject agent reports");
Check(!inbox.TryAccept(agentServer with { Id = "other" }, report, agentNow), "token restricted to pilot entry");
Check(!inbox.TryAccept(agentServer with { Enabled = false }, report, agentNow), "disabled entry rejects reports");
Check(!AgentInbox.IsValid(report with { CpuPercent = 101 }, agentNow), "agent invalid CPU rejected");
Check(!AgentInbox.IsValid(report with { SampleUtc = agentNow.AddMinutes(-1) }, agentNow), "agent stale sample rejected");
Check(!AgentInbox.IsValid(report with { Disks = [new DiskMetrics { Name = "C:", SizeGb = 1, FreeGb = 2 }] }, agentNow), "invalid disk rejected");
Check(inbox.TryAccept(agentServer, report, agentNow), "valid pilot report accepted");
Check(!inbox.TryAccept(agentServer, report, agentNow.AddSeconds(10)), "agent replay rejected");
Check(!inbox.TryAccept(agentServer, report with { SampleUtc = agentNow.AddSeconds(1) }, agentNow.AddSeconds(1)), "agent rapid repeat rejected");
Check(inbox.Read(agentServer, "192.0.2.10", agentNow).CpuPercent == 25, "agent readings available to worker");
Check(inbox.Read(agentServer, "192.0.2.10", agentNow.AddSeconds(36)).CpuPercent is null, "expired readings not reused");
Check(inbox.Read(agentServer with { Name = "Changed" }, "192.0.2.10", agentNow).CpuPercent is null, "agent report bound to inventory revision");

var valid = await CollectorProcess.RunAsync(Fixture("valid"), "{}", TimeSpan.FromSeconds(10), default);
Check(valid.ExitCode == 0 && CollectorProcess.ParseMetrics(valid.Output).CpuPercent == 42, "valid child JSON");
var withStderr = await CollectorProcess.RunAsync(Fixture("stderr"), "{}", TimeSpan.FromSeconds(10), default);
Check(withStderr.ExitCode == 0 && CollectorProcess.ParseMetrics(withStderr.Output).CpuPercent == 42,
    "bounded stderr does not invalidate valid output");
var nonzero = await CollectorProcess.RunAsync(Fixture("nonzero"), "{}", TimeSpan.FromSeconds(10), default);
Check(nonzero.ExitCode == 7, "nonzero exit is retained");
var malformed = await CollectorProcess.RunAsync(Fixture("malformed"), "{}", TimeSpan.FromSeconds(10), default);
try { CollectorProcess.ParseMetrics(malformed.Output); Check(false, "malformed JSON"); }
catch (CollectorProcessException) { Check(true, "malformed JSON rejected"); }
Check(CollectorProcess.ParseMetrics("{\"CpuPercent\":101,\"RamPercent\":25}").CpuPercent is null,
    "invalid metric range rejected");
try
{
    await CollectorProcess.RunAsync(Fixture("oversize"), "{}", TimeSpan.FromSeconds(3), default);
    Check(false, "output limit");
}
catch (CollectorProcessException ex) { Check(ex.Message.Contains("size limit"), "output limit"); }
var clock = Stopwatch.StartNew();
try
{
    await CollectorProcess.RunAsync(Fixture("hang"), "{}", TimeSpan.FromSeconds(1), default);
    Check(false, "timeout");
}
catch (CollectorProcessException ex)
{
    Check(ex.Message.Contains("timeout") && clock.Elapsed < TimeSpan.FromSeconds(15), "timeout and cleanup");
}
using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
{
    try
    {
        await CollectorProcess.RunAsync(Fixture("hang"), "{}", TimeSpan.FromSeconds(20), cancellation.Token);
        Check(false, "host cancellation");
    }
    catch (OperationCanceledException) { Check(true, "host cancellation"); }
}
Check(!CollectorProcess.LaunchesSuspended, "successful cleanup permits further collection");

var retryServer = new ServerDefinition
{
    Id = "retry-fixture", Name = "Retry fixture", IpAddresses = ["192.0.2.10", "192.0.2.11"],
    Enabled = true, Username = "fixture", Password = "synthetic-not-a-secret"
};
var attempts = 0;
var next = new CollectionMetrics { FailureCode = 0x8007052E };
var retryCollector = new ServerCollector(new MonitoringOptions(), NullLogger<ServerCollector>.Instance,
    (_, _, _, _) => { attempts++; return Task.FromResult(next); });
await retryCollector.CollectMetricsAsync(retryServer, "", default);
await retryCollector.CollectMetricsAsync(retryServer, "", default);
Check(attempts == 1, "credential rejection stops alternate IPs and subsequent retries");
next = new CollectionMetrics { CpuPercent = 50 };
var changed = retryServer with { Password = "another-synthetic-value" };
var refreshed = await retryCollector.CollectMetricsAsync(changed, "", default);
Check(attempts == 2 && refreshed.CpuPercent == 50 && refreshed.LastMetricsUtc is not null,
    "configuration revision resets suspension");
next = new CollectionMetrics { FailureCode = 0x80070005 };
var transient = changed with { Id = "transient-fixture" };
await retryCollector.CollectMetricsAsync(transient, "", default);
await retryCollector.CollectMetricsAsync(transient, "", default);
Check(attempts == 4, "access denial tries configured addresses then cools down");
retryCollector.PruneRetries([]);
next = new CollectionMetrics { CpuPercent = 60 };
await retryCollector.CollectMetricsAsync(transient, "", default);
Check(attempts == 5, "disabled or removed entry clears retry state");

var root = Path.Combine(Path.GetTempPath(), "ServerMonitoringOffline-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var paths = new DataPaths(null, root);
    var store = new ResultStore(paths);
    var server = new ServerDefinition
    {
        Id = "fixture", Name = "Synthetic fixture", IpAddresses = ["192.0.2.10"],
        Enabled = true, Username = "fixture", Password = "synthetic-not-a-secret"
    };
    File.WriteAllText(paths.Inventory, JsonSerializer.Serialize(new { Servers = new[] { server } }));
    var configuration = new MonitoringConfiguration(paths);
    Check(configuration.IsValid, "synthetic inventory");
    store.Initialize();
    var old = DateTimeOffset.UtcNow.AddHours(-2);
    await store.SavePingAsync(server, ServerSnapshot.Pending(server) with
    { IsOnline = true, LastPingUtc = old }, default);
    await store.SaveMetricsAsync(server, ServerSnapshot.Pending(server) with
    { CpuPercent = 42, LastMetricsUtc = old }, default);
    var reader = new SnapshotStore(store, configuration, new MonitoringOptions(),
        NullLogger<SnapshotStore>.Instance);
    var snapshot = reader.GetAll().Single();
    Check(snapshot.IsOnline == true && snapshot.LastMetricsUtc == old &&
        reader.FreshnessWarning?.Contains("stale") == true, "staleness does not change connectivity");
    await store.SaveMetricsAsync(server, ServerSnapshot.Pending(server), default);
    snapshot = store.ReadLatest([server]).Single();
    Check(snapshot.IsOnline == true && snapshot.CpuPercent is null && snapshot.LastMetricsUtc == old,
        "failed details preserve last success time and ping");
    Check(!Directory.EnumerateFiles(paths.HistoryDirectory, "*.csv").Any(),
        "metrics and first ping do not generate outage events");
    await store.SavePingAsync(server, ServerSnapshot.Pending(server) with
    { IsOnline = false, LastPingUtc = DateTimeOffset.UtcNow }, default);
    Check(Directory.EnumerateFiles(paths.HistoryDirectory, "*.csv").Single() is { } history &&
        File.ReadAllText(history).Contains("Offline"), "actual ping transition generates outage event");
    using var lease = new FileStream(Path.Combine(paths.DataDirectory, "collector.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    try
    {
        using var other = new FileStream(lease.Name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Check(false, "exclusive writer handle");
    }
    catch (IOException) { Check(true, "exclusive writer handle"); }
}
finally { Directory.Delete(root, recursive: true); }

Console.WriteLine("Offline checks completed. No monitored server contacted.");
return 0;
