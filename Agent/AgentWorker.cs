using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Runtime.InteropServices;
using ServerMonitoringWeb.Models;
using ServerMonitoringWeb.Services;

namespace ServerMonitoringAgent;

internal sealed record AgentSettings(Uri Endpoint, string Token);

internal sealed class AgentWorker(AgentSettings settings)
{
    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        var serverId = settings.Endpoint.Segments[^1];

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(5);
            try
            {
                var cpu = ReadMetric(LocalCpu.ReadPercent);
                var ram = ReadMetric(ReadMemory);
                var disks = new List<DiskMetrics>();
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType == DriveType.Fixed && drive.IsReady &&
                            drive.TotalSize > 0)
                        {
                            disks.Add(new DiskMetrics
                            {
                                Name = drive.Name[..2],
                                SizeGb = drive.TotalSize / 1_000_000_000.0,
                                FreeGb = drive.TotalFreeSpace / 1_000_000_000.0
                            });
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Warn("Local disk reading unavailable.");
                    }
                }
                var report = new AgentReport(DateTimeOffset.UtcNow, cpu, ram, disks);
                var payload = JsonSerializer.SerializeToUtf8Bytes(report, AgentJsonContext.Default.AgentReport);
                using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint)
                {
                    Content = new ByteArrayContent(payload)
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("AgentHmac",
                    AgentSignature.Sign(settings.Token, serverId, payload));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stoppingToken);
                if (!response.IsSuccessStatusCode)
                {
                    Warn($"Agent report rejected: HTTP {(int)response.StatusCode}.");
                    delay = TimeSpan.FromSeconds(30);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Warn($"Agent sample/send failed: {ex.GetType().Name}.");
                delay = TimeSpan.FromSeconds(30);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }

    internal static void Warn(string message)
    {
        try { EventLog.WriteEntry("ServerMonitoringAgent", message, EventLogEntryType.Warning); }
        catch { /* Logging must not stop collection. */ }
    }

    private double? ReadMetric(Func<double?> read)
    {
        try { return read(); }
        catch (Exception ex)
        {
            Warn($"Local metric unavailable: {ex.GetType().Name}.");
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private static double? ReadMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysical == 0 ||
            status.AvailablePhysical > status.TotalPhysical)
            return null;
        return 100.0 * (status.TotalPhysical - status.AvailablePhysical) / status.TotalPhysical;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentReport))]
internal partial class AgentJsonContext : JsonSerializerContext { }
