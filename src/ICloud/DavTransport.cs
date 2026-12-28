using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace WindowsCalendar.ICloud;

internal sealed partial class DavTransport : IDisposable
{
    private readonly HttpClient http;
    internal Uri Root { get; }

    internal DavTransport(string account, string password, bool mainlandChina, HttpMessageHandler? handler)
    {
        Root = new Uri(mainlandChina ? "https://caldav.icloud.com.cn/" : "https://caldav.icloud.com/");
        if (string.IsNullOrWhiteSpace(account) || account.Contains(':') || account.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(password))
            throw new CalDavException("请填写 Apple 账户和 App 专用密码。");

        files = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false },
            disposeHandler: handler == null)
        {
            Timeout = TimeSpan.FromSeconds(60),
            MaxResponseContentBufferSize = Core.EventFiles.MaxBytes
        };
        http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }, disposeHandler: handler is null)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account + ":" + password)));
    }

    internal static Uri Resolve(Uri origin, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || href.Contains('\\') || href.Any(char.IsControl) ||
            !Uri.TryCreate(origin, href, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 ||
            !Regex.IsMatch(uri.IdnHost, @"\A(?:p[0-9]{1,4}-)?caldav\.icloud\.com(?:\.cn)?\z") ||
            Regex.IsMatch(uri.AbsolutePath, "%(?:2[fF]|5[cC]|25|00)"))
            throw new CalDavException("已阻止不受信任的日历地址。");
        if (uri.IdnHost.EndsWith(".cn", StringComparison.Ordinal) !=
            origin.IdnHost.EndsWith(".cn", StringComparison.Ordinal))
            throw new CalDavException("iCloud 服务地区不符，请重新选择地区后连接。");
        return uri;
    }

    internal static Uri Child(Uri parent, string? href, bool collection = false)
    {
        var uri = Resolve(parent, href);
        if (!parent.IsBaseOf(uri) || uri.Segments.Length != parent.Segments.Length + 1 ||
            (!collection && uri.AbsolutePath.EndsWith('/')))
            throw new CalDavException("收到超出所选日历范围的地址。");
        return collection && !uri.AbsolutePath.EndsWith('/') ? new Uri(uri.AbsoluteUri + "/") : uri;
    }

    internal async Task<HttpResponseMessage> ResourceAsync(Uri collection, string path, CancellationToken ct,
        string? body = null, string? version = null)
    {
        var parent = Resolve(Root, collection.AbsoluteUri);
        var address = Child(parent, path);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Put, address);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "text/calendar");
            if (version == null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            else if (EventDocument.Strong(version)) request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(version));
            else throw new CalDavException("缺少日程强版本。");
        }
        // Unlike service discovery, member operations never follow redirects.
        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> MoveAsync(Uri collection, string path, Uri destination,
        string newPath, string version, CancellationToken ct)
    {
        var source = Child(Resolve(Root, collection.AbsoluteUri), path);
        var target = Child(Resolve(Root, destination.AbsoluteUri), newPath);
        if (source.Authority != target.Authority || source == target || !EventDocument.Strong(version))
            throw new CalDavException("无法确认移动目标或日程版本。");
        using var request = new HttpRequestMessage(new HttpMethod("MOVE"), source);
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(version));
        request.Headers.Add("Destination", target.AbsoluteUri);
        request.Headers.Add("Overwrite", "F");
        request.Headers.Add("Schedule-Reply", "F");
        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> DeleteAsync(Uri collection, string path, string version, CancellationToken ct,
        Uri? copy = null, string? copyVersion = null)
    {
        if (!EventDocument.Strong(version)) throw new CalDavException("缺少日程强版本。");
        var address = Child(Resolve(Root, collection.AbsoluteUri), path);
        using var request = new HttpRequestMessage(HttpMethod.Delete, address);
        if (copy != null)
        {
            if (Resolve(Root, copy.AbsoluteUri).Authority != address.Authority || address == copy ||
                copyVersion == null || !EventDocument.Strong(copyVersion))
                throw new CalDavException("无法确认日程副本。");
            request.Headers.Add("If", $"<{copy.AbsoluteUri}> ([{copyVersion}])");
        }
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(version));
        request.Headers.Add("Schedule-Reply", "F");
        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }

    internal static TimeSpan? RetryDelay(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        return header?.Delta ?? header?.Date - DateTimeOffset.UtcNow;
    }

    internal async Task<(Uri Origin, XElement[] Rows)> ReportAsync(Uri uri, XElement body,
        string? depth, CancellationToken ct, bool discovery = false)
    {
        using var response = await SendAsync(discovery, uri, ct, body.ToString(SaveOptions.DisableFormatting), depth);
        if (response.StatusCode != HttpStatusCode.MultiStatus)
            throw new CalDavException("日历服务器没有返回多状态结果。");
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 2 * 1024 * 1024
            });
            var root = XElement.Load(reader);
            XNamespace dav = "DAV:";
            if (root.Name != dav + "multistatus")
                throw new CalDavException("日历服务器响应格式无效。");
            return (response.RequestMessage!.RequestUri!, root.Elements(dav + "response").ToArray());
        }
        catch (XmlException)
        {
            throw new CalDavException("无法读取日历服务器的 XML。");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(bool discovery, Uri uri, CancellationToken ct,
        string body, string? depth)
    {
        // Re-check against the user's original region before each authenticated request.
        var method = new HttpMethod(discovery ? "PROPFIND" : "REPORT");
        for (int hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(method, Resolve(Root, uri.AbsoluteUri));
            request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
            if (depth is not null)
                request.Headers.Add("Depth", depth);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new CalDavException("iCloud 请求超时。", retryable: true);
            }
            catch (HttpRequestException)
            {
                throw new CalDavException("无法连接 iCloud 或响应过大。", retryable: true);
            }
            if (response.IsSuccessStatusCode)
            {
                response.RequestMessage ??= request;
                return response;
            }
            using (response)
            {
                if (discovery && (int)response.StatusCode is 301 or 302 or 307 or 308)
                {
                    uri = Resolve(uri, response.Headers.Location?.OriginalString);
                    continue;
                }
                throw new CalDavException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "iCloud 登录失败，请检查账户和 App 专用密码。",
                    HttpStatusCode.Forbidden => "没有权限访问此日历。",
                    HttpStatusCode.NotFound => "日历或日程已不可用。",
                    HttpStatusCode.TooManyRequests => "iCloud 请求过于频繁，请稍后再试。",
                    _ => $"iCloud 请求失败（{(int)response.StatusCode}）。"
                }, (int)response.StatusCode is 408 or 429 or >= 500, RetryDelay(response)) { Status = response.StatusCode };
            }
        }
        throw new CalDavException("iCloud 重定向次数过多。");
    }

    public void Dispose()
    {
        http.DefaultRequestHeaders.Authorization = null;
        http.Dispose();
        files.Dispose();
    }
}
