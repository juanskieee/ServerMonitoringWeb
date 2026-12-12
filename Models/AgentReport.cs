namespace ServerMonitoringWeb.Models;

// Only measurements, never credentials, commands, connectivity or inventory changes.
public sealed record AgentReport(
    DateTimeOffset SampleUtc,
    double? CpuPercent,
    double? RamPercent,
    List<DiskMetrics> Disks);
