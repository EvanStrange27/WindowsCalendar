using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace WindowsCalendar.Core;

public sealed record StableRelease(string Tag, long Bytes, string? Digest);

/// <summary>Shared, manual, anonymous metadata check. Never downloads or executes assets.</summary>
public sealed class UpdateCheck : IDisposable
{
    private const string Repository = "EvanStrange27/WindowsCalendar";
    private const string Api = "https://api.github.com/repos/" + Repository;
    private const string Releases = "https://github.com/" + Repository + "/releases";
    private const string Empty = "暂无可安装版本。";
    private static readonly Version Current = Version.Parse(typeof(UpdateCheck).Assembly.GetName().Version!.ToString(3));
    private readonly HttpClient http;
    private EntityTagHeaderValue? etag;
    private string? cached;
    private StableRelease? cachedRelease;
    public StableRelease? Available { get; private set; }
    private DateTimeOffset? lastSuccess;
    private DateTimeOffset retryAt;
    private int checking;

    public UpdateCheck() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    public UpdateCheck(HttpMessageHandler handler)
    {
        http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"WindowsCalendar/{Current}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<string> CheckAsync(bool demo, CancellationToken ct)
    {
        if (demo) return $"演示模式不联网，{Empty}";
        if (Interlocked.Exchange(ref checking, 1) != 0) return "正在检查更新，请稍候。";
        try
        {
            Available = null;
            if (DateTimeOffset.UtcNow < retryAt) return Limited();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            return await CheckLatestAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ct.IsCancellationRequested ? "已取消更新检查。" : Failed("检查更新超时，请稍后重试。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Failed("无法连接 GitHub，请检查网络后重试。");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return Failed($"无法验证 GitHub 返回的版本信息。请查看官方发行页 {Releases}");
        }
        finally { Volatile.Write(ref checking, 0); }
    }

    private async Task<string> CheckLatestAsync(CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + "/releases/latest");
            if (etag != null && cached != null) request.Headers.IfNoneMatch.Add(etag);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (cached != null && etag != null) { Available = cachedRelease; return Success(cached); }
                continue; // Once without cached metadata.
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                etag = null;
                cached = null;
                // GitHub also uses 404 for missing/inaccessible repositories.
                using var repo = await http.GetAsync(Api, ct).ConfigureAwait(false);
                if (repo.StatusCode != HttpStatusCode.OK) return Failure(repo);
                var metadata = await ReadAsync(repo, ct).ConfigureAwait(false);
                if (metadata.GetProperty("full_name").GetString() != Repository ||
                    metadata.GetProperty("private").GetBoolean()) return Failed("无法确认公开仓库地址。");
                return Success(Empty);
            }
            if (response.StatusCode != HttpStatusCode.OK) return Failure(response);
            var release = await ReadAsync(response, ct).ConfigureAwait(false);
            cached = Summarize(release);
            cachedRelease = Available;
            etag = response.Headers.ETag;
            return Success(cached);
        }
        return Failed("未获得可用的版本信息，请稍后重试。");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
            new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });

    private string Summarize(JsonElement release)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            return $"已忽略草稿或预发布版，{Empty}";
        string? tag = release.GetProperty("tag_name").GetString();
        if (tag is not ['v', ..] || !Version.TryParse(tag.AsSpan(1), out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != $"v{version}") throw new JsonException();
        if (version == Current) return $"当前已是最新稳定版 {tag}。";
        if (version < Current) return $"本机 v{Current} 高于稳定版 {tag}，不会降级。";

        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        foreach (string expected in new[] { "WindowsCalendar-win-x64.zip", "WindowsCalendar-Source.zip",
            "update.json", "update.json.sig", "SHA256SUMS.txt" })
        {
            var matches = assets.Where(a => a.GetProperty("name").ValueEquals(expected)).ToArray();
            if (matches.Length != 1 || !matches[0].GetProperty("state").ValueEquals("uploaded") ||
                matches[0].GetProperty("size").GetInt64() <= 0)
                return $"稳定版 {tag} 的 {expected} 缺失或异常，无法安装。请查看官方发行页 {Releases}";
        }
        var zip = assets.Single(a => a.GetProperty("name").ValueEquals("WindowsCalendar-win-x64.zip"));
        long size = zip.GetProperty("size").GetInt64();
        if (size > 536870912) throw new JsonException();
        Available = new(tag, size, zip.TryGetProperty("digest", out var hash) ? hash.GetString() : null);
        return $"发现稳定版 {tag}，约 {size / 1048576d:0.0} MB。下载后将验证签名并重新启动应用。";
    }

    private string Failure(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
        {
            var now = DateTimeOffset.UtcNow;
            var retry = response.Headers.RetryAfter;
            if (retry?.Delta is { } delay) retryAt = now + delay;
            else if (retry?.Date is { } date) retryAt = date;
            else if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
                long.TryParse(values.FirstOrDefault(), out long seconds) && seconds is > 0 and <= 253402300799)
                retryAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (retryAt <= now) retryAt = now.AddMinutes(1);
            return Limited();
        }
        return response.StatusCode == HttpStatusCode.NotFound
            ? Failed("找不到公开仓库，或当前无法访问。")
            : Failed($"GitHub 暂不可用（HTTP {(int)response.StatusCode}），请稍后重试。");
    }

    private string Limited() => Failed($"GitHub 限制访问，请在 {retryAt.LocalDateTime:MM-dd HH:mm:ss} 后重试。");
    private string Failed(string message) =>
        lastSuccess is { } last ? $"{message} 上次成功检查于 {last.LocalDateTime:MM-dd HH:mm}。" : message;

    private string Success(string message)
    {
        lastSuccess = DateTimeOffset.UtcNow;
        return message;
    }

    public void Dispose() => http.Dispose();
}
