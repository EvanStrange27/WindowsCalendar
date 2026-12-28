using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Core;

public enum EventFileKind { Upload, Managed, Inline, Link }

// A CalDAV URL can be a bearer link. Keep it only in the protected original ICS.
// A pending upload stores a snapshot, never a local path to reopen at delivery.
public sealed record EventFile(string Key, string Name, string MediaType, long? Size,
    EventFileKind Kind, string? Content = null, string? Replaces = null, string? Link = null)
{
    public static bool ValidName(string name) => name is { Length: > 0 and <= 255 } &&
        name == name.Trim() && !name.EndsWith('.') && !name.Any(c => char.IsControl(c) ||
            "<>:\"/\\|?*".Contains(c) || c is '\u202a' or '\u202b' or '\u202d' or '\u202e' or '\u202c') &&
        !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool ValidType(string type) => type is { Length: > 0 and <= 127 } &&
        Regex.IsMatch(type, @"\A[a-zA-Z0-9.+_-]+/[a-zA-Z0-9.+_-]+\z");

    public static string TypeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif",
        ".heic" => "image/heic", ".webp" => "image/webp", ".bmp" => "image/bmp",
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".csv" => "text/csv", ".md" => "text/markdown",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".zip" => "application/zip", ".mp3" => "audio/mpeg", ".mp4" => "video/mp4",
        _ => "application/octet-stream"
    };

    public static EventFile Upload(string name, byte[] bytes, string? mediaType = null, EventFile? replace = null)
    {
        if (bytes.Length is < 1 or > EventFiles.MaxBytes || !ValidName(name) || Encoding.UTF8.GetByteCount(name) > 255 ||
            mediaType != null && !ValidType(mediaType)) throw new ChangeRejected("INVALID_INPUT");
        return new(Guid.NewGuid().ToString("N"), name, mediaType ?? TypeFor(name), bytes.Length,
            EventFileKind.Upload, Convert.ToBase64String(bytes), replace?.Kind switch
            {
                EventFileKind.Managed => replace.Key, EventFileKind.Upload => replace.Replaces, _ => null
            });
    }

    public byte[] Bytes()
    {
        if (Kind is not (EventFileKind.Upload or EventFileKind.Inline) || Content == null ||
            Size is null or < 0 or > EventFiles.MaxBytes || Content.Length != (Size + 2) / 3 * 4)
            throw new ChangeRejected("INVALID_INPUT");
        var bytes = new byte[(int)Size.Value];
        if (!Convert.TryFromBase64String(Content, bytes, out int n) || n != bytes.Length)
            throw new ChangeRejected("INVALID_INPUT");
        return bytes;
    }

    // The initial HTTP upload uses an ASCII name. A lost reply can leave that
    // name on the server before the conditional calendar rename takes place.
    public string TransferName()
    {
        if (Name.All(c => char.IsAscii(c) && c is not (';' or ',' or '%' or '^'))) return Name;
        var ext = Path.GetExtension(Name);
        return "file-" + Key + (ext.Length <= 16 && ext.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? ext : "");
    }

    public bool MatchesUpload(EventFile saved) =>
        Kind == EventFileKind.Upload && saved.Kind == EventFileKind.Managed && Size == saved.Size &&
        (Name == saved.Name || saved.Name == TransferName() && saved.MediaType == MediaType);

    public override string ToString() => $"EventFile({Kind}, {Size})";
}

// Ordering is presentational. Servers are free to reorder ATTACH lines.
public sealed class EventFiles : IEquatable<EventFiles>
{
    public const int Limit = 20;
    public const int MaxBytes = 20 * 1024 * 1024;
    public IReadOnlyList<EventFile> Items { get; }

    [JsonConstructor]
    public EventFiles(IReadOnlyList<EventFile> items)
    {
        Items = Array.AsReadOnly(items.ToArray());
        Validate();
    }

    public void Validate()
    {
        if (Items.Count is 0 or > Limit || Items.Any(f => f == null ||
            !Guid.TryParseExact(f.Key, "N", out _) || !EventFile.ValidName(f.Name) || !EventFile.ValidType(f.MediaType) ||
            !Enum.IsDefined(f.Kind) || f.Size is < 0 or > int.MaxValue ||
            f.Kind == EventFileKind.Upload && (f.Size is null or 0 or > MaxBytes ||
                f.Replaces != null && !Guid.TryParseExact(f.Replaces, "N", out _)) ||
            f.Kind != EventFileKind.Upload && f.Replaces != null ||
            (f.Kind == EventFileKind.Link) != (f.Link != null) ||
            f.Link != null && (!Uri.TryCreate(f.Link, UriKind.Absolute, out var target) ||
                target.Scheme is not ("https" or "http") || target.UserInfo.Length != 0) ||
            (f.Kind is EventFileKind.Inline or EventFileKind.Upload) != (f.Content != null) ||
            f.Content != null && (f.Size == null || f.Content.Length != (f.Size + 2) / 3 * 4)) ||
            Items.Select(f => f.Key).Concat(Items.Select(f => f.Replaces).OfType<string>()).GroupBy(k => k).Any(g => g.Count() > 1) ||
            Items.Any(f => f.Kind == EventFileKind.Upload) && Items.Sum(f => f.Size ?? 0) >= MaxBytes)
            throw new ChangeRejected("INVALID_INPUT");
    }

    // Managed replacements coexist with originals until a byte-for-byte receipt arrives.
    public static bool CanStage(IEnumerable<EventFile> before, IReadOnlyList<EventFile> desired)
    {
        if (!desired.Any(f => f.Kind == EventFileKind.Upload)) return true;
        var staged = before.Where(f => f.Kind == EventFileKind.Managed && !desired.Contains(f)).Concat(desired).ToArray();
        return staged.Length <= Limit && staged.Sum(f => f.Size ?? 0) < MaxBytes;
    }

    public static EventFiles? From(IEnumerable<EventFile> files) =>
        files.ToArray() is { Length: > 0 } rows ? new(rows) : null;

    public bool Equals(EventFiles? other) => ReferenceEquals(this, other) ||
        other != null && Items.Count == other.Items.Count && Items.All(other.Items.Contains);
    public override bool Equals(object? obj) => obj is EventFiles files && Equals(files);
    public override int GetHashCode() => Items.Aggregate(0, (hash, item) => hash ^ item.GetHashCode());
}

// The provider makes this receipt only after checking the bytes fetched from
// the new event version. No managed id, hash or download URL crosses the pipe.
public sealed record VerifiedUpload(string Key, string SavedKey, string Sha256)
{
    public static VerifiedUpload From(EventFile upload, EventFile saved, byte[] bytes)
    {
        if (!upload.MatchesUpload(saved) || saved.Size != bytes.Length || !bytes.AsSpan().SequenceEqual(upload.Bytes()))
            throw new ChangeRejected("CONFLICT");
        return new(upload.Key, saved.Key, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static ItemData? Resolve(ItemData requested, ItemData saved, IReadOnlyList<VerifiedUpload>? checks)
    {
        var pending = requested.Files.Where(f => f.Kind == EventFileKind.Upload).ToArray();
        if ((checks?.Count ?? 0) != pending.Length || saved.Files.Any(f => f.Kind == EventFileKind.Upload)) return null;
        if (pending.Length == 0) return requested;
        if (checks == null || saved.Files.Count != requested.Files.Count || checks.Select(c => c.SavedKey).Distinct().Count() != pending.Length)
            return null;
        foreach (var file in requested.Files)
        {
            if (file.Kind != EventFileKind.Upload)
            {
                if (!saved.Files.Contains(file)) return null;
                continue;
            }
            var proof = checks.FirstOrDefault(c => c.Key == file.Key);
            if (proof == null || requested.Files.Any(f => f.Key == proof.SavedKey) ||
                !saved.Files.Any(f => f.Key == proof.SavedKey && file.MatchesUpload(f)) ||
                proof.Sha256 != Convert.ToHexString(SHA256.HashData(file.Bytes()))) return null;
        }
        return requested.WithFiles(saved.Files);
    }
}
