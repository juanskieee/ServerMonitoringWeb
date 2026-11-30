using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

public sealed class MonitoringWorker(
    DataPaths paths,
    MonitoringOptions options,
    ResultStore store,
    ServerCollector collector,
    ILogger<MonitoringWorker> logger)
    : BackgroundService
{
    private DateTime? _lastHistoryCleanupDate;

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        try
        {
            store.Initialize();
        }
        catch (Exception ex)
        {
            logger.LogError("Storage initialization failed: {Failure}",
                CollectionFailure.Describe(ex));
            throw;
        }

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
                stoppingToken));
    }

    private async Task RunChecksAsync(
        bool collectDetails,
        CancellationToken cancellationToken)
    {
        var intervalSeconds =
            collectDetails
                ? options.DetailsIntervalSeconds
                : options.PingIntervalSeconds;

        using var timer =
            new PeriodicTimer(
                TimeSpan.FromSeconds(intervalSeconds));

        do
        {
            var loop = collectDetails ? "Metrics" : "Ping";
            var stage = "Inventory load";
            try
            {
                var inventory =
                    InventoryConfiguration.Load(
                        paths.Inventory);

                if (!inventory.IsValid)
                {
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
                    cancellationToken);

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
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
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
        CancellationToken cancellationToken)
    {
        var enabledServers =
            inventory.Servers
                .Where(server => server.Enabled);

        if (collectDetails)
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
                        var metrics = await collector.CollectMetricsAsync(
                            server, currentSnapshot.IpAddress, cancellation);

                        stage = "Save metrics results (storage)";
                        await store.SaveMetricsAsync(server, metrics, cancellation);
                    }
                    else
                    {
                        var pingResult = await collector.PingAsync(server, cancellation);

                        stage = "Save ping results (storage)";
                        await store.SavePingAsync(server, pingResult, cancellation);
                    }
                }
                catch (OperationCanceledException)
                    when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        "{ServerId}: {Stage} failed: {Failure}",
                        server.Id,
                        stage,
                        CollectionFailure.Describe(ex));
                }
            });
    }
}
