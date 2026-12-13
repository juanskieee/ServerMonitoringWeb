using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.RegularExpressions;

[assembly: SupportedOSPlatform("windows")]

namespace ServerMonitoringAgent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 1;

        // SCM starts the installed copy without an interactive desktop.
        // Existing installations without --service remain compatible.
        if (!Environment.UserInteractive || args.Contains("--service", StringComparer.OrdinalIgnoreCase))
        {
            using var service = new MonitoringService();
            ServiceBase.Run(service);
            return 0;
        }

        return RunSetup();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSetup()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                using var elevated = Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath ?? throw new InvalidOperationException(),
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return elevated is null ? 1 : 0;
            }
            ApplicationConfiguration.Initialize();
            Application.Run(new SetupForm());
            return 0;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MessageBox.Show("Administrator approval was cancelled. No installation changes made.",
                "Server Monitoring Agent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Unable to open setup ({ex.GetType().Name}, 0x{ex.HResult:X8}).",
                "Server Monitoring Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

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
