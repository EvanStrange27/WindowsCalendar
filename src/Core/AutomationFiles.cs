using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

public sealed record AttachmentContent(string Name, string MediaType, byte[] Bytes)
{
    public override string ToString() => nameof(AttachmentContent);
}

// Per-desktop transient, bounded transfers. The client supplies data, never a
// path to be read by a more privileged host. A preview owns an immutable copy.
public sealed class AutomationFiles
{
    private const int ChunkBytes = 24 * 1024;
    private sealed class Upload(string source, string name, string mediaType)
    {
        internal readonly string Source = source, Name = name, MediaType = mediaType;
        internal readonly MemoryStream Buffer = new();
        internal long Expires;
        internal bool Complete;
    }
    private sealed record Download(string Key, AttachmentContent File, long Expires);
    private readonly Dictionary<string, Upload> uploads = [];
    private readonly List<Download> downloads = [];
    private (string Key, byte[] Bytes, long Expires)? document;

    // An export can span thousands of calls. Cache just one serialized document,
    // bound to the archive version and discarded with every permission change.
    public byte[] DemoDocument(string id, string version, Func<byte[]> encode)
    {
        var key = id + "." + version;
        long now = Environment.TickCount64;
        var bytes = document is { } current && current.Key == key && current.Expires > now ? current.Bytes : encode();
        document = (key, bytes, now + 300_000);
        return bytes;
    }

    internal void Reset()
    {
        uploads.Clear();
        downloads.Clear();
        document = null;
    }

    internal void Expire()
    {
        var now = Environment.TickCount64;
        foreach (var row in uploads.Where(p => p.Value.Expires <= now).ToArray()) uploads.Remove(row.Key);
        downloads.RemoveAll(d => d.Expires <= now);
        if (document?.Expires <= now) document = null;
    }

    internal object Append(string source, JsonElement args)
    {
        Expire();
        var id = Text(args, "uploadId");
        var offset = args.GetProperty("offset").GetInt32();
        var bytes = Convert.FromBase64String(Text(args, "base64")!);
        if (bytes.Length is 0 or > ChunkBytes || offset + bytes.Length > EventFiles.MaxBytes)
            throw new ChangeRejected("INVALID_INPUT");
        int max = source == "demo_notes" ? 64 : 32;
        if (uploads.Values.Sum(f => f.Buffer.Length) + bytes.Length > max * 1024 * 1024)
            throw new ChangeRejected("BUSY");
        if (id == null)
        {
            if (offset != 0 || Text(args, "name") is not { } name || !EventFile.ValidName(name))
                throw new ChangeRejected("INVALID_INPUT");
            if (uploads.Count >= 128) throw new ChangeRejected("BUSY");
            id = Guid.NewGuid().ToString("N");
            uploads[id] = new(source, name, Text(args, "mediaType") ?? EventFile.TypeFor(name));
        }
        else if (args.TryGetProperty("name", out _) || args.TryGetProperty("mediaType", out _))
            throw new ChangeRejected("INVALID_INPUT");
        if (!uploads.TryGetValue(id, out var entry) || entry.Source != source)
            throw new ChangeRejected("NOT_FOUND");
        bool final = args.GetProperty("final").GetBoolean();
        if (entry.Complete || entry.Buffer.Length != offset)
        {
            // An interrupted CLI may safely repeat the exact last chunk.
            if (entry.Buffer.Length != offset + bytes.Length || entry.Complete != final ||
                !entry.Buffer.GetBuffer().AsSpan(offset, bytes.Length).SequenceEqual(bytes))
                throw new ChangeRejected("CONFLICT");
        }
        else
        {
            entry.Buffer.Write(bytes);
            entry.Complete = final;
        }
        entry.Expires = Environment.TickCount64 + 300_000;
        return new { kind = "upload", uploadId = id, size = entry.Buffer.Length, complete = entry.Complete };
    }

    public AttachmentContent Read(string source, string id)
    {
        Expire();
        if (!uploads.TryGetValue(id, out var entry) || entry.Source != source || !entry.Complete)
            throw new ChangeRejected("NOT_FOUND");
        return new(entry.Name, entry.MediaType, entry.Buffer.ToArray());
    }

    internal ItemData Patch(ItemData item, JsonElement files)
    {
        var seen = new HashSet<string>();
        var next = new List<EventFile>();
        foreach (var row in files.EnumerateArray())
        {
            var id = Text(row, "id") ?? Text(row, "replaceId");
            var prior = id == null ? null : item.Files.SingleOrDefault(f => f.Key == id)
                ?? throw new ChangeRejected("NOT_FOUND");
            if (id != null && !seen.Add(id)) throw new ChangeRejected("INVALID_INPUT");
            if (Text(row, "uploadId") is { } token)
            {
                if (!seen.Add(token)) throw new ChangeRejected("INVALID_INPUT");
                var file = Read(item.SourceId, token);
                next.Add(EventFile.Upload(file.Name, file.Bytes, file.MediaType, prior));
            }
            else next.Add(prior ?? throw new ChangeRejected("INVALID_INPUT"));
        }
        if (!EventFiles.CanStage(item.Files, next)) throw new ChangeRejected("INVALID_INPUT");
        return item.WithFiles(next);
    }

    internal async Task<object> GetAsync(JsonElement args, Func<Task<AttachmentContent>> read, CancellationToken token)
    {
        Expire();
        var key = string.Join('\0', new[] { "sourceId", "kind", "id", "ifVersion", "fileId", "scope" }.Select(k => Text(args, k)));
        if (args.TryGetProperty("trash", out var trash) && trash.GetBoolean()) key += "\0trash";
        int offset = args.TryGetProperty("offset", out var field) ? field.GetInt32() : 0;
        var file = offset > 0 ? downloads.FirstOrDefault(d => d.Key == key)?.File : null;
        if (file == null)
        {
            file = await read();
            token.ThrowIfCancellationRequested();
            if (file.Bytes.Length > EventFiles.MaxBytes || !EventFile.ValidName(file.Name) || !EventFile.ValidType(file.MediaType))
                throw new ChangeRejected("SOURCE_UNAVAILABLE");
            downloads.RemoveAll(d => d.Key == key);
            if (file.Bytes.Length > ChunkBytes)
            {
                while (downloads.Count >= 8 || downloads.Sum(d => d.File.Bytes.Length) + file.Bytes.Length > 40 * 1024 * 1024)
                    downloads.RemoveAt(0);
                downloads.Add(new(key, file, Environment.TickCount64 + 300_000));
            }
        }
        int total = file.Bytes.Length;
        if (offset > 0 && offset >= total) throw new ChangeRejected("INVALID_INPUT");
        int count = Math.Min(ChunkBytes, total - offset);
        return new { kind = "download", name = file.Name, mediaType = file.MediaType, size = total, offset,
            base64 = Convert.ToBase64String(file.Bytes, offset, count),
            nextOffset = offset + count < total ? (int?)(offset + count) : null };
    }

    internal static object Describe(EventFile file) => new { id = file.Key, name = file.Name,
        mediaType = file.MediaType, size = file.Size,
        downloadable = file.Kind != EventFileKind.Link && file.Size is null or <= EventFiles.MaxBytes };
}
