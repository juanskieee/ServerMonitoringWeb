using System.Globalization;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

internal static class WmiCollector
{
    // Monitoring only reads target data. Nothing in this collector modifies
    // remote machines, services, configuration, or operating-system settings.
    public static CollectionMetrics Collect(
        ServerDefinition server,
        string ipAddress,
        WmiImpersonationCredentials? impersonation)
    {
        var metrics = new CollectionMetrics();
        var stage = "WMI target identification (local interface enumeration)";

        try
        {
            // A configured WMI hostname uses the explicit remote credentials.
            // Without it, retain IP-based local detection.
            var isLocal = server.WmiHostName is null &&
                IsLocalAddress(
                    IPAddress.Parse(ipAddress),
                    NetworkInterface.GetAllNetworkInterfaces()
                        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                        .Select(address => address.Address));

            if (!isLocal && impersonation is not null)
            {
                stage = "WMI diagnostic impersonation";
                using var original = WindowsIdentity.GetCurrent();
                var originalName = original.Name;
                metrics.ImpersonationTrace = new(originalName, null);
                WindowsLogon.RunImpersonated(impersonation, () =>
                {
                    using var current = WindowsIdentity.GetCurrent();
                    metrics.ImpersonationTrace = new(originalName, current.Name);
                    ConnectAndRead(isLocal);
                });
            }
            else
            {
                ConnectAndRead(isLocal);
            }
        }
        catch (Exception ex)
        {
            metrics.FailureCode = CollectionFailure.GetCode(ex);
            metrics.Warnings.Add(
                $"{stage}: {CollectionFailure.Describe(ex)}");
        }

        return metrics;

        void ConnectAndRead(bool isLocal)
        {
            ManagementScope scope;
            if (isLocal)
            {
                stage = "WMI local connection (host identity)";
                scope = new ManagementScope(
                    @"\\localhost\root\cimv2");
            }
            else
            {
                stage = server.WmiHostName is null
                    ? "WMI remote connection (configured credentials)"
                    : "WMI remote hostname connection (configured credentials)";
                var options = new ConnectionOptions
                {
                    Username = server.Username,
                    Password = server.Password,
                    Impersonation = ImpersonationLevel.Impersonate,
                    Authentication = AuthenticationLevel.PacketPrivacy,
                    Timeout = TimeSpan.FromSeconds(3)
                };

                scope = new ManagementScope(
                    $@"\\{server.WmiHostName ?? ipAddress}\root\cimv2",
                    options);
            }

            scope.Connect();
            metrics.UsedConfiguredWmiCredentials = !isLocal;

            // A metric failure does not prevent reads from the other providers.
            ReadMetric("CPU", () => CollectCpu(scope, metrics, isLocal), metrics);
            ReadMetric("RAM", () => CollectMemory(scope, metrics), metrics);
            ReadMetric("Disks", () => CollectDisks(scope, metrics), metrics);
        }
    }

    internal static bool IsLocalAddress(IPAddress target, IEnumerable<IPAddress> localAddresses)
    {
        static IPAddress Normalize(IPAddress address) =>
            address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        target = Normalize(target);
        return IPAddress.IsLoopback(target) ||
            localAddresses.Any(address => Normalize(address).Equals(target));
    }

    private static void ReadMetric(
        string metricName,
        Action collectMetric,
        CollectionMetrics metrics)
    {
        try
        {
            collectMetric();
        }
        catch (Exception ex)
        {
            var code = CollectionFailure.GetCode(ex);
            if (metrics.FailureCode is null || CollectionFailure.IsCredentialRejection(code))
                metrics.FailureCode = code;
            metrics.Warnings.Add(
                $"WMI {metricName}: {CollectionFailure.Describe(ex)}");
        }
    }

    private static void CollectCpu(
        ManagementScope scope,
        CollectionMetrics metrics,
        bool isLocal)
    {
        metrics.CpuPercent = ReadWmiCpu(scope, out var unavailable);
        if (metrics.CpuPercent.HasValue)
            return;

        // Only use host-wide Windows timing for a target confirmed to be local.
        // Never substitute the monitoring host's CPU for a remote server.
        if (isLocal)
        {
            try
            {
                metrics.CpuPercent = LocalCpu.ReadPercent();
                if (metrics.CpuPercent.HasValue)
                    return;

                metrics.Warnings.Add(
                    "Local CPU fallback: no valid system-time sample or multiple processor groups.");
            }
            catch (Exception ex)
            {
                metrics.Warnings.Add(
                    $"Local CPU fallback: {CollectionFailure.Describe(ex)}");
            }
        }

        // These are fixed labels and sanitized exception codes, not raw WMI data.
        metrics.Warnings.Add($"WMI CPU sources ({(isLocal ? "local" : "remote")} target): {unavailable}");
        throw new InvalidDataException("No usable CPU reading returned.");
    }

    private static double? ReadWmiCpu(
        ManagementScope scope,
        out string unavailable)
    {
        const string formattedCpuQuery =
            "SELECT PercentProcessorTime " +
            "FROM Win32_PerfFormattedData_PerfOS_Processor " +
            "WHERE Name='_Total'";

        unavailable = "Formatted _Total missing or outside 0–100.";
        try
        {
            var row = Query(scope, formattedCpuQuery).FirstOrDefault();
            var percent = row is null ? null : GetDouble(row, "PercentProcessorTime");
            if (percent is >= 0 and <= 100)
                return percent;
        }
        catch (ManagementException ex)
            when (!CollectionFailure.IsCredentialRejection(CollectionFailure.GetCode(ex)))
        {
            unavailable = $"Formatted _Total: {CollectionFailure.Describe(ex)}";
        }

        const string fallbackCpuQuery =
            "SELECT LoadPercentage, NumberOfLogicalProcessors " +
            "FROM Win32_Processor";

        var processors = Query(scope, fallbackCpuQuery);
        double weightedLoad = 0;
        double totalLogicalProcessors = 0;

        foreach (var processor in processors)
        {
            var load = GetDouble(processor, "LoadPercentage");
            var count = GetDouble(processor, "NumberOfLogicalProcessors");

            if (load is not (>= 0 and <= 100))
            {
                unavailable += " Processor fallback: invalid or missing LoadPercentage.";
                return null;
            }
            if (count is not > 0)
            {
                unavailable += " Processor fallback: invalid or missing NumberOfLogicalProcessors.";
                return null;
            }

            weightedLoad += load.Value * count.Value;
            totalLogicalProcessors += count.Value;
        }

        if (totalLogicalProcessors == 0)
        {
            unavailable += " Processor fallback: no rows.";
            return null;
        }

        return weightedLoad / totalLogicalProcessors;
    }

    private static void CollectMemory(
        ManagementScope scope,
        CollectionMetrics metrics)
    {
        // PowerShell equivalent:
        // Get-CimInstance Win32_OperatingSystem |
        //     Select-Object TotalVisibleMemorySize, FreePhysicalMemory

        const string query =
            "SELECT TotalVisibleMemorySize, FreePhysicalMemory " +
            "FROM Win32_OperatingSystem";

        var row = Query(scope, query)
            .FirstOrDefault()
            ?? throw new InvalidDataException(
                "No memory reading returned.");

        var totalMemoryKb =
            GetDouble(row, "TotalVisibleMemorySize");

        var freeMemoryKb =
            GetDouble(row, "FreePhysicalMemory");

        if (totalMemoryKb > 0 &&
            freeMemoryKb >= 0 &&
            freeMemoryKb <= totalMemoryKb)
        {
            // Used % = ((Total - Free) / Total) * 100
            metrics.RamPercent =
                100 * (totalMemoryKb - freeMemoryKb) / totalMemoryKb;

            return;
        }

        throw new InvalidDataException(
            "Memory counters are unavailable.");
    }

    private static void CollectDisks(
        ManagementScope scope,
        CollectionMetrics metrics)
    {
        // PowerShell equivalent:
        // Get-CimInstance Win32_LogicalDisk |
        //     Where-Object DriveType -eq 3 |
        //     Select-Object DeviceID, FreeSpace, Size

        const string query =
            "SELECT DeviceID, FreeSpace, Size " +
            "FROM Win32_LogicalDisk " +
            "WHERE DriveType = 3";

        foreach (var disk in Query(scope, query))
        {
            var driveName =
                GetString(disk, "DeviceID");

            if (string.IsNullOrWhiteSpace(driveName))
            {
                continue;
            }

            metrics.Disks.Add(new DiskMetrics
            {
                Name = driveName,
                FreeGb = GetDouble(disk, "FreeSpace") / 1_000_000_000,
                SizeGb = GetDouble(disk, "Size") / 1_000_000_000
            });
        }

        metrics.Disks =
        [
            .. metrics.Disks.OrderBy(disk => disk.Name, StringComparer.OrdinalIgnoreCase)
        ];

        if (metrics.Disks.Count == 0)
        {
            metrics.Warnings.Add(
                "Disks: No fixed drives returned.");
        }
    }

    private static List<Dictionary<string, object?>> Query(
        ManagementScope scope,
        string query)
    {
        using var searcher =
            new ManagementObjectSearcher(
                scope,
                new ObjectQuery(query));

        using var results =
            searcher.Get();

        var rows =
            new List<Dictionary<string, object?>>();

        foreach (ManagementBaseObject item in results)
        {
            using (item)
            {
                // Convert WMI objects into simple dictionaries.
                // This keeps the rest of the collector easy to debug
                // because every metric reads from the same data shape.
                var row =
                    item.Properties
                        .Cast<PropertyData>()
                        .ToDictionary(
                            property => property.Name,
                            property => (object?)property.Value,
                            StringComparer.OrdinalIgnoreCase);

                rows.Add(row);
            }
        }

        return rows;
    }

    private static string GetString(
        Dictionary<string, object?> row,
        string key)
    {
        if (!row.TryGetValue(key, out var value))
        {
            return "";
        }

        return value?.ToString() ?? "";
    }

    private static double? GetDouble(
        Dictionary<string, object?> row,
        string key)
    {
        if (!row.TryGetValue(key, out var value) ||
            value is null)
        {
            return null;
        }

        var text =
            Convert.ToString(
                value,
                CultureInfo.InvariantCulture);

        if (!double.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var number))
        {
            return null;
        }

        return double.IsFinite(number)
            ? number
            : null;
    }
}
