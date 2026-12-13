using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using ServerMonitoringWeb.Models;
using ServerMonitoringWeb.Services;


if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Windows only.");
    return 1;
}

// Collector mode is launched by CollectorProcess.
// It performs one WMI collection and exits.
if (args.FirstOrDefault() == "--collect-once")
{
    return await RunCollectorModeAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

var options = new MonitoringOptions();
builder.Configuration.GetSection("Monitoring").Bind(options);
Validator.ValidateObject(options, new ValidationContext(options), validateAllProperties: true);

var paths = new DataPaths(builder.Configuration["Monitoring:DataRoot"], builder.Environment.ContentRootPath);
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<ResultStore>();
builder.Services.AddSingleton<ServerCollector>();
builder.Services.AddSingleton<AgentInbox>();
// Reload inventory for each dashboard request.
builder.Services.AddScoped<MonitoringConfiguration>();
builder.Services.AddScoped<SnapshotStore>();
builder.Services.AddSingleton<MonitoringWorker>();
builder.Services.AddHostedService<MonitoringWorker>(provider => provider.GetRequiredService<MonitoringWorker>());
builder.Services.AddRazorPages();

var app = builder.Build();

app.Logger.LogInformation("Inventory: {Inventory}", paths.Inventory);
app.Logger.LogInformation("Data Directory: {DataDirectory}", paths.DataDirectory);
app.Logger.LogInformation("Latest Results: {LatestResults}", paths.LatestResults);
app.Logger.LogInformation("History Directory: {HistoryDirectory}", paths.HistoryDirectory);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();
app.MapRazorPages();
app.MapPost("/api/agent/metrics/{serverId}", AgentEndpoint.ReceiveAsync);
app.Run();

return 0;

static async Task<int> RunCollectorModeAsync(string[] args)
{
    if (args.Length != 2 || !IPAddress.TryParse(args[1], out _))
        return 1;

    // Redirected UTF-8 streams work without an attached Windows console.
    // Malformed input cannot fall through to the web-host startup path.
    try
    {
        using var input = Console.OpenStandardInput();
        var server = await JsonSerializer.DeserializeAsync<ServerDefinition>(input);
        if (server is null || string.IsNullOrWhiteSpace(server.Username) ||
            string.IsNullOrEmpty(server.Password))
            return 1;

        var metrics = WmiCollector.Collect(server, args[1]);
        using var output = Console.OpenStandardOutput();
        await JsonSerializer.SerializeAsync(output, metrics);
        await output.FlushAsync();
        return 0;
    }
    catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
    {
        // Do not write exception text or input JSON to stderr.
        return 1;
    }
}
