using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace WindowsCalendar.ICloud;

/// <summary>A read-only calendar feed. Its URL may contain a secret and stays out of projections.</summary>
public sealed partial class IcsSubscription
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SocketsHttpHandler Direct = Transport(false);
    private static readonly SocketsHttpHandler SystemRoute = Transport(true);

    private static SocketsHttpHandler Transport(bool proxy) => new()
    {
        UseCookies = false,
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = proxy ? TimeSpan.Zero : TimeSpan.FromMinutes(5),
        ConnectCallback = (context, ct) => ConnectAsync(context.DnsEndPoint, proxy, ct)
    };

    private readonly Uri address;
    private readonly HttpMessageHandler? handler;
    public CloudCalendar Calendar { get; }
    public AppleHolidayCalendar? Holidays { get; }

    public IcsSubscription(string name, string url) : this(name, url, null) { }

    internal IcsSubscription(string name, string url, HttpMessageHandler? handler)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new CalDavException("请填写 1 至 80 个字符的订阅名称。");
        this.handler = handler;
        address = ValidateAddress(url);
        Holidays = AppleHolidayCalendar.Catalog.FirstOrDefault(h => address.AbsoluteUri == h.Url);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri)));
        Calendar = new CloudCalendar("ics:" + digest, new Uri("urn:ics:" + digest), name.Trim(), Holidays?.Color ?? "#00898A", false);
    }

    private static Uri ValidateAddress(string url)
    {
        url = url?.Trim() ?? "";
        if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
        if (url.Length <= 4096 && !url.Contains('\\') && !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
            !uri.IsLoopback && uri.HostNameType == UriHostNameType.Dns)
        {
            try
            {
                string host = uri.IdnHost.TrimEnd('.');
                if (host.Length <= 253 && host.Contains('.') &&
                    !new[] { ".local", ".localhost", ".internal", ".home.arpa", ".lan" }
                    .Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase))) return uri;
            }
            catch (UriFormatException) { /* Invalid internationalized host. */ }
        }
        throw new CalDavException("请使用公网 HTTPS 或 webcal 订阅链接，不能包含账号密码、非标准端口或片段。");
    }

    private static readonly IPNetwork[] ExcludedNetworks = [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20")
    ];
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool PublicAddress(IPAddress ip) =>
        (ip.AddressFamily == AddressFamily.InterNetwork || GlobalV6.Contains(ip)) &&
        !ExcludedNetworks.Any(range => range.Contains(ip));

    // Resolve once per connection, then pass the vetted addresses directly to the socket.
    // The HTTP handler still verifies TLS using the original hostname.
    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool useSystemProxy, CancellationToken ct)
    {
        if (endpoint.Port != 443) throw new HttpRequestException();
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host.TrimEnd('.') + ".", ct).ConfigureAwait(false);
        var route = ResolveRoute(endpoint.Host, addresses, useSystemProxy ? WindowsProxy : null);
        if (route != null) return await TunnelAsync(route, addresses, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<CalendarSnapshot> ReadAsync(DateTimeOffset from, DateTimeOffset toExclusive,
        CancellationToken ct = default, bool useSystemProxy = false)
    {
        int limit = Holidays == null ? 212 : 1097;
        if (from >= toExclusive || toExclusive - from > TimeSpan.FromDays(limit))
            throw new CalDavException($"请选择不超过 {limit} 天的有效日期范围。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(handler ?? (useSystemProxy ? SystemRoute : Direct), disposeHandler: false) { MaxResponseContentBufferSize = MaxBytes };
        var token = deadline.Token;
        try
        {
            var target = address;
            for (int hop = 0; hop <= 3; hop++)
            {
                token.ThrowIfCancellationRequested();
                using var response = await http.GetAsync(target, token).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (response.Headers.Location is not { } redirect || !Uri.TryCreate(target, redirect, out var next) ||
                        next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.IdnHost != address.IdnHost ||
                        next.UserInfo.Length != 0 || next.Fragment.Length != 0)
                        throw new CalDavException("订阅发生跨站或无效跳转，请使用最终 HTTPS 链接。");
                    target = next;
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new CalDavException($"订阅读取失败（{(int)response.StatusCode}）。",
                        (int)response.StatusCode is 408 or 429 or >= 500);
                var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                var text = StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
                return await Task.Run(() => EventDocument.ReadSubscription(Calendar, text, from, toExclusive, token, Holidays),
                    token).ConfigureAwait(false);
            }
            throw new CalDavException("订阅跳转次数过多，请使用最终 HTTPS 链接。");
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new CalDavException("订阅读取超时。", retryable: true);
        }
        catch (DecoderFallbackException) { throw new CalDavException("订阅内容不是有效的 UTF-8 文本。"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or FormatException)
        {
            // HTTP exceptions may include the full URL, including private path and query.
            throw new CalDavException(useSystemProxy ? "订阅读取失败，请检查系统代理、公网地址和 4 MiB 大小限制。" :
                "无法连接订阅服务或响应超过 4 MiB。", retryable: true);
        }
    }
}
