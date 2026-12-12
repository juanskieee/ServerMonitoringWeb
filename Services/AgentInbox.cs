using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

// One bounded, latest-only report per configured token. Only the worker writes files.
public sealed class AgentInbox
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(35);
    private readonly Dictionary<string, string> _tokens;
    private readonly Dictionary<string, ReceivedReport> _reports = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private sealed record ReceivedReport(AgentReport Report, string Revision, DateTimeOffset ReceivedUtc);

    public AgentInbox(IConfiguration config)
    {
        AllowHttp = config.GetValue<bool>("AgentAllowHttp");
        var entries = config.GetSection("AgentTokens").GetChildren()
            .Where(entry => entry.Key.Length is > 0 and <= 64 &&
                entry.Key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_') &&
                entry.Value is { Length: 64 } && entry.Value.All(Uri.IsHexDigit))
            .ToArray();
        // Duplicate tokens are not usable: one token must identify exactly one server.
        _tokens = entries.GroupBy(entry => entry.Value!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.OrdinalIgnoreCase);
    }

    internal bool AllowHttp { get; }
    internal bool Configured => _tokens.Count > 0;
    internal bool Matches(ServerDefinition server) =>
        server.Enabled && server.UseAgent && _tokens.ContainsKey(server.Id);

    internal bool CanAuthenticate(string serverId, string authorization) =>
        _tokens.ContainsKey(serverId) && authorization.Length == 74 &&
        authorization.StartsWith("AgentHmac ", StringComparison.Ordinal) &&
        authorization[10..].All(Uri.IsHexDigit);

    internal bool Authenticate(string serverId, string authorization, byte[] payload) =>
        CanAuthenticate(serverId, authorization) &&
        AgentSignature.Verify(_tokens[serverId], serverId, payload, authorization[10..]);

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
            if (_reports.TryGetValue(server.Id, out var previous) &&
                (report.SampleUtc <= previous.Report.SampleUtc ||
                 now - previous.ReceivedUtc < TimeSpan.FromSeconds(4)))
                return false;

            _reports[server.Id] = new(report, server.GetRevision(), now);
            return true;
        }
    }

    internal ServerSnapshot Read(ServerDefinition server, string ipAddress, DateTimeOffset now)
    {
        var pending = ServerSnapshot.Pending(server) with { IpAddress = ipAddress };
        lock (_gate)
        {
            if (!Matches(server) || !_reports.TryGetValue(server.Id, out var received) ||
                received.Revision != server.GetRevision() ||
                now - received.ReceivedUtc > Freshness || now - received.Report.SampleUtc > Freshness ||
                received.Report.SampleUtc > now.AddSeconds(5))
                return pending with { CollectionWarning = "Agent metrics unavailable or stale." };

            var result = pending with
            {
                CpuPercent = received.Report.CpuPercent,
                RamPercent = received.Report.RamPercent,
                Disks = received.Report.Disks,
                LastMetricsUtc = received.Report.SampleUtc
            };
            return SnapshotStore.HasMetrics(result)
                ? result
                : pending with { CollectionWarning = "Agent reported no usable metrics." };
        }
    }
}
