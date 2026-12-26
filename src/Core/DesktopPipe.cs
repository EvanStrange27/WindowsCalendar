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
    public static string Name(bool demo) => $"WindowsCalendar.v1.{Session}.{(demo ? "Demo" : "User")}";

    public static async Task<string> CallAsync(bool demo, string request, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", Name(demo), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(1800, cancellationToken);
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
