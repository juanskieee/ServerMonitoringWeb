using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

public sealed class ServerCollector(
    MonitoringOptions options,
    ILogger<ServerCollector> logger)
{
    private readonly ConcurrentDictionary<string, RetryState> _retry =
        new(StringComparer.OrdinalIgnoreCase);

    // The internal overload permits synthetic collection in offline tests.
    private readonly Func<ServerDefinition, string, TimeSpan, CancellationToken,
        Task<CollectionMetrics>> _collect = (server, address, timeout, cancellationToken) =>
            CollectorProcess.CollectAsync(server, address, timeout, options, cancellationToken);

    internal ServerCollector(MonitoringOptions options, ILogger<ServerCollector> logger,
        Func<ServerDefinition, string, TimeSpan, CancellationToken, Task<CollectionMetrics>> collect)
        : this(options, logger)
    {
        _collect = collect;
    }

    private sealed record RetryState(string Revision, DateTimeOffset UntilUtc, string Warning);

    // Only the metrics loop owns pruning, between completed batches.
    internal void PruneRetries(IEnumerable<ServerDefinition> enabledServers)
    {
        var ids = enabledServers.Select(server => server.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in _retry.Keys)
            if (!ids.Contains(id))
                _retry.TryRemove(id, out _);
    }

    public async Task<ServerSnapshot> PingAsync(
        ServerDefinition server,
        CancellationToken cancellationToken)
    {
        // Ping all configured addresses concurrently.
        // This prevents a slow or unreachable first address from delaying
        // successful responses on other addresses.
        var replies =
            await Task.WhenAll(
                server.IpAddresses.Select(async address =>
                {
                    using var ping = new Ping();

                    try
                    {
                        var reply =
                            await ping.SendPingAsync(
                                IPAddress.Parse(address),
                                TimeSpan.FromMilliseconds(
                                    options.PingTimeoutMilliseconds),
                                cancellationToken: cancellationToken);

                        return reply.Status == IPStatus.Success
                            ? reply
                            : null;
                    }
                    catch (PingException ex)
                    {
                        // No extra warning for ordinary unreachable replies.
                        logger.LogDebug("{ServerId}: Ping collection exception: {Failure}",
                            server.Id, CollectionFailure.Describe(ex));
                        return null;
                    }
                }));

        var firstSuccessfulReplyIndex =
            Array.FindIndex(
                replies,
                reply => reply is not null);

        var isOnline =
            firstSuccessfulReplyIndex >= 0;

        return ServerSnapshot.Pending(server) with
        {
            IsOnline = isOnline,

            // Keep the address that actually responded so metrics
            // can try it first.
            IpAddress = isOnline
                ? server.IpAddresses[firstSuccessfulReplyIndex]
                : "",

            ResponseTimeMs = isOnline
                ? replies[firstSuccessfulReplyIndex]!.RoundtripTime
                : null,

            LastPingUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<ServerSnapshot> CollectMetricsAsync(
        ServerDefinition server,
        string preferredIp,
        CancellationToken cancellationToken)
    {
        var snapshot =
            ServerSnapshot.Pending(server);

        // Ping requires no credentials.
        // If credentials are unavailable, skip WMI collection and
        // leave metric fields empty.
        if (string.IsNullOrWhiteSpace(server.Username) ||
            string.IsNullOrEmpty(server.Password))
        {
            _retry.TryRemove(server.Id, out _);
            return snapshot;
        }

        var revision = snapshot.ConfigurationRevision;
        if (_retry.TryGetValue(server.Id, out var previous))
        {
            if (previous.Revision == revision && DateTimeOffset.UtcNow < previous.UntilUtc)
                return snapshot with { CollectionWarning = previous.Warning };
            _retry.TryRemove(server.Id, out _);
        }

        // Use the preferred IP first. In hostname mode the child always
        // connects to the same name, so additional IP attempts would duplicate it.
        IEnumerable<string> addresses = server.IpAddresses
            .OrderByDescending(address => address == preferredIp);
        if (server.WmiHostName is not null)
            addresses = addresses.Take(1);

        foreach (var address in addresses)
        {
            if (CollectorProcess.LaunchesSuspended)
            {
                snapshot = snapshot with
                {
                    CollectionWarning = "Collector launches suspended after unconfirmed child cleanup. Review existing processes before an approved restart."
                };
                break;
            }

            try
            {
                var metrics =
                    await _collect(
                        server,
                        address,
                        TimeSpan.FromSeconds(
                            options.MetricsTimeoutSeconds),
                        cancellationToken);

                snapshot = snapshot with
                {
                    IpAddress = address,

                    CpuPercent = metrics.CpuPercent,
                    RamPercent = metrics.RamPercent,

                    Disks = metrics.Disks,

                    CollectionWarning =
                        metrics.Warnings.Count > 0
                            ? string.Join(
                                " | ",
                                metrics.Warnings)
                            : null
                };

                // Partial success is still useful. Keep its timestamp even
                // when another metric encountered an explicit credential error.
                var hasMetrics =
                    metrics.CpuPercent is >= 0 and <= 100 ||
                    metrics.RamPercent is >= 0 and <= 100 ||
                    metrics.Disks.Any(disk => disk.UsedPercent is >= 0 and <= 100);

                if (hasMetrics)
                {
                    snapshot = snapshot with
                    {
                        LastMetricsUtc = DateTimeOffset.UtcNow,
                        UsedConfiguredWmiCredentials = metrics.UsedConfiguredWmiCredentials
                    };
                }

                if (metrics.ImpersonationTrace is { } trace)
                {
                    logger.LogInformation(
                        "{ServerId}: WMI impersonation target {WmiTarget}; original identity {OriginalIdentity}; " +
                        "impersonated identity {ImpersonatedIdentity}; connected {Connected}; " +
                        "usable metrics {UsableMetrics}; failure code {FailureCode}",
                        server.Id, server.WmiHostName ?? address, trace.OriginalIdentity,
                        trace.ImpersonatedIdentity ?? "not established",
                        metrics.UsedConfiguredWmiCredentials, hasMetrics,
                        metrics.FailureCode is uint code ? $"0x{code:X8}" : "none");
                }

                if (CollectionFailure.IsCredentialRejection(metrics.FailureCode))
                {
                    var suspensionWarning = $"WMI suspended after explicit credential rejection or account lockout (0x{metrics.FailureCode:X8}). Verify credentials; update inventory or restart only after approval.";
                    snapshot = snapshot with { CollectionWarning = suspensionWarning };
                    _retry[server.Id] = new(revision, DateTimeOffset.MaxValue, suspensionWarning);
                    break;
                }

                // A failed LogonUser attempt is independent of the target IP.
                if (hasMetrics || metrics.ImpersonationTrace is { ImpersonatedIdentity: null })
                    break;
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                snapshot = snapshot with
                {
                    CollectionWarning =
                        CollectionFailure.Describe(ex)
                };
            }
        }

        if (snapshot.LastMetricsUtc is null && !_retry.ContainsKey(server.Id))
        {
            // A short cooldown after a completely unsuccessful batch of attempts.
            // Permission denial, timeout and unavailable providers are not treated
            // as proof that the password is invalid.
            var reason = snapshot.CollectionWarning ?? "No usable resource metrics returned.";
            var cooldown = TimeSpan.FromSeconds(Math.Max(30, options.DetailsIntervalSeconds));
            snapshot = snapshot with { CollectionWarning = reason };
            _retry[server.Id] = new(revision, DateTimeOffset.UtcNow.Add(cooldown), reason);
        }

        if (snapshot.CollectionWarning is { } warning)
        {
            logger.LogWarning(
                "{ServerId}: Metrics collection warning: {Warning}",
                server.Id,
                warning);
        }

        return snapshot;
    }
}
