using System.Text;
using System.Text.Json;
using WindowsCalendar.Core;

namespace WindowsCalendar.Automation;

// Both transports delegate authorization, input validation and querying to the same desktop.
internal sealed class DesktopClient(bool demo)
{
    public static readonly JsonElement Empty = JsonElement.Parse("{}");
    public static bool IsSupported(string name) =>
        ReadTools.All.Any(tool => tool.GetProperty("name").ValueEquals(name));

    public static JsonElement InvalidInput() =>
        JsonElement.Parse(ReadTools.Error("INVALID_INPUT", "请检查命令和 JSON 参数。运行 wcal --help 查看用法。"));

    public async Task<JsonElement> CallAsync(string name, JsonElement arguments)
    {
        string request = Program.ToJson(new { name, arguments });
        if (Encoding.UTF8.GetByteCount(request) > 65536) return InvalidInput();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(
            name.StartsWith("note_", StringComparison.Ordinal) || name == "file_download" ? 245 : 10));
        try
        {
            string response = await DesktopPipe.CallAsync(demo, request, timeout.Token);
            var result = JsonElement.Parse(response);
            if (result.GetProperty("apiVersion").ValueEquals("1") &&
                (result.GetProperty("ok").GetBoolean()
                    ? result.GetProperty("data").ValueKind == JsonValueKind.Object
                    : result.GetProperty("error").GetProperty("code").ValueKind == JsonValueKind.String))
                return result;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            return JsonElement.Parse(ReadTools.Error("HOST_UNAVAILABLE",
                demo ? "请先启动 WindowsCalendar --demo。" : "请先在本机启动 WindowsCalendar。", true));
        }
        catch (UnauthorizedAccessException)
        {
            return JsonElement.Parse(ReadTools.Error("UNAUTHORIZED", "无法连接当前用户会话的桌面实例。"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Never send an unexpected pipe payload or exception details to the caller.
        }
        return JsonElement.Parse(ReadTools.Error("INTERNAL_ERROR", "桌面返回了无法识别的结果。"));
    }
}
