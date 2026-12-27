using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace WindowsCalendar.ICloud;

public sealed partial class IcsSubscription
{
    // Only the origin is needed by Windows. Never send a subscription path or key to a PAC script.
    private static Uri? WindowsProxy(Uri origin)
    {
        var settings = WebRequest.GetSystemWebProxy();
        return settings.IsBypassed(origin) ? null : settings.GetProxy(origin);
    }

    internal static Uri? ResolveRoute(string host, IPAddress[] addresses, Func<Uri, Uri?>? proxy)
    {
        if (addresses.Length == 0 || !addresses.All(PublicAddress)) throw new HttpRequestException();
        var origin = new UriBuilder("https", host).Uri;
        if (proxy?.Invoke(origin) is not { } via || via == origin) return null;
        if (via.Scheme is not ("http" or "https") || via.UserInfo.Length != 0 || via.Port < 1 ||
            via.Fragment.Length != 0 || via.PathAndQuery != "/") throw new HttpRequestException();
        return via;
    }

    // The trusted, user-configured proxy can be local. Only a pre-validated numeric destination
    // goes into CONNECT. SocketsHttpHandler negotiates origin TLS with the *original* host.
    private static async Task<Stream> TunnelAsync(Uri via, IPAddress[] addresses, CancellationToken ct)
    {
        foreach (var ip in addresses.OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork))
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            Stream? stream = null;
            try
            {
                await socket.ConnectAsync(via.IdnHost, via.Port, ct).ConfigureAwait(false);
                stream = new NetworkStream(socket, ownsSocket: true);
                if (via.Scheme == "https")
                {
                    var tls = new SslStream(stream);
                    stream = tls;
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = via.IdnHost },
                        ct).ConfigureAwait(false);
                }
                if (await EstablishTunnelAsync(stream, ip, ct).ConfigureAwait(false))
                {
                    var ready = stream;
                    stream = null;
                    return ready;
                }
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            finally { stream?.Dispose(); }
        }
        throw new HttpRequestException();
    }

    internal static async Task<bool> EstablishTunnelAsync(Stream stream, IPAddress ip, CancellationToken ct)
    {
        if (!PublicAddress(ip)) throw new HttpRequestException();
        var authority = new IPEndPoint(ip, 443).ToString();
        var request = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        var header = new byte[8192];
        int used = 0;
        while (used < header.Length)
        {
            int read = await stream.ReadAsync(header.AsMemory(used), ct).ConfigureAwait(false);
            if (read == 0) break;
            used += read;
            var end = header.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            if (end != used - 4) break;
            var line = Encoding.ASCII.GetString(header, 0, Array.IndexOf(header, (byte)'\r', 0, used));
            var parts = line.Split(' ', 3);
            if (parts.Length < 2 || parts[0] is not ("HTTP/1.0" or "HTTP/1.1")) break;
            if (parts[1] == "200") return true;
            if (parts[1] is "502" or "503" or "504") return false;
            break;
        }
        throw new HttpRequestException();
    }
}
