using System.Text.Json;
using WindowsCalendar.Core;

namespace WindowsCalendar.Automation;

// No listener, background queries, or transport-specific data store.
internal sealed class McpServer(DesktopClient client)
{
    private enum Phase { New, Initializing, Ready }
    private Phase phase;

    public async Task RunAsync()
    {
        while (true)
        {
            try
            {
                var request = StandardInput.ReadJson(singleLine: true);
                if (request.ValueKind == JsonValueKind.Undefined) return;
                var reply = await DispatchAsync(request);
                if (reply != null) Console.WriteLine(Program.ToJson(reply));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                Console.WriteLine(Program.ToJson(Failure(null, -32700, "Parse error")));
            }
        }
    }

    private static object Failure(JsonElement? id, int code, string message) =>
        new { jsonrpc = "2.0", id, error = new { code, message } };

    private static string? StringProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    private async Task<object?> DispatchAsync(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object ||
            StringProperty(request, "jsonrpc") != "2.0" || StringProperty(request, "method") is not string method)
            return Failure(null, -32600, "Invalid Request");

        if (!request.TryGetProperty("id", out var id))
        {
            if (method == "notifications/initialized" && phase == Phase.Initializing)
                phase = Phase.Ready;
            return null;
        }
        if (id.ValueKind != JsonValueKind.String &&
            !(id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out _)))
            return Failure(null, -32600, "Invalid Request");

        object Success(object result) => new { jsonrpc = "2.0", id, result };
        object InvalidParams() => Failure(id, -32602, "Invalid params");
        var parameters = request.TryGetProperty("params", out var provided) ? provided : DesktopClient.Empty;
        if (parameters.ValueKind != JsonValueKind.Object) return InvalidParams();

        switch (method)
        {
            case "ping":
                return Success(new { });
            case "initialize":
                if (phase != Phase.New) return Failure(id, -32600, "Already initialized");
                if (StringProperty(parameters, "protocolVersion") is not string version ||
                    !parameters.TryGetProperty("capabilities", out var capabilities) ||
                    capabilities.ValueKind != JsonValueKind.Object ||
                    !parameters.TryGetProperty("clientInfo", out var info) ||
                    info.ValueKind != JsonValueKind.Object ||
                    StringProperty(info, "name") == null || StringProperty(info, "version") == null)
                    return InvalidParams();
                phase = Phase.Initializing;
                return Success(new
                {
                    protocolVersion = version == "2025-06-18" ? version : "2025-11-25",
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "windowscalendar", version = Program.Version }
                });
            case "tools/list" or "tools/call" when phase != Phase.Ready:
                return Failure(id, -32002, "Server not initialized");
            case "tools/list":
                if (parameters.TryGetProperty("cursor", out _)) return InvalidParams();
                var status = await client.CallAsync("system_status", DesktopClient.Empty);
                var names = new HashSet<string?> { "system_status" };
                if (status.GetProperty("ok").GetBoolean())
                {
                    var data = status.GetProperty("data");
                    if (data.TryGetProperty("availableTools", out var available))
                        names.UnionWith(available.EnumerateArray().Select(t => t.GetString()));
                    else if (StringProperty(data, "access") == "read")
                        names.UnionWith(ReadTools.Definitions.Select(t => t.GetProperty("name").GetString()));
                }
                var tools = ReadTools.All.Where(t => names.Contains(t.GetProperty("name").GetString()));
                return Success(new { tools });
            case "tools/call":
                if (StringProperty(parameters, "name") is not string name || !DesktopClient.IsSupported(name))
                    return InvalidParams();
                var arguments = parameters.TryGetProperty("arguments", out var body) ? body : DesktopClient.Empty;
                if (arguments.ValueKind != JsonValueKind.Object) return InvalidParams();
                var result = await client.CallAsync(name, arguments);
                return Success(new
                {
                    content = new[] { new { type = "text", text = Program.ToJson(result) } },
                    structuredContent = result,
                    isError = !result.GetProperty("ok").GetBoolean()
                });
            default:
                return Failure(id, -32601, "Method not found");
        }
    }
}
