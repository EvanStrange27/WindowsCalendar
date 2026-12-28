using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using WindowsCalendar.Core;

namespace WindowsCalendar.Automation;

internal static class Program
{
    internal static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);
    private static readonly JsonSerializerOptions Output = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string ToJson(object value) => JsonSerializer.Serialize(value, Output);

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var options = args.ToList();
        var client = new DesktopClient(options.Remove("--demo"));

        if (options is ["mcp", "serve", "--stdio"])
        {
            await new McpServer(client).RunAsync();
            return 0;
        }
        if (options is ["--version"])
        {
            Console.WriteLine(Version);
            return 0;
        }
        if (options is ["--help"] or [])
        {
            Console.WriteLine("""
                wcal <类别> <操作> [--demo] [--input -] [--json]
                wcal mcp serve --stdio [--demo]
                wcal describe --json | --version | --help
                --demo 仅连接同一会话中运行的演示桌面。--input - 从标准输入读取 UTF-8 JSON。
                可用命令取决于桌面授权。先预览再提交，local 需在本机确认，preauthorized 会自动批准。
                """);
            foreach (var tool in ReadTools.All)
                Console.WriteLine($"  {tool.GetProperty("name").GetString()!.Replace('_', ' ')}    {tool.GetProperty("description")}");
            return 0;
        }

        options.Remove("--json");
        if (options is ["describe"])
        {
            Console.WriteLine(ToJson(new { tools = ReadTools.All }));
            return 0;
        }

        bool input = options is [.., "--input", "-"];
        if (input) options.RemoveRange(options.Count - 2, 2);
        if (options.Count is < 2 or > 4 || options.Any(o => o.Length == 0 || o.StartsWith('-')))
            return Print(DesktopClient.InvalidInput());
        string name = string.Join('_', options);
        if (!DesktopClient.IsSupported(name))
            return Print(DesktopClient.InvalidInput());

        try
        {
            var arguments = input ? StandardInput.ReadJson(singleLine: false) : DesktopClient.Empty;
            if (arguments.ValueKind != JsonValueKind.Object)
                return Print(DesktopClient.InvalidInput());
            return Print(await client.CallAsync(name, arguments));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Print(DesktopClient.InvalidInput());
        }
    }

    private static int Print(JsonElement result)
    {
        Console.WriteLine(ToJson(result));
        if (result.GetProperty("ok").GetBoolean()) return 0;
        return result.GetProperty("error").GetProperty("code").GetString() switch
        {
            "INVALID_INPUT" => 2,
            "UNAUTHORIZED" or "FORBIDDEN" or "READ_ONLY" => 3,
            "NOT_FOUND" or "TARGET_REQUIRED" => 4,
            "CONFLICT" or "PREVIEW_EXPIRED" or "IDEMPOTENCY_MISMATCH" => 5,
            "HOST_UNAVAILABLE" or "SOURCE_UNAVAILABLE" or "BUSY" => 6,
            "NEEDS_REVIEW" => 7,
            _ => 10
        };
    }
}

internal static class StandardInput
{
    private static readonly Stream Input = new BufferedStream(Console.OpenStandardInput());
    private static readonly byte[] Buffer = new byte[64 * 1024];

    // CLI consumes one document until EOF. MCP consumes one frame, draining oversized frames
    // through the following newline so no trailing text can become a separate request.
    public static JsonElement ReadJson(bool singleLine)
    {
        int count = 0;
        bool overflow = false;
        int value;
        while ((value = Input.ReadByte()) != -1 && (!singleLine || value != '\n'))
        {
            if (count == Buffer.Length) overflow = true;
            else Buffer[count++] = (byte)value;
        }
        if (overflow) throw new JsonException();
        if (value == -1 && count == 0) return default;
        ReadOnlySpan<byte> bytes = Buffer.AsSpan(0, count);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        if (!Utf8.IsValid(bytes)) throw new JsonException();
        return JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
    }
}
