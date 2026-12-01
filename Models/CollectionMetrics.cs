namespace ServerMonitoringWeb.Models;

public sealed record CollectionMetrics
{
    // True when a remote WMI connection succeeded with the inventory credentials.
    public bool UsedConfiguredWmiCredentials { get; set; }

    // Child-process diagnostics for server logs only.
    public WmiImpersonationTrace? ImpersonationTrace { get; set; }

    // Total CPU utilization percentage (0-100).
    public double? CpuPercent { get; set; }

    // Total physical memory utilization percentage (0-100).
    public double? RamPercent { get; set; }

    // Fixed drives reported by the target server.
    public List<DiskMetrics> Disks { get; set; } = [];

    // Numeric WMI failure code; explicit credential rejection takes priority.
    public uint? FailureCode { get; set; }

    // Non-fatal collection warnings.
    // Partial metrics may still be available.
    public List<string> Warnings { get; set; } = [];
}

public sealed record WmiImpersonationTrace(string OriginalIdentity, string? ImpersonatedIdentity);
