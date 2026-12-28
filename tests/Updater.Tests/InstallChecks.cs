using System.Net;
using System.Security.Cryptography;
using WindowsCalendar.Updater;

internal static class InstallChecks
{
    private sealed class Transport(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(response());
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var github = new Uri("https://github.com/release");
        foreach (var invalid in new[] { "http://github.com/test", "https://github.com.evil.invalid/x",
            "https://user@github.com/x", "https://github.com:1234/x" })
            check(!ReleaseDownload.Trusted(new(invalid)), "Only HTTPS publisher and asset hosts");
        var redirect = new Transport(() => new(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri("https://unrelated.invalid") } });
        using var download = new ReleaseDownload(redirect);
        try { await download.FetchAsync(github, Stream.Null, 10, default); throw new Exception(); }
        catch (InvalidDataException) { check(redirect.Calls == 1, "Validate every redirect"); }
        using var large = new ReleaseDownload(new Transport(() => new(HttpStatusCode.OK)
            { Content = new ByteArrayContent([1, 2, 3]) }));
        try { await large.FetchAsync(github, Stream.Null, 2, default); throw new Exception(); }
        catch (InvalidDataException) { check(true, "Bound download"); }

        var root = Directory.CreateTempSubdirectory();
        try
        {
            string live = root.CreateSubdirectory("程序").FullName;
            string next = root.CreateSubdirectory("stage").FullName;
            string Backup() => Path.Combine(root.FullName, Guid.NewGuid().ToString("N"));
            var target = Path.Combine(live, "app.dll");
            var extra = Path.Combine(live, "new.dll");
            var user = Path.Combine(live, "custom.txt");
            File.WriteAllText(target, "old");
            File.WriteAllText(user, "keep");
            PackageFile Payload(string name)
            {
                byte[] content = "updated"u8.ToArray();
                File.WriteAllBytes(Path.Combine(next, name), content);
                return new(name, content.Length, Convert.ToHexString(SHA256.HashData(content)));
            }
            PackageFile[] files = [Payload("app.dll"), Payload("new.dll")];
            using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { ProgramInstall.Apply(live, next, Backup(), files, () => { }); throw new Exception(); }
                catch (IOException) { check(!File.Exists(extra), "A locked file postpones the whole update"); }
            }
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { ProgramInstall.Apply(live, next, Backup(), [files[1], files[0]], () => { }); throw new Exception(); }
                catch (IOException) { check(!File.Exists(extra), "A reader denying rename blocks the update before installation"); }
            }
            using var oldReader = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            FileStream? newReader = null;
            try
            {
                ProgramInstall.Apply(live, next, Backup(), files, () =>
                {
                    newReader = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    throw new IOException();
                });
                throw new Exception();
            }
            catch (IOException)
            {
                check(File.ReadAllText(target) == "old" && !File.Exists(extra) && newReader?.ReadByte() == 'u',
                    "Failed startup rolls back signed files with active readers on both versions");
            }
            finally { newReader?.Dispose(); }
            string backup = Backup();
            ProgramInstall.Apply(live, next, backup, files, () => check(File.ReadAllText(target) == "updated", "Probe sees updated code"));
            check(oldReader.ReadByte() == 'o', "An existing client still reads its original image across replacement");
            check(File.ReadAllText(Path.Combine(backup, "app.dll")) == "old" && File.ReadAllText(extra) == "updated" &&
                File.ReadAllText(user) == "keep", "Update backs up the original and leaves unrelated files untouched");
        }
        finally { root.Delete(true); }
    }
}
