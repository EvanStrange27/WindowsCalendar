using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Updater;

internal sealed record AssetIdentity(string Tag, string Commit, string Name, long Bytes, string? Digest, Version Current);
internal sealed record PackageFile(string Path, long Bytes, string Sha256);
internal sealed record UpdateManifest(int Schema, string Repository, string Version, string Commit, string Architecture,
    string Name, long Bytes, string Sha256, int MinUpdater, PackageFile[] Files);

// The trust anchor comes from the installed client, never from a downloaded manifest or ZIP.
internal sealed partial class SignedUpdate
{
    internal static readonly IReadOnlyList<string> Required = Array.AsReadOnly<string>([
        "WindowsCalendar.exe", "WindowsCalendar.dll", "WindowsCalendar.runtimeconfig.json", "WindowsCalendar.deps.json",
        "wcal.exe", "wcal.dll", "wcal.runtimeconfig.json", "wcal.deps.json", "Core.dll", "ICloud.dll",
        "OutlookTasks.dll", "Storage.dll"
    ]);
    private static readonly string[] Dependencies = [
        "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.core.dll", "SQLitePCLRaw.provider.winsqlite3.dll",
        "third-party/WinMacCalendar/LICENSE", "third-party/WinMacCalendar/NOTICE.md", "third-party/Storage/MIT.LICENSE",
        "third-party/Storage/SQLitePCLRaw.LICENSE", "third-party/Storage/NOTICE.md"
    ];
    internal static IEnumerable<string> RequiredFiles => Required.Concat(Dependencies);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private readonly UpdateManifest manifest;
    public Version Version { get; }
    public string Commit => manifest.Commit;
    internal IReadOnlyList<PackageFile> Files => manifest.Files;
    public int FileCount => manifest.Files.Length;
    private SignedUpdate(UpdateManifest value, Version version) => (manifest, Version) = (value, version);

    private static void Require([DoesNotReturnIf(false)] bool ok)
    {
        if (!ok) throw new InvalidDataException("Update validation failed.");
    }

    internal static SignedUpdate Verify(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> trustedKey, AssetIdentity asset)
    {
        Require(raw.Length is > 0 and <= 2 * 1024 * 1024 && trustedKey.Length is > 0 and <= 4096 &&
            signature.Length is >= 256 and <= 1024);
        try
        {
            using var issuer = RSA.Create();
            issuer.ImportSubjectPublicKeyInfo(trustedKey, out int consumed);
            Require(consumed == trustedKey.Length && issuer.KeySize >= 2048 &&
                issuer.VerifyData(raw, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            var value = JsonSerializer.Deserialize<UpdateManifest>(raw, Json);
            Require(value is { Schema: 1, Repository: "EvanStrange27/WindowsCalendar", Architecture: "win-x64",
                Name: "WindowsCalendar-win-x64.zip", MinUpdater: 1, Bytes: > 0 and <= 536870912 });
            Require(Version.TryParse(value.Version, out var v) && v.Build >= 0 && v.Revision < 0 &&
                v.ToString() == value.Version && v > asset.Current && asset.Tag == $"v{v}");
            Require(Regex.IsMatch(value.Commit, @"\A[0-9a-f]{40}\z") && asset.Commit == value.Commit &&
                asset.Name == value.Name && asset.Bytes == value.Bytes && ValidDigest(value.Sha256) &&
                (asset.Digest == null || asset.Digest.Equals("sha256:" + value.Sha256, StringComparison.OrdinalIgnoreCase)));
            CheckFiles(value.Files);
            return new SignedUpdate(value, v);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid update identity or manifest.");
        }
    }

    private static bool ValidDigest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static void CheckFiles(PackageFile[] files)
    {
        Require(files.Length is > 0 and <= 4096);
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exact = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            Require(file != null && file.Bytes is > 0 and <= 268435456 && ValidDigest(file.Sha256) &&
                file.Path.Length is > 0 and <= 200 && names.Add(file.Path) && exact.Add(file.Path));
            total += file.Bytes;
            Require(total <= 1073741824);
            foreach (string part in file.Path.Split('/'))
            {
                Require(Regex.IsMatch(part, @"\A[A-Za-z0-9_+.-]+\z") && !part.EndsWith('.') &&
                    !Regex.IsMatch(part, @"\A(?:CON|NUL|AUX|PRN|COM[1-9]|LPT[1-9])(?:\.|\z)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
        }
        Require(RequiredFiles.All(exact.Contains));
        foreach (var name in names)
            for (int i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1))
                Require(!names.Contains(name[..i]));
    }
}
