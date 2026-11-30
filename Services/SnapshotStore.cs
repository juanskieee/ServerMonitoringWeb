using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

public sealed class SnapshotStore(
    ResultStore store,
    MonitoringConfiguration configuration,
    MonitoringOptions options,
    ILogger<SnapshotStore> logger)
{
    private readonly ResultStore _store = store;
    private readonly MonitoringConfiguration _configuration = configuration;
    private readonly ILogger<SnapshotStore> _logger = logger;

    public string? StorageError { get; private set; }
    public string? FreshnessWarning { get; private set; }

    public IReadOnlyList<ServerSnapshot> GetAll()
    {
        StorageError = null;
        FreshnessWarning = null;

        try
        {
            // The dashboard only displays enabled servers.
            // Disabled servers are rendered directly from configuration.
            var enabledServers =
                _configuration.Servers
                    .Where(server => server.Enabled)
                    .ToList();

            if (enabledServers.Count == 0)
            {
                return [];
            }

            var snapshots = _store.ReadLatest(enabledServers);
            var now = DateTimeOffset.UtcNow;
            var agentIds = enabledServers.Where(server => server.UseAgent)
                .Select(server => server.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Even if the worker stops, expired agent readings must not look current.
            snapshots = snapshots.Select(snapshot =>
                agentIds.Contains(snapshot.ServerId) &&
                (snapshot.LastMetricsUtc is not { } timestamp || now - timestamp > AgentInbox.Freshness)
                    ? snapshot with { CpuPercent = null, RamPercent = null, Disks = [] }
                    : snapshot).ToList();
            var batches = Math.Ceiling((double)enabledServers.Count / options.MaxConcurrentChecks);
            var maxAddresses = enabledServers.Max(server => server.IpAddresses.Length);
            var pingLimit = TimeSpan.FromSeconds(Math.Max(60,
                3 * (options.PingIntervalSeconds + batches * options.PingTimeoutMilliseconds / 1000.0)));
            var metricsLimit = TimeSpan.FromSeconds(Math.Max(60,
                3 * (options.DetailsIntervalSeconds + batches * maxAddresses * (options.MetricsTimeoutSeconds + 5.0))));
            var stalePing = snapshots.Count(snapshot =>
                snapshot.LastPingUtc is { } last && now - last > pingLimit);
            var staleMetrics = snapshots.Count(snapshot =>
                HasMetrics(snapshot) &&
                (snapshot.LastMetricsUtc is not { } last || now - last > metricsLimit));
            var credentialed = enabledServers.Where(server =>
                server.UseAgent || (!string.IsNullOrWhiteSpace(server.Username) && !string.IsNullOrEmpty(server.Password)))
                .Select(server => server.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unavailable = snapshots.Count(snapshot => snapshot.IsOnline == true &&
                credentialed.Contains(snapshot.ServerId) && !HasMetrics(snapshot));

            var notices = new List<string>();
            if (stalePing > 0)
                notices.Add($"Saved ping readings may be stale for {stalePing} server(s).");
            if (staleMetrics > 0)
                notices.Add($"Resource readings have unknown age or may be stale for {staleMetrics} server(s).");
            if (unavailable > 0)
                notices.Add($"Resource readings unavailable for {unavailable} online server(s); check collection logs.");
            FreshnessWarning = notices.Count == 0 ? null : string.Join(" ", notices);
            return snapshots;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Dashboard read latest results (storage) failed: {Failure}",
                CollectionFailure.Describe(ex));

            StorageError =
                $"Monitoring results are currently unavailable: {CollectionFailure.Describe(ex)}";

            // Fall back to placeholder snapshots so the dashboard
            // remains usable even when storage cannot be read.
            return CreatePendingSnapshots();
        }
    }

    internal static bool HasMetrics(ServerSnapshot snapshot) =>
        snapshot.CpuPercent is >= 0 and <= 100 || snapshot.RamPercent is >= 0 and <= 100 ||
        snapshot.Disks.Any(disk => disk.UsedPercent is >= 0 and <= 100);

    private List<ServerSnapshot> CreatePendingSnapshots()
    {
        var pendingSnapshots =
            _configuration.Servers
                .Where(server => server.Enabled)
                .Select(server =>
                    ServerSnapshot.Pending(
                        server,
                        "Waiting for data collection."))
                .ToList();

        return pendingSnapshots;
    }
}
