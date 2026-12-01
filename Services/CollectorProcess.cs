using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

internal static class CollectorProcess
{
    // Bounds the protocol, not the Windows WMI provider itself.
    private const int MaxOutputChars = 256 * 1024;
    private const int MaxErrorChars = 64 * 1024;
    internal const int CleanupSeconds = 5;
    private static int _launchesSuspended;
    internal static bool LaunchesSuspended => Volatile.Read(ref _launchesSuspended) != 0;

    public static async Task<CollectionMetrics> CollectAsync(
        ServerDefinition server,
        string ipAddress,
        TimeSpan timeout,
        MonitoringOptions options,
        CancellationToken cancellationToken)
    {
        var useImpersonation = options.EnableWmiImpersonation &&
            string.Equals(server.Id, options.WmiImpersonationServerId, StringComparison.OrdinalIgnoreCase);
        var request = new CollectorRequest
        {
            Server = server,
            Impersonation = useImpersonation
                ? new WmiImpersonationCredentials
                {
                    Username = options.WmiImpersonationUsername!,
                    Password = options.WmiImpersonationPassword!
                }
                : null
        };
        ProcessStartInfo startInfo;
        try { startInfo = CreateStartInfo(["--collect-once", ipAddress]); }
        catch (Exception ex) { throw new CollectorProcessException("Collector launch configuration", ex); }
        var (exitCode, output) = await RunAsync(startInfo, JsonSerializer.Serialize(request), timeout, cancellationToken);

        if (exitCode != 0)
            throw new CollectorProcessException($"Collector exit: nonzero exit code {exitCode}.");

        return ParseMetrics(output);
    }

    internal static CollectionMetrics ParseMetrics(string output)
    {
        try
        {
            var metrics = JsonSerializer.Deserialize<CollectionMetrics>(output)
                ?? throw new CollectorProcessException("Collector JSON: empty result.");
            if (metrics.Disks is null || metrics.Warnings is null)
                throw new CollectorProcessException("Collector JSON: missing metric lists.");
            metrics.CpuPercent = ValidPercent(metrics.CpuPercent);
            metrics.RamPercent = ValidPercent(metrics.RamPercent);
            // Preserve disk labels, but never publish invalid capacities.
            metrics.Disks = metrics.Disks.Where(disk => disk is not null)
                .Select(disk => disk.UsedPercent is >= 0 and <= 100 &&
                    disk.SizeGb is { } size && double.IsFinite(size) &&
                    disk.FreeGb is { } free && double.IsFinite(free)
                    ? disk : disk with { FreeGb = null, SizeGb = null }).ToList();
            return metrics;
        }
        catch (JsonException ex)
        {
            throw new CollectorProcessException("Collector JSON", ex);
        }
    }

    private static double? ValidPercent(double? value) =>
        value is >= 0 and <= 100 ? value : null;

    // Internal so offline tests can use a synthetic local child, never WMI.
    internal static async Task<(int ExitCode, string Output)> RunAsync(
        ProcessStartInfo startInfo,
        string input,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (LaunchesSuspended)
            throw new CollectorProcessException("Collector launches suspended: earlier child cleanup could not be confirmed. Review existing processes before an approved restart.");

        using var process = new Process { StartInfo = startInfo };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        var stage = "Collector start";
        var started = false;
        Task<string>? outputTask = null;
        Task<string>? errorTask = null;

        try
        {
            // Process.Start is synchronous; the deadline cannot interrupt it.
            if (!process.Start())
                throw new CollectorProcessException("Collector start: process did not start.");
            started = true;

            stage = "Collector pipe setup";
            outputTask = ReadBoundedAsync(process.StandardOutput, MaxOutputChars, deadline);
            errorTask = ReadBoundedAsync(process.StandardError, MaxErrorChars, deadline);

            stage = "Collector stdin write";
            await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            process.StandardInput.Close();

            stage = "Collector exit wait";
            await process.WaitForExitAsync(deadline.Token);

            stage = "Collector output read";
            await Task.WhenAll(outputTask, errorTask).WaitAsync(deadline.Token);

            // A valid successful JSON response is authoritative; stderr may be
            // informational. It is bounded, drained and never emitted in logs.
            return (process.ExitCode, await outputTask);
        }
        catch (Exception ex)
        {
            var timedOut = deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            // Cancel pending pipe reads before attempting cleanup.
            deadline.Cancel();
            var confirmedExit = !started;
            if (started)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(CleanupSeconds));
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(cleanup.Token);
                    confirmedExit = true;
                    var drains = new[] { outputTask, errorTask }.OfType<Task<string>>();
                    try { await Task.WhenAll(drains).WaitAsync(cleanup.Token); }
                    catch (Exception) { /* Read faults/cancellation are handled below. */ }
                }
                catch (Exception)
                {
                    // Fail closed if the child may still be alive. Do not spawn
                    // replacements indefinitely after an unconfirmed kill/wait.
                    Interlocked.Exchange(ref _launchesSuspended, 1);
                }
            }

            ObserveFault(outputTask);
            ObserveFault(errorTask);
            cancellationToken.ThrowIfCancellationRequested();

            if (!confirmedExit)
                throw new CollectorProcessException("Collector cleanup: child exit not confirmed; further launches suspended.");
            if (outputTask?.Exception?.GetBaseException() is CollectorProcessException outputFailure)
                throw outputFailure;
            if (errorTask?.Exception?.GetBaseException() is CollectorProcessException errorFailure)
                throw errorFailure;
            if (timedOut)
                throw new CollectorProcessException($"Collector timeout: deadline exceeded ({timeout.TotalSeconds:0} seconds).");
            if (ex is CollectorProcessException failure)
                throw failure;
            throw new CollectorProcessException(stage, ex);
        }
    }

    private static void ObserveFault(Task? task)
    {
        if (task is not null)
            _ = task.ContinueWith(completed => { _ = completed.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader, int maximum, CancellationTokenSource deadline)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), deadline.Token);
                if (read == 0)
                    return result.ToString();
                if (result.Length + read > maximum)
                    throw new CollectorProcessException("Collector output: protocol size limit exceeded.");
                result.Append(buffer, 0, read);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Wake the parent immediately so a child blocked on a full pipe
            // is terminated rather than waiting until its normal deadline.
            deadline.Cancel();
            if (ex is CollectorProcessException)
                throw;
            throw new CollectorProcessException("Collector output read", ex);
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string[] arguments)
    {
        var startInfo =
            new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,

                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,

                StandardInputEncoding =
                    new UTF8Encoding(
                        encoderShouldEmitUTF8Identifier: false),

                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,

                WorkingDirectory =
                    AppContext.BaseDirectory
            };

        var executablePath =
            Path.ChangeExtension(
                Assembly.GetExecutingAssembly().Location,
                ".exe");

        if (File.Exists(executablePath))
        {
            // Published deployment.
            startInfo.FileName =
                executablePath;
        }
        else
        {
            // Local development.
            startInfo.FileName = "dotnet";

            startInfo.ArgumentList.Add(
                Assembly.GetExecutingAssembly().Location);
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }
}

internal sealed class CollectorRequest
{
    public required ServerDefinition Server { get; init; }
    public WmiImpersonationCredentials? Impersonation { get; init; }
}

// Only fixed diagnostic labels and safe exception summaries are passed here.
internal sealed class CollectorProcessException : Exception
{
    public CollectorProcessException(string diagnostic) : base(diagnostic) { }

    public CollectorProcessException(string stage, Exception cause)
        : base($"{stage}: {CollectionFailure.Describe(cause)}") { }
}
