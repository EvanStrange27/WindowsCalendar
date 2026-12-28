using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

internal static partial class EventDocument
{
    internal sealed record Attachment(EventFile File, string? ManagedId, Uri? Address)
    {
        public override string ToString() => File.ToString();
    }

    // ATTACH parameters may be quoted and include semicolons. Do not treat an
    // alarm sound or another component's attachment as an event file.
    private static Dictionary<string, string>? AttachmentParameters(string head)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int start = "ATTACH".Length;
        while (start < head.Length)
        {
            if (head[start++] != ';') return null;
            int equals = head.IndexOf('=', start);
            if (equals <= start || equals >= head.Length - 1) return null;
            var name = head[start..equals];
            if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '*')) return null;
            start = equals + 1;
            string value;
            if (head[start] == '"')
            {
                int end = head.IndexOf('"', ++start);
                if (end < start) return null;
                value = head[start..end];
                start = end + 1;
            }
            else
            {
                int end = head.IndexOf(';', start);
                if (end == -1) end = head.Length;
                value = head[start..end];
                start = end;
            }
            if (!result.TryAdd(name, value)) return null;
        }
        return result;
    }

    // Older HTTP gateways serialized UTF-8 filenames as ISO-8859-1 text.
    // Repair only a strict, reversible decoding of that individual parameter.
    private static string FileNameText(string name)
    {
        if (name.Any(c => c > 255) || !name.Any(c => c >= 128)) return name;
        try { return new UTF8Encoding(false, true).GetString(Encoding.Latin1.GetBytes(name)); }
        catch (DecoderFallbackException) { return name; }
    }

    private static bool BadControls(Line line)
    {
        static bool Bad(string s) => s.Any(c => char.IsControl(c) && c != '\t');
        if (Bad(line.Value)) return true;
        if (!Bad(line.Head)) return false;
        if (line.Name != "ATTACH" || AttachmentParameters(line.Head) is not { } p) return true;
        return p.Any(field => Bad(field.Key.Equals("FILENAME", StringComparison.OrdinalIgnoreCase)
            ? FileNameText(field.Value) : field.Value));
    }

    internal static Attachment? ParseAttachment(Line line)
    {
        if (line.Name != "ATTACH" || line.Head.Length > 4096 ||
            AttachmentParameters(line.Head) is not { } p) return null;
        var encoding = p.GetValueOrDefault("ENCODING")?.ToUpperInvariant();
        var kind = p.GetValueOrDefault("VALUE")?.ToUpperInvariant();
        var id = p.GetValueOrDefault("MANAGED-ID");
        var name = p.GetValueOrDefault("FILENAME") ?? p.GetValueOrDefault("X-APPLE-FILENAME");
        if (p.GetValueOrDefault("FILENAME*") is { } extended && extended.StartsWith("UTF-8''", StringComparison.OrdinalIgnoreCase))
            name = Uri.UnescapeDataString(extended[7..]);
        if (id != null && !Regex.IsMatch(id, @"\A[a-zA-Z0-9_.+-]{1,256}\z")) return null;
        long? size = null;
        if (p.TryGetValue("SIZE", out var field))
        {
            if (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int bytes)) return null;
            size = bytes;
        }
        string? content = null;
        Uri? uri = null;
        EventFileKind type;
        if (encoding == "BASE64" && kind == "BINARY" && id == null)
        {
            if (line.Value.Length > 128 * 1024) return null;
            byte[] decoded;
            try { decoded = Convert.FromBase64String(line.Value); }
            catch (FormatException) { return null; }
            if (size != null && size != decoded.Length) return null;
            size = decoded.Length;
            type = EventFileKind.Inline;
            content = Convert.ToBase64String(decoded);
        }
        else
        {
            if (kind is not (null or "URI") || encoding is not (null or "8BIT") || line.Value.Length > 8192 ||
                line.Value.Contains('\\') || !Uri.TryCreate(line.Value, UriKind.Absolute, out uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return null;
            type = id == null ? EventFileKind.Link : EventFileKind.Managed;
            if (id != null && uri.Scheme != "https") return null;
            name ??= id == null ? Uri.UnescapeDataString(uri.Segments[^1]) : null;
        }
        if (name != null)
        {
            name = FileNameText(name);
            if (name.StartsWith("UTF-8''", StringComparison.OrdinalIgnoreCase))
                name = Uri.UnescapeDataString(name[7..]);
            // RFC 6868 quoting inside iCalendar parameter values.
            name = Regex.Replace(name, @"\^\^", "^");
        }
        var media = p.GetValueOrDefault("FMTTYPE")?.ToLowerInvariant();
        if (name == null || !EventFile.ValidName(name)) name = media switch
        {
            "text/plain" => "附件.txt", "application/pdf" => "附件.pdf", "image/jpeg" => "图片.jpg",
            "image/png" => "图片.png", _ => "附件"
        };
        if (media == null || !EventFile.ValidType(media)) media = EventFile.TypeFor(name);
        var identity = id != null ? "managed:" + id : line.Head + ":" + line.Value;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
        return new(new(key, name, media, size, type, content, Link: type == EventFileKind.Link ? uri!.AbsoluteUri : null), id, uri);
    }

    internal static EventFiles? ReadFiles(IEnumerable<Line> lines, out bool valid)
    {
        var attachments = lines.Where(l => l.Name == "ATTACH").Take(EventFiles.Limit + 1).Select(ParseAttachment).ToArray();
        var files = attachments.OfType<Attachment>().Select(a => a.File).DistinctBy(f => f.Key).Take(EventFiles.Limit).ToArray();
        valid = files.Length == attachments.Length;
        return EventFiles.From(files);
    }

    // An exception replaces its master's component. An exception with no
    // ATTACH must not display a file that belongs only to other occurrences.
    internal static Func<string, EventFiles?> SeriesFiles(string original)
    {
        if (!original.Contains("ATTACH", StringComparison.OrdinalIgnoreCase) ||
            Components(original) is not { } parts) return _ => null;
        var map = new Dictionary<string, EventFiles?>();
        foreach (var fields in parts)
        {
            var key = fields.Any(l => l.Name == "RECURRENCE-ID") ? DateField(fields, "RECURRENCE-ID")?.Key : "";
            if (key == null || !map.TryAdd(key, ReadFiles(fields, out _))) return _ => null;
        }
        return key => map.TryGetValue(key, out var files) ? files : map.GetValueOrDefault("");
    }

    private static string LinkLine(EventFile file)
    {
        if (file.Kind != EventFileKind.Link || file.Link == null || file.Link.Any(char.IsControl) ||
            !EventFile.ValidName(file.Name) || !EventFile.ValidType(file.MediaType)) throw new ChangeRejected("UNSUPPORTED");
        var size = file.Size?.ToString(CultureInfo.InvariantCulture);
        return $"ATTACH;FMTTYPE={file.MediaType};FILENAME=\"{file.Name.Replace("^", "^^")}\"" +
            (size == null ? "" : ";SIZE=" + size) + ":" + new Uri(file.Link).AbsoluteUri;
    }

    // Re-encode an ordinary external URI without fetching it, carrying
    // unknown parameters or forwarding any managed URL.
    internal static EventFile CopyLink(EventFile file) =>
        ParseAttachment(Lines(LinkLine(file)).Single())?.File ?? throw new ChangeRejected("UNSUPPORTED");

    internal static string RenameUploaded(RemoteItem item, EventFile file, string name)
    {
        var entry = LocateFile(item, file);
        if (!EventFile.ValidName(name) || entry.ManagedId == null) throw new ChangeRejected("INVALID_INPUT");
        int replaced = 0;
        var text = string.Join("\r\n", Lines(item.Original!).Select(line =>
        {
            if (line.Name != "ATTACH" || ParseAttachment(line) is not { } original ||
                original.ManagedId != entry.ManagedId || original.File != file) return line.Raw;
            var head = Regex.Replace(line.Head, @";FILENAME=(?:""[^""]*""|[^;]*)", _ =>
                ";FILENAME=\"" + name.Replace("^", "^^") + "\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (ParseAttachment(line with { Head = head })?.File != (file with { Name = name }))
                throw new ChangeRejected("CONFLICT");
            replaced++;
            return Fold(head + ":" + line.Value);
        }));
        return replaced == 1 ? text : throw new ChangeRejected("CONFLICT");
    }

    internal static Attachment LocateFile(RemoteItem item, EventFile file)
    {
        if (item.Original == null || !item.Data.Files.Contains(file)) throw new ChangeRejected("CONFLICT");
        var candidates = Components(item.Original)?.SelectMany(fields => fields).Where(l => l.Name == "ATTACH")
            .Select(ParseAttachment).OfType<Attachment>().Where(a => a.File == file).Distinct().ToArray();
        return candidates is [var value] ? value : throw new ChangeRejected("CONFLICT");
    }
}
