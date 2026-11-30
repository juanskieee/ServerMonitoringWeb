using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

internal static class CollectorProcess
{
    public static async Task<CollectionMetrics> CollectAsync(
        ServerDefinition server,
        string ipAddress,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var serverJson =
            JsonSerializer.Serialize(server);

        var (exitCode, output) =
            await RunAsync(
                ["--collect-once", ipAddress],
                serverJson,
                timeout,
                cancellationToken);

        if (exitCode != 0)
        {
            throw new CollectorProcessException(
                $"Collector exit: nonzero exit code {exitCode}.");
        }

        try
        {
            return JsonSerializer.Deserialize<CollectionMetrics>(output)
                   ?? throw new CollectorProcessException("Collector JSON: empty result.");
        }
        catch (JsonException ex)
        {
            throw new CollectorProcessException("Collector JSON", ex);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string[] arguments,
        string input,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var stage = "Collector launch configuration";
        try
        {
            using var process =
                new Process
                {
                    StartInfo = CreateStartInfo(arguments)
                };

            stage = "Collector start";
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    "Failed to start collector process.");
            }

            // Continuously drain stdout/stderr while the process runs.
            // This prevents pipe buffers from filling and blocking the child process.
            stage = "Collector pipe setup";
            var outputTask =
                process.StandardOutput.ReadToEndAsync(
                    CancellationToken.None);

            var errorTask =
                process.StandardError.ReadToEndAsync(
                    CancellationToken.None);

            using var deadline =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);

            deadline.CancelAfter(timeout);

            try
            {
                // Credentials are sent through stdin rather than command-line
                // arguments so they do not appear in process lists.
                stage = "Collector stdin write";
                await process.StandardInput.WriteAsync(
                    input.AsMemory(),
                    deadline.Token);

                process.StandardInput.Close();

                stage = "Collector exit wait";
                await process.WaitForExitAsync(
                    deadline.Token);
            }
            catch
            {
                var failedStage = stage;
                stage = "Collector cleanup (terminate)";
                // If collection hangs, terminate the entire process tree.
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                stage = "Collector cleanup (wait)";
                await process.WaitForExitAsync(
                    CancellationToken.None);

                stage = "Collector cleanup (drain pipes)";
                await Task.WhenAll(
                    outputTask,
                    errorTask);

                cancellationToken.ThrowIfCancellationRequested();

                if (deadline.IsCancellationRequested)
                {
                    stage = "Collector timeout";
                    throw new TimeoutException(
                        $"Collector timed out after {timeout.TotalSeconds} seconds.");
                }

                stage = failedStage;
                throw;
            }

            stage = "Collector output read";
            var output =
                await outputTask;

            var error =
                await errorTask;

            if (!string.IsNullOrWhiteSpace(error))
            {
                // Avoid exposing credentials or raw child-process diagnostics.
                throw new CollectorProcessException(
                    $"Collector stderr: child emitted diagnostics (exit code {process.ExitCode}); content withheld.");
            }

            return (
                process.ExitCode,
                output);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CollectorProcessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CollectorProcessException(stage, ex);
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

// Only fixed diagnostic labels and safe exception summaries are passed here.
internal sealed class CollectorProcessException : Exception
{
    public CollectorProcessException(string diagnostic) : base(diagnostic) { }

    public CollectorProcessException(string stage, Exception cause)
        : base($"{stage}: {CollectionFailure.Describe(cause)}") { }
}
