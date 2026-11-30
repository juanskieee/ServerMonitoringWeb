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

    internal static async Task<IResult> ReceiveAsync(HttpContext context, AgentInbox inbox, DataPaths paths)
    {
        if (!inbox.Configured)
            return Results.NotFound();
        if (!context.Request.IsHttps)
            return Results.StatusCode(403);
        if (!inbox.Authenticate(context.Request.Headers.Authorization.ToString()))
            return Results.Unauthorized();
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(415);
        if (context.Request.ContentLength > MaxBody)
            return Results.StatusCode(413);

        var inventory = InventoryConfiguration.Load(paths.Inventory);
        var server = inventory.IsValid ? inventory.Servers.SingleOrDefault(inbox.Matches) : null;
        if (server is null)
            return Results.NotFound();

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
            var report = JsonSerializer.Deserialize<AgentReport>(body.ToArray(), JsonOptions);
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
