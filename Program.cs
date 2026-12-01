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

var options = BuildMonitoringOptions(builder);

var paths = CreateDataPaths(builder);

RegisterServices(
    builder.Services,
    options,
    paths);

var app = builder.Build();

app.Logger.LogInformation(
    "Inventory: {Inventory}",
    paths.Inventory);

app.Logger.LogInformation(
    "Data Directory: {DataDirectory}",
    paths.DataDirectory);

app.Logger.LogInformation(
    "Latest Results: {LatestResults}",
    paths.LatestResults);

app.Logger.LogInformation(
    "History Directory: {HistoryDirectory}",
    paths.HistoryDirectory);

ConfigurePipeline(app);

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
        var request = await JsonSerializer.DeserializeAsync<CollectorRequest>(input);
        if (request?.Server is not { } server || string.IsNullOrWhiteSpace(server.Username) ||
            string.IsNullOrEmpty(server.Password))
            return 1;

        var metrics = WmiCollector.Collect(server, args[1], request.Impersonation);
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

static MonitoringOptions BuildMonitoringOptions(
    WebApplicationBuilder builder)
{
    var options =
        new MonitoringOptions();

    builder.Configuration
        .GetSection("Monitoring")
        .Bind(options);

    Validator.ValidateObject(
        options,
        new ValidationContext(options),
        validateAllProperties: true);

    if (options.EnableWmiImpersonation &&
        (string.IsNullOrWhiteSpace(options.WmiImpersonationServerId) ||
         !WindowsLogon.IsQualifiedUsername(options.WmiImpersonationUsername) ||
         string.IsNullOrEmpty(options.WmiImpersonationPassword) ||
         options.WmiImpersonationPassword.Contains('\0')))
    {
        throw new InvalidOperationException(
            "Enabled WMI impersonation requires a pilot server ID, a DOMAIN\\User or UPN username, and a password.");
    }

    return options;
}

static DataPaths CreateDataPaths(
    WebApplicationBuilder builder)
{
    return new DataPaths(
        builder.Configuration["Monitoring:DataRoot"],
        builder.Environment.ContentRootPath);
}

static void RegisterServices(
    IServiceCollection services,
    MonitoringOptions options,
    DataPaths paths)
{
    services.AddSingleton(paths);
    services.AddSingleton(options);

    services.AddSingleton<ResultStore>();
    services.AddSingleton<ServerCollector>();

    // Reload inventory data for each request so
    // servers.json changes appear automatically.
    services.AddScoped<MonitoringConfiguration>();

    services.AddScoped<SnapshotStore>();

    // Runs the background monitoring loops.
    services.AddSingleton<MonitoringWorker>();
    services.AddHostedService<MonitoringWorker>(provider => provider.GetRequiredService<MonitoringWorker>());

    services.AddRazorPages();
}

static void ConfigurePipeline(
    WebApplication app)
{
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error");
        app.UseHsts();
    }

    app.UseStaticFiles();

    app.UseRouting();

    app.UseAuthorization();

    app.MapRazorPages();
}