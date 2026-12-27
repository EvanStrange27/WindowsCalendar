using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace WindowsCalendar.Updater;

internal sealed class ReleaseDownload : IDisposable
{
    private const string Repository = "EvanStrange27/WindowsCalendar";
    private const string Zip = "WindowsCalendar-win-x64.zip";
    // Same publisher as scripts/Test-Release.ps1. Never import a key from the release.
    private const string Publisher = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAsA9Aeds/pmkIX9ruPJ7ysmKJp+nPlVysT8h+2VDDXL6tuLJmDLKTxeGMSFop7EAQWR3k0uEPIVdA7SOYxRinySz260MxjPpklmco6Z98DN10qW3JDgd2ao6kKySbRm6qi3tsUt1oIbne8zKXYArBJP78XKfkxbfrB9KQN9J30xa00Zukum3Dx8nod8C90SU5ie5PDjQ/XhYMDU+FOzEWz2dzJPeWvfbis+utiAVHgSRbltHtFvVp4qYtIsiFi+D0OJgPVXaSmL+cma0LZ8JrFwKDzBZh3p6r6Vn+ukRYAAxE5hEjot/AzLgyjKs5vM7sZsABSzPsyFY8gTd8TqhLT66eAOHJEqBg+qBmuSKaAqfAt+k0el8cndcYUoN2nkZqGWO4RW2Y8ljX5LiCmSe2iOI3A2Tak5zBR4NOyPuVNrH/MrbqS6Eb1eaPL9rxwf69x56CT6fRsg6BRWEB+O9wn8c/xX8XW9p4oyGJGfhzVtSBbY0bLdzwfAsZBbOwd/atAgMBAAE=";
    private readonly HttpClient http;

    internal ReleaseDownload(HttpMessageHandler? transport = null)
    {
        http = new(transport ?? new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsCalendar-Updater/1");
    }

    internal static bool Trusted(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.Host is "github.com" or "api.github.com" or "release-assets.githubusercontent.com" or
            "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    internal async Task FetchAsync(Uri uri, Stream output, long limit, CancellationToken stop,
        IProgress<double>? progress = null, string? accept = null)
    {
        for (int attempt = 0; attempt < 5 && Trusted(uri); attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (accept != null) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                response.Headers.Location is { } next)
            {
                uri = new Uri(uri, next);
                continue;
            }
            response.EnsureSuccessStatusCode();
            long? size = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.OK || size > limit) throw new InvalidDataException();
            await using var input = await response.Content.ReadAsStreamAsync(stop);
            byte[] buffer = new byte[81920];
            long count = 0;
            int previous = -1;
            while (true)
            {
                int n = await input.ReadAsync(buffer, stop);
                if (n == 0) break;
                count += n;
                if (count > limit) throw new InvalidDataException();
                await output.WriteAsync(buffer.AsMemory(0, n), stop);
                int percent = (int)(count * 100 / limit);
                if (percent != previous) progress?.Report(previous = percent);
            }
            if (count == 0 || size.HasValue && size != count) throw new InvalidDataException();
            return;
        }
        throw new InvalidDataException();
    }

    internal async Task<ActivationSlot> PrepareAsync(DirectoryInfo root, string tag, long bytes, string? digest,
        Version current, IProgress<double> progress, CancellationToken stop)
    {
        if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) || tag != "v" + version ||
            version <= current || version.Build < 0 || version.Revision != -1 || bytes is <= 0 or > 536870912)
            throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var baseUrl = $"https://github.com/{Repository}/releases/download/{tag}/";
        using var revision = new MemoryStream();
        await FetchAsync(new($"https://api.github.com/repos/{Repository}/commits/{tag}"), revision, 128,
            token, accept: "application/vnd.github.sha");
        string commit = Encoding.ASCII.GetString(revision.ToArray()).Trim();
        async Task<byte[]> Small(string name, long max)
        {
            using var data = new MemoryStream();
            await FetchAsync(new(baseUrl + name), data, max, token);
            return data.ToArray();
        }
        var raw = await Small("update.json", 2 * 1024 * 1024);
        var signature = await Small("update.json.sig", 1024);
        var update = SignedUpdate.Verify(raw, signature, Convert.FromBase64String(Publisher),
            new(tag, commit, Zip, bytes, digest, current));
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, "update.json"), raw, token);
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, "update.json.sig"), signature, token);
        using var archive = new FileStream(Path.Combine(root.FullName, Zip), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await FetchAsync(new(baseUrl + Zip), archive, bytes, token, progress);
        token.ThrowIfCancellationRequested();
        return update.Stage(archive, root);
    }

    internal static SignedUpdate VerifyStage(DirectoryInfo root, string program, Version current, Version next, string commit)
    {
        byte[] Read(string name, int limit)
        {
            var path = Path.Combine(root.FullName, name);
            ActivationSlot.RequireRegular(path, false);
            if (new FileInfo(path).Length > limit) throw new InvalidDataException();
            return File.ReadAllBytes(path);
        }
        var raw = Read("update.json", 2 * 1024 * 1024);
        var signature = Read("update.json.sig", 1024);
        using var json = System.Text.Json.JsonDocument.Parse(raw);
        var update = SignedUpdate.Verify(raw, signature, Convert.FromBase64String(Publisher),
            new("v" + next, commit, Zip, json.RootElement.GetProperty("bytes").GetInt64(), null, current));
        foreach (var file in update.Files)
            if (!ProgramInstall.Matches(Path.Combine(program, file.Path), file)) throw new InvalidDataException();
        return update;
    }

    public void Dispose() => http.Dispose();
}
