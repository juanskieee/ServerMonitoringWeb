using System.Globalization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ServerMonitoringWeb.Models;
using ServerMonitoringWeb.Services;

namespace ServerMonitoringWeb.Pages;

public sealed class IndexModel(
    SnapshotStore snapshots,
    MonitoringConfiguration configuration,
    MonitoringWorker worker,
    IServer hostServer,
    MonitoringOptions options,
    DataPaths paths)
    : PageModel
{
    public MonitoringConfiguration Configuration { get; } = configuration;

    public IReadOnlyList<ServerCard> Cards { get; private set; } = [];

    // Only explicit, safe summaries cross the browser boundary. Never
    // serialize inventory, saved raw collection warnings or exception objects.
    public IReadOnlyList<BrowserDiagnostic> Diagnostics
    {
        get
        {
            // IIS and the standalone EXE can display the same saved data but
            // run under different process identities and writer-lease states.
            var defaultDataRoot = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(paths.Inventory)!, "Logs");
            var dataRootLabel = paths.DataDirectory.Equals(defaultDataRoot, StringComparison.OrdinalIgnoreCase)
                ? "default Logs" : "configured DataRoot";
            var diagnostics = new List<BrowserDiagnostic>
            {
                new("Host", "info",
                    $"HTTP server: {hostServer.GetType().Name}; process ID: {Environment.ProcessId}."),
                new("Monitoring settings", "info",
                    $"Ping every {options.PingIntervalSeconds}s; metrics every {options.DetailsIntervalSeconds}s; " +
                    $"per-address timeout {options.MetricsTimeoutSeconds}s; concurrency {options.MaxConcurrentChecks} per loop."),
                new("Monitoring files", "info",
                    $"Inventory: servers.json; Data directory: {dataRootLabel}; " +
                    "Latest results: latest.json; History directory: History.")
            };
            if (!Configuration.IsValid)
                diagnostics.Add(new("Inventory", "error",
                    string.Join("\n", Configuration.Errors)));

            if (worker.ExecuteTask is { IsCompleted: true })
                diagnostics.Add(new("Worker state", "error", "Monitoring worker has stopped."));
            else if (worker.StartupWarning is { } startup)
                diagnostics.Add(new("Worker state", "warn", startup));
            else
                diagnostics.Add(new("Worker state", "info", "Monitoring storage initialized and exclusive writer lease acquired; monitoring loops started."));

            diagnostics.AddRange(worker.GetDiagnostics());

            if (snapshots.StorageError is { } storage)
                diagnostics.Add(new("Storage read", "error", storage));

            if (snapshots.FreshnessWarning is { } freshness)
                diagnostics.Add(new("Data freshness", "warn", freshness));

            return diagnostics;
        }
    }

    public void OnGet()
    {
        LoadCards();
    }

    public PartialViewResult OnGetCards()
    {
        LoadCards();

        return Partial(
            "_ServerCards",
            this);
    }

    private void LoadCards()
    {
        Response.Headers.CacheControl = "no-store";

        if (!Configuration.IsValid)
        {
            return;
        }

        // Snapshots are keyed by ServerId so cards can quickly
        // locate their latest saved monitoring result.
        var latestSnapshots =
            snapshots.GetAll()
                .ToDictionary(
                    snapshot => snapshot.ServerId,
                    StringComparer.OrdinalIgnoreCase);

        // IDs are intentionally zero-padded (srv01, srv02, ...).
        // Preserve this order during both initial load and refresh.
        Cards =
        [
            .. Configuration.Servers
                .OrderBy(
                    server => server.Id,
                    StringComparer.OrdinalIgnoreCase)
                .Select(server =>
                {
                    var snapshot =
                        latestSnapshots.GetValueOrDefault(server.Id)
                        ?? ServerSnapshot.Pending(server);

                    return new ServerCard(
                        server,
                        snapshot);
                })
        ];
    }

    public static string Value(
        double? value,
        string format = "F2")
    {
        return value?.ToString(
                   format,
                   CultureInfo.InvariantCulture)
               ?? "N/A";
    }
}

public sealed record ServerCard(
    ServerDefinition Definition,
    ServerSnapshot Snapshot)
{
    // A card is considered an alert only when monitoring is enabled
    // and ping connectivity has failed.
    public bool HasAlert =>
        Definition.Enabled &&
        Snapshot.IsOnline == false;

    public bool HasUsableMetrics =>
        Snapshot.CpuPercent is >= 0 and <= 100 ||
        Snapshot.RamPercent is >= 0 and <= 100 ||
        Snapshot.Disks.Any(disk => disk.UsedPercent is >= 0 and <= 100);

    // Resource readings are only shown when the server is online.
    // Offline and paused cards intentionally hide saved metrics.
    public bool ShowReadings =>
        Definition.Enabled &&
        Snapshot.IsOnline == true;

    public string? EmptyStateMessage
    {
        get
        {
            if (!Definition.Enabled)
            {
                return "Monitoring Paused";
            }

            if (HasAlert)
            {
                return "Ping Failed";
            }

            if (Snapshot.IsOnline is null)
            {
                return "Waiting for First Scan";
            }

            return HasUsableMetrics ? null : "Ping Only - Server Alive";
        }
    }

    public string State =>
        !Definition.Enabled
            ? "Paused"
            : HasAlert
                ? "Error"
                : Snapshot.Status;

    public string StateClass =>
        State.ToLowerInvariant();
}

public sealed record UsageGauge(
    string Label,
    double? Value,
    string Tone,
    int Radius)
{
    // Donut charts only support valid percentages.
    // Invalid, missing, NaN, or out-of-range values become N/A.
    public double? Percent =>
        Value is >= 0 and <= 100 &&
        double.IsFinite(Value.Value)
            ? Value
            : null;

    public string Number =>
        Percent?.ToString(
            "F1",
            CultureInfo.InvariantCulture)
        ?? "N/A";

    // SVG rings use pathLength="100".
    // A value of 100% = offset 0.
    // A value of 0% = offset 100.
    public string Offset =>
        (100 - (Percent ?? 0))
            .ToString(
                "0.###",
                CultureInfo.InvariantCulture);
}
