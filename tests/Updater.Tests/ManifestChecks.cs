using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WindowsCalendar.Updater;

internal static class ManifestChecks
{
    internal static readonly string Commit = new('a', 40);
    internal static readonly string Digest = new('B', 64);
    internal static readonly AssetIdentity Asset = new("v1.2.3", Commit, "WindowsCalendar-win-x64.zip",
        4096, "sha256:" + Digest.ToLowerInvariant(), new(1, 1, 0));

    internal static UpdateManifest Example => new(1, "EvanStrange27/WindowsCalendar", "1.2.3", Commit,
        "win-x64", Asset.Name, 4096, Digest, 1, SignedUpdate.RequiredFiles.Select(s => new PackageFile(s, 7, Digest)).ToArray());

    internal static byte[] Bytes(UpdateManifest value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static byte[] Sign(RSA key, byte[] bytes) =>
        key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

    internal static void ExpectRejected(Action action, Action<bool, string> check, string name)
    {
        try { action(); }
        catch (InvalidDataException) { check(true, name); return; }
        throw new InvalidOperationException("Accepted invalid fixture: " + name);
    }

    internal static void Run(Action<bool, string> check)
    {
        using var key = RSA.Create(2048);
        byte[] trust = key.ExportSubjectPublicKeyInfo();
        var spec = Example;
        var data = Bytes(spec);
        var signature = Sign(key, data);
        var release = SignedUpdate.Verify(data, signature, trust, Asset);
        check(release.Version == new Version(1, 2, 3) && release.Commit == Commit &&
            release.FileCount == spec.Files.Length, "Valid PSS-signed raw UTF-8 manifest");
        check(SignedUpdate.Verify(data, signature, trust, Asset with { Digest = null }).Version == release.Version,
            "Optional upstream digest does not replace signature");
        using var other = RSA.Create(2048);
        void Reject(Action action, string name) => ExpectRejected(action, check, name);
        Reject(() => SignedUpdate.Verify(data, signature, other.ExportSubjectPublicKeyInfo(), Asset), "Other issuer");
        Reject(() => SignedUpdate.Verify([.. data, 32], signature, trust, Asset), "Changed wire bytes");
        Reject(() => SignedUpdate.Verify(data, [], trust, Asset), "Absent signature");
        Reject(() => SignedUpdate.Verify(data, signature, [], Asset), "Missing trusted key");
        Reject(() => SignedUpdate.Verify(data, signature, [.. trust, 1], Asset), "Trailing key material");
        foreach (var item in new[]
        {
            Asset with { Tag = "v1.2.4" }, Asset with { Commit = new string('0', 40) },
            Asset with { Name = "other.zip" }, Asset with { Bytes = 4095 }, Asset with { Digest = "sha256:0" },
            Asset with { Current = new(1, 2, 3) }, Asset with { Current = new(2, 0, 0) }
        }) Reject(() => SignedUpdate.Verify(data, signature, trust, item), "Cross-check release identity and upgrade");

        void BadBytes(byte[] bytes) => Reject(() => SignedUpdate.Verify(bytes, Sign(key, bytes), trust, Asset),
            "Malformed signed JSON");
        BadBytes(Encoding.UTF8.GetBytes("{\"schema\":1," + Encoding.UTF8.GetString(data, 1, data.Length - 1)));
        BadBytes(Encoding.UTF8.GetBytes("{\"unknown\":false," + Encoding.UTF8.GetString(data, 1, data.Length - 1)));
        BadBytes("{}"u8.ToArray());
        BadBytes("null"u8.ToArray());
        BadBytes(new byte[2 * 1024 * 1024 + 1]);
        void Bad(UpdateManifest value) => BadBytes(Bytes(value));
        Bad(spec with { Schema = 2 });
        Bad(spec with { Repository = "Other/Calendar" });
        Bad(spec with { Architecture = "win-arm64" });
        Bad(spec with { Version = "01.2.3" });
        Bad(spec with { MinUpdater = 2 });
        Bad(spec with { Files = spec.Files.Skip(1).ToArray() });
        Bad(spec with { Files = [.. spec.Files, spec.Files[0]] });
        Bad(spec with { Files = [.. spec.Files, null!] });
        Bad(spec with { Files = [.. spec.Files, new PackageFile("extra.dll", 1, null!)] });
        Bad(spec with { Files = [.. spec.Files, new PackageFile("huge.dll", 600_000_000, Digest)] });
        foreach (var name in new[] { "../dir", "C:/outside", "//outside", "trailing.", "a/b/../file",
            "a\\outside", "dir//file", "con.txt", "COM4", "NUL.info", "path:more", "windowscalendar.exe",
            "WindowsCalendar.exe/other", "data/.", "a/aux/log" })
            Bad(spec with { Files = [.. spec.Files, new PackageFile(name, 1, Digest)] });
    }
}
