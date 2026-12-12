using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServerMonitoringAgent;

[assembly: SupportedOSPlatform("windows")]

if (!OperatingSystem.IsWindows())
    return 1;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddJsonFile("agentsettings.json", optional: false, reloadOnChange: false);

var url = builder.Configuration["Agent:Endpoint"];
var token = builder.Configuration["Agent:Token"];
if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
    (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) || endpoint.UserInfo.Length != 0 ||
    endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
    !System.Text.RegularExpressions.Regex.IsMatch(endpoint.AbsolutePath, @"/api/agent/metrics/[A-Za-z0-9_-]{1,64}$") ||
    token is not { Length: 64 } || !token.All(Uri.IsHexDigit))
{
    Console.Error.WriteLine("Agent requires an approved HTTP(S) metrics endpoint and a 64-character hex secret.");
    return 1;
}

builder.Services.AddWindowsService(options => options.ServiceName = "ServerMonitoringAgent");
builder.Services.AddSingleton(new AgentSettings(endpoint, token));
builder.Services.AddHostedService<AgentWorker>();
await builder.Build().RunAsync();
return 0;
