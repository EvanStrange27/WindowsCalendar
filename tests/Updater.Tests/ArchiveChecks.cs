using System.IO.Compression;
using System.Security.Cryptography;
using WindowsCalendar.Updater;
using static ManifestChecks;

internal static class ArchiveChecks
{
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] Build(string? different = null, string? extra = null, int? attributes = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (var required in extra == null ? SignedUpdate.RequiredFiles : SignedUpdate.RequiredFiles.Append(extra))
            {
                var entry = archive.CreateEntry(required);
                if (attributes != null) entry.ExternalAttributes = attributes.Value;
                using var output = entry.Open();
                output.Write(required == different ? "changed"u8 : "fixture"u8);
            }
        }
        return stream.ToArray();
    }

    private static SignedUpdate Fixture(RSA key, UpdateManifest manifest)
    {
        var data = Bytes(manifest);
        var asset = new AssetIdentity("v" + manifest.Version, manifest.Commit, manifest.Name, manifest.Bytes,
            "sha256:" + manifest.Sha256, new Version(0, 0, 0));
        return SignedUpdate.Verify(data, Sign(key, data), key.ExportSubjectPublicKeyInfo(), asset);
    }

    internal static void Run(Action<bool, string> check)
    {
        using var key = RSA.Create(2048);
        var bytes = Build();
        var manifest = Example with { Bytes = bytes.Length, Sha256 = Hash(bytes),
            Files = Example.Files.Select(file => file with { Sha256 = Hash("fixture"u8.ToArray()) }).ToArray() };
        var release = Fixture(key, manifest);
        release.CheckArchive(new MemoryStream(bytes));
        check(true, "All approved file streams verified");
        void Reject(Action action, string name) => ExpectRejected(action, check, name);
        Reject(() => release.CheckArchive(new MemoryStream(bytes[..^1])), "Truncation");
        var copy = bytes.ToArray();
        copy[11] ^= 1;
        Reject(() => release.CheckArchive(new MemoryStream(copy)), "ZIP hash mismatch");
        foreach (byte[] wrong in new[] { Build(different: "Core.dll"), Build(extra: "Core.dll"),
            Build(extra: "../outside"), Build(extra: "extra.dll"), Build(attributes: 0x400),
            Build(attributes: unchecked((int)0xA1FF0000)), "wrong format"u8.ToArray() })
        {
            var test = Fixture(key, manifest with { Sha256 = Hash(wrong), Bytes = wrong.Length });
            Reject(() => test.CheckArchive(new MemoryStream(wrong)), "Invalid entry, link, digest or structure");
        }
        var shortFile = Fixture(key, manifest with { Files = manifest.Files.Select(f => f with { Bytes = 6 }).ToArray() });
        Reject(() => shortFile.CheckArchive(new MemoryStream(bytes)), "Incorrect expanded size");
        var root = Directory.CreateTempSubdirectory("WindowsCalendar-Archive-");
        try
        {
            Reject(() => release.Stage(new MemoryStream(bytes), root), "Non-program payload cannot be activated");
            check(!root.EnumerateFileSystemInfos().Any(), "A rejected candidate leaves no partial package");
        }
        finally { root.Delete(true); }
    }

    // This ephemeral issuer exercises the validator, it never signs or publishes a release.
    internal static async Task LocalProof(string path, string sha, string revision, string version, Action<bool, string> check)
    {
        using var source = File.OpenRead(path);
        check(Convert.ToHexString(SHA256.HashData(source)) == sha, "Local builder checksum");
        source.Position = 0;
        PackageFile[] files;
        using (var archive = new ZipArchive(source, ZipArchiveMode.Read, true))
            files = archive.Entries.Select(entry =>
            {
                using var input = entry.Open();
                return new PackageFile(entry.FullName, entry.Length, Convert.ToHexString(SHA256.HashData(input)));
            }).ToArray();
        using var key = RSA.Create(2048);
        var local = Example with { Bytes = source.Length, Version = version, Sha256 = sha, Commit = revision, Files = files };
        var update = Fixture(key, local);
        var root = Directory.CreateTempSubdirectory("WindowsCalendar-LocalProof-");
        try
        {
            var stage = update.Stage(source, root);
            check(Directory.EnumerateFiles(stage.Program(root), "*", SearchOption.AllDirectories).Count() == files.Length,
                "Local image staged");
            check(update.Commit == revision && update.Version.ToString() == version, "Local version and revision");
            var mismatched = Fixture(key, local with { Version = version == "2.0.1" ? "2.1.0" : "2.0.1" });
            ExpectRejected(() => mismatched.Stage(source, root), check, "Wrong product version on real binaries");
            check(root.GetDirectories().Length == 1, "Failed candidate cannot disturb an existing valid stage");
            await ActivationChecks.ProveStage(root, stage, check);
        }
        finally { root.Delete(true); }
    }
}
