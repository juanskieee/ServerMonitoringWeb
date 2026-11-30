using System.Security.Cryptography;
using System.Text;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

// One opt-in pilot. The HTTP receiver never writes monitoring files.
public sealed class AgentInbox
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(35);
    private readonly string? _serverId;
    private readonly string? _token;
    private readonly object _gate = new();
    private AgentReport? _report;
    private string? _revision;
    private DateTimeOffset _receivedUtc;

    public AgentInbox(IConfiguration config)
        : this(config["AgentPilot:ServerId"], config["AgentPilot:Token"]) { }

    internal AgentInbox(string? serverId, string? token)
    {
        _serverId = serverId;
        _token = token is { Length: 64 } && token.All(Uri.IsHexDigit) ? token : null;
    }

    internal bool Configured => !string.IsNullOrWhiteSpace(_serverId) && _token is not null;
    internal bool Matches(ServerDefinition server) =>
        Configured && server.Enabled && server.UseAgent &&
        string.Equals(server.Id, _serverId, StringComparison.OrdinalIgnoreCase);

    internal bool Authenticate(string authorization) =>
        Configured && authorization.Length == 71 &&
        authorization.StartsWith("Bearer ", StringComparison.Ordinal) &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(authorization[7..]), Encoding.UTF8.GetBytes(_token!));

    internal static bool IsValid(AgentReport report, DateTimeOffset now)
    {
        static bool ValidPercent(double? value) => value is null or (>= 0 and <= 100);
        if (report.SampleUtc < now.AddSeconds(-30) || report.SampleUtc > now.AddSeconds(5) ||
            !ValidPercent(report.CpuPercent) || !ValidPercent(report.RamPercent) ||
            report.Disks is null || report.Disks.Count > 26)
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in report.Disks)
        {
            if (disk is null || disk.Name is not { Length: 2 } ||
                !char.IsAsciiLetter(disk.Name[0]) || disk.Name[1] != ':' ||
                !names.Add(disk.Name) || disk.SizeGb is not > 0 ||
                disk.FreeGb is not >= 0 || disk.FreeGb > disk.SizeGb ||
                !double.IsFinite(disk.SizeGb.Value) || !double.IsFinite(disk.FreeGb.Value))
                return false;
        }
        return true;
    }

    internal bool TryAccept(ServerDefinition server, AgentReport report, DateTimeOffset now)
    {
        if (!Matches(server) || !IsValid(report, now))
            return false;

        lock (_gate)
        {
            // Reject replay, out-of-order samples and excessive accepted writes.
            if (_report is not null &&
                (report.SampleUtc <= _report.SampleUtc ||
                 now - _receivedUtc < TimeSpan.FromSeconds(5)))
                return false;

            _revision = server.GetRevision();
            _report = report;
            _receivedUtc = now;
            return true;
        }
    }

    internal ServerSnapshot Read(ServerDefinition server, string ipAddress, DateTimeOffset now)
    {
        var pending = ServerSnapshot.Pending(server) with { IpAddress = ipAddress };
        lock (_gate)
        {
            if (!Matches(server) || _report is null || _revision != server.GetRevision() ||
                now - _receivedUtc > Freshness || now - _report.SampleUtc > Freshness)
                return pending with { CollectionWarning = "Agent metrics unavailable or stale." };

            var result = pending with
            {
                CpuPercent = _report.CpuPercent,
                RamPercent = _report.RamPercent,
                Disks = _report.Disks,
                LastMetricsUtc = _report.SampleUtc
            };
            return SnapshotStore.HasMetrics(result)
                ? result
                : pending with { CollectionWarning = "Agent reported no usable metrics." };
        }
    }
}
