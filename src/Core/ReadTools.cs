using System.Text.Json;

namespace WindowsCalendar.Core;

public static class ReadTools
{
    public static IReadOnlyList<JsonElement> All { get; } = Load();
    public static IReadOnlyList<JsonElement> Definitions { get; } = All.Where(t =>
        t.GetProperty("name").GetString() is "system_status" or "source_list" or "agenda_list"
            or "event_list" or "event_get" or "task_list" or "task_get").ToArray();

    public static bool ValidField(string tool, string field, JsonElement value) =>
        ToolInput.Valid(value, All.Single(t => t.GetProperty("name").ValueEquals(tool))
            .GetProperty("inputSchema").GetProperty("properties").GetProperty(field));

    private static JsonElement[] Load()
    {
        using var stream = typeof(ReadTools).Assembly.GetManifestResourceStream("tools.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.Clone()).ToArray();
    }

    public static string Error(string code, string message, bool retryable = false) =>
        JsonSerializer.Serialize(new { apiVersion = "1", ok = false, asOf = DateTimeOffset.UtcNow,
            stale = true, error = new { code, message, retryable } });
}
