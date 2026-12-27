using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace WindowsCalendar.Core;

public static class DesktopPipe
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string Session = $"{WindowsIdentity.GetCurrent().User!.Value}.{Process.GetCurrentProcess().SessionId}";
    // Test isolation only accepts normalized IDs, never paths or new account scopes.
    public static string DemoScope { get; } = Guid.TryParseExact(Environment.GetEnvironmentVariable(
        "WCAL_DEMO_SESSION"), "N", out var id) ? $"Demo-{id:N}" : "Demo";
    public static string Name(bool demo) => $"WindowsCalendar.v1.{Session}.{(demo ? DemoScope : "User")}";

    public static async Task<string> CallAsync(bool demo, string request, CancellationToken cancellationToken,
        Action<Microsoft.Win32.SafeHandles.SafePipeHandle>? connected = null)
    {
        using var pipe = new NamedPipeClientStream(".", Name(demo), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(1800, cancellationToken);
        connected?.Invoke(pipe.SafePipeHandle);
        await SendAsync(pipe, request, cancellationToken);
        return await ReceiveAsync(pipe, cancellationToken);
    }

    public static async Task SendAsync(Stream stream, string text, CancellationToken ct)
    {
        byte[] body = Utf8.GetBytes(text);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
    }

    public static async Task<string> ReceiveAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > 65536) throw new IOException("Invalid frame size.");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        try { return Utf8.GetString(body); }
        catch (DecoderFallbackException e) { throw new IOException("Invalid encoding.", e); }
    }
}
