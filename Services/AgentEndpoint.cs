using System.Text.Json;
using System.Text.Json.Serialization;
using ServerMonitoringWeb.Models;

namespace ServerMonitoringWeb.Services;

internal static class AgentEndpoint
{
    private const int MaxBody = 8192;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<IResult> ReceiveAsync(string serverId, HttpContext context, AgentInbox inbox, DataPaths paths, MonitoringWorker worker)
    {
        if (!inbox.Configured)
            return Results.NotFound();
        if (!context.Request.IsHttps && !inbox.AllowHttp)
            return Results.StatusCode(403);
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!inbox.CanAuthenticate(serverId, authorization))
            return Results.Unauthorized();
        if (worker.StartupWarning is not null)
            return Results.StatusCode(503);
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(415);
        if (context.Request.ContentLength > MaxBody)
            return Results.StatusCode(413);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var body = new MemoryStream();
            var buffer = new byte[1024];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer.AsMemory(), deadline.Token)) != 0)
            {
                if (body.Length + count > MaxBody)
                    return Results.StatusCode(413);
                body.Write(buffer, 0, count);
            }
            var payload = body.ToArray();
            if (!inbox.Authenticate(serverId, authorization, payload))
                return Results.Unauthorized();

            var inventory = InventoryConfiguration.Load(paths.Inventory);
            var server = inventory.IsValid ? inventory.Servers.SingleOrDefault(server => inbox.Matches(server) &&
                string.Equals(server.Id, serverId, StringComparison.OrdinalIgnoreCase)) : null;
            if (server is null)
                return Results.NotFound();

            var report = JsonSerializer.Deserialize<AgentReport>(payload, JsonOptions);
            if (report is null || !AgentInbox.IsValid(report, DateTimeOffset.UtcNow))
                return Results.BadRequest();
            return inbox.TryAccept(server, report, DateTimeOffset.UtcNow)
                ? Results.NoContent()
                : Results.Conflict();
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (OperationCanceledException) { return Results.StatusCode(408); }
    }
}
