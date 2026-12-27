using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// Per verified account. Never persist sessions, CloudKit locators, or locked content.
internal sealed partial class NotesArchive(string? directory)
{
    internal sealed record Draft(string Key, CloudNote? Original, string? Folder, string Title, string Body,
        bool Uncertain, DateTimeOffset Modified, CloudPaper? Paper = null);
    internal sealed record Snapshot(string Owner, CloudFolder[] Folders, CloudNote[] Rows, CloudNote[] Opened,
        Draft[] Drafts, DateTimeOffset? Checked)
    {
        // Older manual drafts never become queued writes on upgrade.
        public Change[] Outbox { get; init; } = [];
        public string Replica { get; init; } = Guid.NewGuid().ToString("N");
    }
    private const int Limit = 48 * 1024 * 1024;
    private readonly Dictionary<string, Snapshot> memory = new();
    internal event Action? Changed;

    // A sent change, its successor and their original can share the very same
    // immutable upload. Within one protected snapshot store those bytes once.
    // Indices can only refer backwards, never to another account or file.
    private sealed class SnapshotBytes : JsonConverter<byte[]>, IDisposable
    {
        private readonly List<byte[]> decoded = [];
        private readonly Dictionary<byte[], int> encoded = new(ReferenceEqualityComparer.Instance);
        internal JsonSerializerOptions Options() => new() { Converters = { this } };

        public void Dispose()
        {
            decoded.Clear();
            encoded.Clear();
        }

        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int index) &&
                (uint)index < (uint)decoded.Count) return decoded[index];
            if (reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out var value))
                throw new JsonException();
            decoded.Add(value);
            return value;
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            if (encoded.TryGetValue(value, out int index)) writer.WriteNumberValue(index);
            else
            {
                encoded.Add(value, encoded.Count);
                writer.WriteBase64StringValue(value);
            }
        }
    }

    private static byte[] Encode(Snapshot snapshot)
    {
        using var media = new SnapshotBytes();
        return JsonSerializer.SerializeToUtf8Bytes(snapshot, media.Options());
    }

    private static byte[] Context(string owner) => Encoding.UTF8.GetBytes("WindowsCalendar.notes.archive.1." + owner);
    private string Location(string owner) =>
        Path.Combine(directory!, "Notes", Convert.ToHexString(SHA256.HashData(Context(owner))) + ".protected");

    internal Snapshot Load(string owner)
    {
        if (memory.TryGetValue(owner, out var cached)) return cached;
        var path = directory == null ? "" : Location(owner);
        Snapshot result = new(owner, [], [], [], [], null);
        if (directory != null && File.Exists(path))
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > Limit) throw new InvalidDataException();
            byte[] data = new byte[file.Length];
            file.ReadExactly(data);
            var bytes = ProtectedData.Unprotect(data, Context(owner), DataProtectionScope.CurrentUser);
            try
            {
                using var media = new SnapshotBytes();
                result = JsonSerializer.Deserialize<Snapshot>(bytes, media.Options()) ?? throw new InvalidDataException();
                if (result.Owner != owner || !Guid.TryParseExact(result.Replica, "N", out _) || result.Outbox == null || result.Outbox.Any(c => !c.Valid) || result.Opened.Any(n => n.Locked || !n.IsPrivate || n.Body == null) ||
                    result.Rows.Any(n => n.Body != null || n.Locked && (n.Title.Length != 0 || n.Snippet.Length != 0)))
                    throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return memory[owner] = result;
    }

    internal void ForgetMemory() => memory.Clear();

    internal static bool SameVersion(CloudNote note, CloudNote? row) =>
        row is { Locked: false, IsPrivate: true } && note.Id == row.Id && note.Folder == row.Folder &&
        note.Trash == row.Trash && row.Revision != null && (note.Revision ?? note.Version) == row.Revision;

    internal void Store(string owner, CloudFolder[] folders, List<CloudNote> rows, CloudNote? selected = null,
        string? completedDraft = null, bool checkedCatalog = false)
    {
        var old = Load(owner);
        var index = rows.Where(n => n.IsPrivate || directory == null).ToDictionary(n => n.Id);
        var now = DateTimeOffset.Now;
        var retained = old.Opened.Where(n => n.Id != selected?.Id && SameVersion(n, index.GetValueOrDefault(n.Id)))
            .Select(n => n with { Pinned = index[n.Id].Pinned, SyncedAt = checkedCatalog ? now : n.SyncedAt });
        if (selected is { Locked: false, Body: not null } && (directory == null || SameVersion(selected, index.GetValueOrDefault(selected.Id))))
            retained = retained.Prepend(selected with
            {
                SyncedAt = now, Paper = selected.Paper?.WithCachedPreviews(old.Opened.FirstOrDefault(n => n.Id == selected.Id)?.Paper)
            });
        var next = old with
        {
            Checked = checkedCatalog ? now : old.Checked,
            Folders = folders.Where(f => f.IsPrivate || directory == null).ToArray(), Rows = index.Values.ToArray(),
            Opened = Retain(retained),
            Drafts = old.Drafts.Where(d => d.Key != completedDraft).ToArray()
        };
        Save(next);
    }

    private static CloudNote[] Retain(IEnumerable<CloudNote> confirmed)
    {
        int chars = 0;
        long media = 0;
        return confirmed.Take(250).TakeWhile(n =>
            (chars += n.Body!.Length) <= 4_000_000 && (media += n.Paper?.MediaBytes ?? 0) <= 16 * 1024 * 1024).ToArray();
    }

    internal void SaveDraft(string owner, Draft draft)
    {
        var old = Load(owner);
        Save(old with { Drafts = old.Drafts.Where(d => d.Key != draft.Key).Prepend(draft).ToArray() });
    }

    internal void Discard(string owner, string key)
    {
        var old = Load(owner);
        Save(old with { Drafts = old.Drafts.Where(d => d.Key != key).ToArray() });
    }

    internal void Save(Snapshot next)
    {
        if (directory == null)
        {
            memory[next.Owner] = next;
            Changed?.Invoke();
            return;
        }
        var path = Location(next.Owner);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] raw = Encode(next);
        try
        {
            // Evict only confirmed, re-downloadable cache entries under pressure.
            // Drafts, changes, their baselines and pending uploads are never trimmed.
            while (raw.Length >= Limit - 4096 && next.Opened.Length != 0)
            {
                CryptographicOperations.ZeroMemory(raw);
                next = next with { Opened = next.Opened[..(next.Opened.Length / 2)] };
                raw = Encode(next);
            }
            if (raw.Length >= Limit - 4096) throw new InvalidDataException();
            var protectedBytes = ProtectedData.Protect(raw, Context(next.Owner), DataProtectionScope.CurrentUser);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(protectedBytes);
                file.Flush(true);
            }
            File.Move(temp, path, true);
            memory[next.Owner] = next;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            if (File.Exists(temp)) File.Delete(temp);
        }
        Changed?.Invoke();
    }
}
