using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using WindowsCalendar.Core;

static class UpdateChecks
{
    private const string Api = "https://api.github.com/repos/EvanStrange27/WindowsCalendar";
    private const string Latest = Api + "/releases/latest";
    private static readonly string Current = "v" + typeof(UpdateCheck).Assembly.GetName().Version!.ToString(3);

    private sealed class Mock(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri is not (Api or Latest) ||
                request.Headers.Authorization != null || request.Headers.UserAgent.Count == 0 || request.Content != null)
                throw new Exception("Only anonymous GitHub metadata GETs are allowed");
            return Task.FromResult(reply(request));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private static HttpResponseMessage Release(string tag, bool draft = false, bool prerelease = false, bool incomplete = false)
    {
        string[] names = ["WindowsCalendar-win-x64.zip", "WindowsCalendar-Source.zip", "update.json", "update.json.sig", "SHA256SUMS.txt"];
        var assets = names.Skip(incomplete ? 1 : 0).Select(name => new { name, size = 1024, state = "uploaded" });
        return Json(JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, assets }));
    }

    private static string RunCheck(UpdateCheck check, bool demo = false) => check.CheckAsync(demo, default).GetAwaiter().GetResult();

    public static int Run()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception(label);
            passed++;
        }
        void Expect(Func<HttpResponseMessage> response, string text)
        {
            using var service = new UpdateCheck(new Mock(_ => response()));
            Check(RunCheck(service).Contains(text), $"Expected update message containing {text}");
        }

        var empty = new Mock(r => r.RequestUri!.AbsoluteUri == Latest
            ? new(HttpStatusCode.NotFound) : Json("""{"full_name":"EvanStrange27/WindowsCalendar","private":false}"""));
        using (var service = new UpdateCheck(empty))
        {
            Check(RunCheck(service, true).Contains("不联网") && empty.Count == 0, "Demo isolation");
            Check(RunCheck(service).Contains("暂无可安装版本") && empty.Count == 2, "Reachable repository without releases");
        }
        Expect(() => new(HttpStatusCode.NotFound), "找不到公开仓库");
        Expect(() => new(HttpStatusCode.BadGateway), "502");
        Expect(() => new(HttpStatusCode.Redirect), "302");
        Expect(() => throw new HttpRequestException("Offline"), "网络");
        Expect(() => throw new TaskCanceledException(), "超时");
        Expect(() => Json("not JSON"), "无法验证");
        Expect(() => Release("v99.0.0", draft: true), "暂无可安装版本");
        Expect(() => Release("v99.0.0", prerelease: true), "暂无可安装版本");
        Expect(() => Release("v0.0.0"), "不会降级");
        Expect(() => Release(Current), "已是最新");
        Expect(() => Release("v99.0.0"), "发现稳定版");
        Expect(() => Release("v99.0.0", incomplete: true), "WindowsCalendar-win-x64.zip");
        foreach (string tag in new[] { "99.0.0", "v01.0.0", "v99.0", "v99.0.0-beta", "v99.0.0.1" })
            Expect(() => Release(tag), "无法验证");

        int attempts = 0;
        using (var service = new UpdateCheck(new Mock(request =>
        {
            if (++attempts == 1) return new(HttpStatusCode.NotModified);
            if (attempts == 2)
            {
                var ok = Release(Current);
                ok.Headers.ETag = new EntityTagHeaderValue("\"release\"");
                return ok;
            }
            if (request.Headers.IfNoneMatch.Single().Tag != "\"release\"") throw new Exception("Missing ETag");
            return new(attempts == 3 ? HttpStatusCode.NotModified : HttpStatusCode.ServiceUnavailable);
        })))
        {
            var first = RunCheck(service);
            Check(first.Contains("已是最新") && attempts == 2, "304 without cache retries once");
            Check(RunCheck(service) == first && attempts == 3, "304 with cache");
            Check(RunCheck(service).Contains("上次成功检查"), "Retain previous check time");
        }
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            var limited = new Mock(_ =>
            {
                var response = new HttpResponseMessage(status);
                if (status == HttpStatusCode.Forbidden)
                    response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString());
                else response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
                return response;
            });
            using var service = new UpdateCheck(limited);
            Check(RunCheck(service).Contains("限制访问") && RunCheck(service).Contains("限制访问") && limited.Count == 1,
                "Respect rate limits");
        }
        return passed;
    }
}
