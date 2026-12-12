using System.Collections.Concurrent;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

public sealed class MonitoringWorker(
    DataPaths paths,
    MonitoringOptions options,
    ResultStore store,
    ServerCollector collector,
    AgentInbox agentInbox,
    ILogger<MonitoringWorker> logger,
    IHostEnvironment environment)
    : BackgroundService
{
    private DateTime? _lastHistoryCleanupDate;
    private volatile string? _startupWarning = "Monitoring worker is starting.";
    public string? StartupWarning => _startupWarning;

    // Retain current safe diagnostics, not arbitrary ILogger output or saved warnings.
    private readonly ConcurrentDictionary<(string Loop, string ServerId, string Kind), BrowserDiagnostic>
        _diagnostics = new();

    public IReadOnlyList<BrowserDiagnostic> GetDiagnostics() =>
        _diagnostics.Values.OrderBy(entry => entry.Category, StringComparer.Ordinal).ToArray();

    private void SetDiagnostic(string loop, string serverId, string kind, string level, string? message)
    {
        var key = (loop, serverId.ToUpperInvariant(), kind);
        if (message is null)
        {
            _diagnostics.TryRemove(key, out _);
            return;
        }

        var category = string.IsNullOrEmpty(serverId)
            ? $"{loop} {kind}"
            : $"{serverId}: {loop} {kind}";
        _diagnostics[key] = new(category, level, message);
    }

    private void PruneDiagnostics(string loop, IEnumerable<ServerDefinition> servers)
    {
        var ids = servers.Select(server => server.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _diagnostics.Keys)
        {
            if (key.Loop == loop && key.ServerId.Length > 0 && !ids.Contains(key.ServerId))
                _diagnostics.TryRemove(key, out _);
        }
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        // Let the web host start even while storage access is unavailable.
        await Task.Yield();
        using var writerLease = await AcquireStorageAsync(stoppingToken);
        if (writerLease is null)
            return;
        _startupWarning = null;

        logger.LogInformation("Monitoring storage initialized and exclusive writer lease acquired.");
        logger.LogInformation(
            "Monitoring {Inventory}: ping every {Ping}s, details every {Details}s.",
            paths.Inventory,
            options.PingIntervalSeconds,
            options.DetailsIntervalSeconds);

        // Run ping checks and metrics collection independently.
        // A slow WMI query should never delay ping updates.
        await Task.WhenAll(
            RunChecksAsync(
                collectDetails: false,
                stoppingToken),

            RunChecksAsync(
                collectDetails: true,
                stoppingToken),
            agentInbox.Configured
                ? RunChecksAsync(true, stoppingToken, agentDetails: true)
                : Task.CompletedTask);
    }

    private async Task<FileStream?> AcquireStorageAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            FileStream? lease = null;
            var stage = "Storage initialization (directory)";
            try
            {
                Directory.CreateDirectory(paths.DataDirectory);
                stage = "Storage initialization (exclusive writer lease)";
                lease = new FileStream(Path.Combine(paths.DataDirectory, "collector.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                stage = "Storage initialization (results)";
                store.Initialize();
                // Detect malformed results before collecting. Preserve them for
                // approved operator recovery, rather than silently resetting.
                store.ReadLatest([]);
                return lease;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                lease?.Dispose();
                var warning = $"{stage} failed: {CollectionFailure.Describe(ex)} Retrying in 15 seconds.";
                if (_startupWarning != warning)
                    logger.LogWarning("{Warning}", warning);
                _startupWarning = warning;
            }

            try { await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        return null;
    }

    private async Task RunChecksAsync(
        bool collectDetails,
        CancellationToken cancellationToken,
        bool agentDetails = false)
    {
        var intervalSeconds = agentDetails ? 5 :
            collectDetails
                ? options.DetailsIntervalSeconds
                : options.PingIntervalSeconds;

        using var timer =
            new PeriodicTimer(
                TimeSpan.FromSeconds(intervalSeconds));

        do
        {
            var loop = agentDetails ? "Agent" : collectDetails ? "Metrics" : "Ping";
            var stage = "Inventory load";
            try
            {
                var inventory =
                    InventoryConfiguration.Load(
                        paths.Inventory);

                if (!inventory.IsValid)
                {
                    PruneDiagnostics(loop, []);
                    SetDiagnostic(loop, "", "loop", "error",
                        $"Inventory failed: {inventory.Diagnostic}; {inventory.Errors.Count} error(s).");
                    logger.LogError(
                        "{Loop} loop: Inventory failed: {Reason}; {ErrorCount} error(s). Check servers.json privately.",
                        loop,
                        inventory.Diagnostic,
                        inventory.Errors.Count);

                    continue;
                }

                stage = "Server checks";
                await RunServerChecksAsync(
                    inventory,
                    collectDetails,
                    cancellationToken,
                    agentDetails);

                // Check retention once per UTC day in the ping loop,
                // including days with no outage events.
                var todayUtc = DateTime.UtcNow.Date;
                if (!collectDetails && _lastHistoryCleanupDate != todayUtc)
                {
                    stage = "History retention (storage)";
                    await store.DeleteExpiredAsync(
                        options.HistoryRetentionDays,
                        cancellationToken);
                    _lastHistoryCleanupDate = todayUtc;
                }

                SetDiagnostic(loop, "", "loop", "error", null);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                SetDiagnostic(loop, "", "loop", "error", $"{stage} failed: {CollectionFailure.Describe(ex)}");
                logger.LogError(
                    "{Loop} loop: {Stage} failed: {Failure}",
                    loop,
                    stage,
                    CollectionFailure.Describe(ex));
            }
        }
        while (await timer.WaitForNextTickAsync(
            cancellationToken));
    }

    private async Task RunServerChecksAsync(
        InventoryConfiguration inventory,
        bool collectDetails,
        CancellationToken cancellationToken,
        bool agentDetails)
    {
        var enabledServers =
            inventory.Servers
                .Where(server => server.Enabled && (!collectDetails || server.UseAgent == agentDetails));

        var loop = agentDetails ? "Agent" : collectDetails ? "Metrics" : "Ping";
        PruneDiagnostics(loop, enabledServers);

        if (collectDetails && !agentDetails)
            collector.PruneRetries(enabledServers);

        await Parallel.ForEachAsync(
            enabledServers,
            new ParallelOptions
            {
                MaxDegreeOfParallelism =
                    options.MaxConcurrentChecks,

                CancellationToken =
                    cancellationToken
            },
            async (server, cancellation) =>
            {
                var stage = collectDetails ? "Read latest results (storage)" : "Ping collection";
                try
                {
                    if (collectDetails)
                    {
                        var currentSnapshot = store.ReadLatest([server])[0];

                        stage = "Metrics collection";
                        var metrics = agentDetails
                            ? agentInbox.Read(server, currentSnapshot.IpAddress, DateTimeOffset.UtcNow)
                            : await collector.CollectMetricsAsync(server, currentSnapshot.IpAddress, cancellation);

                        // Only current collector/retry warnings, never raw saved warnings.
                        SetDiagnostic(loop, server.Id, "collection", "warn", metrics.CollectionWarning);
                        if (!agentDetails && environment.IsDevelopment())
                        {
                            SetDiagnostic(loop, server.Id, "WMI account", "info",
                                metrics.UsedConfiguredWmiCredentials
                                    ? $"Remote WMI returned usable metrics using configured username '{server.Username}'."
                                    : null);
                        }

                        stage = "Save metrics results (storage)";
                        await store.SaveMetricsAsync(server, metrics, cancellation);
                    }
                    else
                    {
                        var pingResult = await collector.PingAsync(server, cancellation);

                        stage = "Save ping results (storage)";
                        await store.SavePingAsync(server, pingResult, cancellation);
                    }

                    SetDiagnostic(loop, server.Id, "operation", "error", null);
                }
                catch (OperationCanceledException)
                    when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    SetDiagnostic(loop, server.Id, "operation", "error",
                        $"{stage} failed: {CollectionFailure.Describe(ex)}");
                    logger.LogError(
                        "{ServerId}: {Stage} failed: {Failure}",
                        server.Id,
                        stage,
                        CollectionFailure.Describe(ex));
                }
            });
    }
}
