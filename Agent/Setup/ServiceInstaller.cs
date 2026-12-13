using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace ServerMonitoringAgent;

internal sealed class SetupException(string message) : Exception(message) { }

internal static class ServiceInstaller
{
    private const string Name = "ServerMonitoringAgent";
    private static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);
    private static readonly string ExePath = Path.Combine(DirectoryPath, Name + ".exe");
    private static readonly string ConfigPath = Path.Combine(DirectoryPath, "agentsettings.json");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    internal static string Install(string id, string baseUrl, string token)
    {
        using var mutex = new Mutex(false, @"Global\ServerMonitoringAgentSetup");
        if (!mutex.WaitOne(0)) throw new SetupException("Another setup is running.");
        try
        {
            var source = Environment.ProcessPath ?? throw new SetupException("Cannot locate the setup executable.");
            CheckExternalSetup(source);
            CheckPlainFile(source);
            var existing = VerifyService();
            if (existing)
            {
                if (!File.Exists(ConfigPath) || !File.Exists(ExePath)) throw new SetupException("Existing installation is incomplete. Inspect before updating.");
                CheckPlainFile(ConfigPath);
                CheckPlainFile(ExePath);
                using var doc = JsonDocument.Parse(File.ReadAllBytes(ConfigPath));
                var oldEndpoint = doc.RootElement.GetProperty("Agent").GetProperty("Endpoint").GetString();
                if (!Uri.TryCreate(oldEndpoint, UriKind.Absolute, out var oldUri) ||
                    !oldUri.AbsolutePath.EndsWith("/api/agent/metrics/" + id, StringComparison.OrdinalIgnoreCase))
                    throw new SetupException("Selected server differs from the existing installation. No changes made.");
            }
            else if (Directory.Exists(DirectoryPath))
            {
                // Older uninstallers could leave their batch scripts/example file behind.
                // Never overwrite an incomplete installation or unknown files.
                if (Directory.EnumerateFileSystemEntries(DirectoryPath).Any(path =>
                    !LegacyFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) ||
                    !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                    throw new SetupException("Agent folder contains files from an incomplete installation. Use Uninstall to remove known files or inspect recovery files privately.");
            }

            ProtectDirectory();
            EnsureEventSource();

            var stageExe = Path.Combine(DirectoryPath, "agent-new.exe");
            var stageConfig = Path.Combine(DirectoryPath, "agent-new.json");
            var oldExe = Path.Combine(DirectoryPath, "agent-previous.exe");
            var oldConfig = Path.Combine(DirectoryPath, "agent-previous.json");
            if (new[] { stageExe, stageConfig, oldExe, oldConfig }.Any(File.Exists))
                throw new SetupException("Previous setup recovery files exist. Inspect before continuing.");

            File.Copy(source, stageExe);
            ProtectFile(stageExe);
            File.WriteAllText(stageConfig, JsonSerializer.Serialize(new
            {
                Agent = new { Endpoint = baseUrl + "/api/agent/metrics/" + id, Token = token }
            }, new JsonSerializerOptions { WriteIndented = true }));
            ProtectFile(stageConfig);

            bool created = false, backedUp = false, replaced = false, wasRunning = false;
            using var controller = new ServiceController(Name);
            try
            {
                if (existing)
                {
                    wasRunning = controller.Status == ServiceControllerStatus.Running;
                    if (!wasRunning && controller.Status != ServiceControllerStatus.Stopped)
                        throw new SetupException("Service is transitioning. Try again after it settles.");
                    Stop(controller);
                    File.Copy(ExePath, oldExe);
                    File.Copy(ConfigPath, oldConfig);
                    ProtectFile(oldExe);
                    ProtectFile(oldConfig);
                    backedUp = true;
                }
                replaced = true;
                File.Move(stageExe, ExePath, overwrite: true);
                File.Move(stageConfig, ConfigPath, overwrite: true);
                if (!existing)
                {
                    Sc("create", Name, "binPath=", "\"" + ExePath + "\" --service", "start=", "auto", "obj=", @"NT AUTHORITY\LocalService", "DisplayName=", "Server Monitoring Agent");
                    created = true;
                }
                controller.Refresh();
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, Timeout);
            }
            catch (Exception failure)
            {
                var details = DescribeError(failure);
                try
                {
                    if (existing && replaced && backedUp)
                    {
                        Stop(controller);
                        File.Copy(oldExe, ExePath, overwrite: true);
                        File.Copy(oldConfig, ConfigPath, overwrite: true);
                    }
                    if (existing && wasRunning)
                    {
                        controller.Refresh();
                        if (controller.Status == ServiceControllerStatus.Stopped)
                        {
                            controller.Start();
                            controller.WaitForStatus(ServiceControllerStatus.Running, Timeout);
                        }
                    }
                    if (created)
                    {
                        Stop(controller);
                        Sc("delete", Name);
                    }
                }
                catch (Exception recovery)
                {
                    throw new SetupException(details + " Recovery also failed: " + DescribeError(recovery) + " Protected recovery files retained; contact administrator.");
                }
                throw new SetupException(details + " Previous service restored if possible. Protected staging/recovery files retained for review.");
            }
            foreach (var file in new[] { oldExe, oldConfig }) if (File.Exists(file)) File.Delete(file);
            return $"{(existing ? "Update" : "Installation")} successful for {id}. Windows service is RUNNING. Check the dashboard to confirm that signed metrics are being accepted.";
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static string Remove()
    {
        using var mutex = new Mutex(false, @"Global\ServerMonitoringAgentSetup");
        if (!mutex.WaitOne(0)) throw new SetupException("Another setup is running.");
        try
        {
            CheckExternalSetup(Environment.ProcessPath ?? throw new SetupException("Cannot locate setup."));
            var existing = VerifyService();
            if (existing)
            {
                using (var controller = new ServiceController(Name)) Stop(controller);
                Sc("delete", Name);
                // SCM deletion can be pending while another process has a handle.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (VerifyService())
                {
                    if (DateTime.UtcNow >= deadline)
                        throw new SetupException("Service stopped but deletion is pending. Close Services and retry after deletion completes. Installed files were retained.");
                    Thread.Sleep(250);
                }
            }
            if (!Directory.Exists(DirectoryPath))
                return existing ? "Uninstallation successful. Service removed." : "Agent is already uninstalled.";
            ProtectDirectory();
            // Remove only known agent files; preserve unknown and rollback files.
            foreach (var path in new[] { ExePath, ConfigPath }.Concat(LegacyFiles.Select(name => Path.Combine(DirectoryPath, name))))
            {
                if (!File.Exists(path)) continue;
                CheckPlainFile(path);
                File.Delete(path);
            }
            if (Directory.EnumerateFileSystemEntries(DirectoryPath).Any())
                throw new SetupException("Service is absent, but unknown or recovery files remain in the protected agent folder. Inspect them privately; they were not deleted.");
            Directory.Delete(DirectoryPath);
            return "Uninstallation successful. Service and installed agent files removed. Host token and inventory settings are managed separately.";
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool VerifyService()
    {
        if (Directory.Exists(DirectoryPath) && (File.GetAttributes(DirectoryPath) & FileAttributes.ReparsePoint) != 0)
            throw new SetupException("Unexpected installation directory. No changes made.");
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name);
        if (key is null) return false;
        var image = (key.GetValue("ImagePath") as string)?.Trim();
        var account = key.GetValue("ObjectName") as string;
        if (!string.Equals(image, "\"" + ExePath + "\"", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(image, ExePath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(image, "\"" + ExePath + "\" --service", StringComparison.OrdinalIgnoreCase))
            throw new SetupException("Existing service has an unexpected executable path. No changes made.");
        if (!string.Equals(account, @"NT AUTHORITY\LocalService", StringComparison.OrdinalIgnoreCase))
            throw new SetupException("Existing service has an unexpected account. No changes made.");
        return true;
    }

    private static readonly string[] LegacyFiles = { "Install.bat", "Uninstall.bat", "agentsettings.example.json" };

    private static void CheckExternalSetup(string source)
    {
        if (Path.GetFullPath(source).StartsWith(DirectoryPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new SetupException("Run setup from the approved external package, not from the installed Program Files folder.");
    }

    internal static string DescribeError(Exception ex)
    {
        if (ex is SetupException) return ex.Message;
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
            if (cause is Win32Exception win32)
                return $"Windows error {win32.NativeErrorCode} ({win32.Message}).";
        if (ex is System.ServiceProcess.TimeoutException or System.TimeoutException)
            return "Windows service did not reach the requested state before the timeout.";
        // Avoid raw exception text from private configuration or paths.
        return $"{ex.GetType().Name} (0x{ex.HResult:X8}).";
    }

    private static void ProtectDirectory()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var (sid, rights) in new[]
        {
            (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute)
        })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(DirectoryPath);
        if (dir.Exists) dir.SetAccessControl(security);
        else dir.Create(security);
    }

    private static void ProtectFile(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var (sid, rights) in new[]
        {
            (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute)
        })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void CheckPlainFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new SetupException("Unexpected linked installation file. No changes made.");
    }

    private static void EnsureEventSource()
    {
        if (!EventLog.SourceExists(Name)) EventLog.CreateEventSource(Name, "Application");
    }

    private static void Stop(ServiceController controller)
    {
        controller.Refresh();
        if (controller.Status == ServiceControllerStatus.Stopped) return;
        if (controller.Status == ServiceControllerStatus.StartPending)
            controller.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        controller.Refresh();
        if (controller.Status != ServiceControllerStatus.StopPending) controller.Stop();
        controller.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    private static void Sc(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new SetupException("Unable to contact Service Control Manager.");
        if (!process.WaitForExit(25000))
            throw new SetupException($"Service Control Manager {args[0]} timed out.");
        if (process.ExitCode != 0)
            throw new SetupException($"Service Control Manager {args[0]} failed (Windows error {process.ExitCode}).");
    }
}
