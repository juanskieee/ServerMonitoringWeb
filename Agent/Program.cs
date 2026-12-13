using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerMonitoringAgent;

[assembly: SupportedOSPlatform("windows")]

if (!OperatingSystem.IsWindows())
    return 1;

using var service = new MonitoringService();
ServiceBase.Run(service);
return 0;

internal sealed class MonitoringService : ServiceBase
{
    private CancellationTokenSource? _stop;
    private Task? _worker;

    internal MonitoringService()
    {
        ServiceName = "ServerMonitoringAgent";
        CanStop = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        AgentSettings settings;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "agentsettings.json")));
            var agent = doc.RootElement.GetProperty("Agent");
            var url = agent.GetProperty("Endpoint").GetString();
            var token = agent.GetProperty("Token").GetString();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
                (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) ||
                endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
                !Regex.IsMatch(endpoint.AbsolutePath, @"/api/agent/metrics/[A-Za-z0-9_-]{1,64}$") ||
                token is not { Length: 64 } || !token.All(Uri.IsHexDigit))
                throw new InvalidDataException();
            settings = new AgentSettings(endpoint, token);
        }
        catch
        {
            AgentWorker.Warn("Invalid or unreadable agent configuration.");
            throw new InvalidOperationException("Invalid or unreadable agent configuration.");
        }

        _stop = new CancellationTokenSource();
        var cancellation = _stop.Token;
        _worker = Task.Run(() => new AgentWorker(settings).RunAsync(cancellation));
    }

    protected override void OnStop()
    {
        _stop?.Cancel();
        if (_worker is not null)
        {
            try
            {
                if (!_worker.Wait(TimeSpan.FromSeconds(15)))
                    throw new System.TimeoutException("Agent worker did not stop in time.");
            }
            catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException)) { }
        }
        _stop?.Dispose();
        _stop = null;
        _worker = null;
    }
}
