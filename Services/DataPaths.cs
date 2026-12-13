namespace ServerMonitoringWeb.Services;

public sealed class DataPaths
{
    public string DataDirectory { get; }
    public string Inventory { get; }
    public string LatestResults => Path.Combine(DataDirectory, "latest.json");
    public string HistoryDirectory => Path.Combine(DataDirectory, "History");

    public DataPaths(string? dataRoot, string contentRoot)
    {
        dataRoot ??= Path.Combine(Path.GetFullPath(contentRoot), "Logs");

        // Only absolute local data roots are supported.
        if (!Path.IsPathFullyQualified(dataRoot) || dataRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Monitoring:DataRoot must be an absolute local directory, such as D:\\MonitoringData.");

        DataDirectory = Path.GetFullPath(dataRoot);
        Inventory = Path.Combine(Path.GetFullPath(contentRoot), "servers.json");
    }
}
