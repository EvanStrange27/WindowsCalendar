using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Desktop;

// Store only text, bounded embedded bytes and inert formatting. Opening a note
// never instantiates saved XAML, follows a URL or loads a path from pasted markup.
[Flags]
internal enum NotesMarks { None = 0, Bold = 1, Italic = 2, Underline = 4, Strike = 8, Highlight = 16 }
internal enum NotesStyle { Body, Title, Heading, Subheading, Code, Quote }

internal sealed record NotesFile(string Name, byte[] Data)
{
    internal const int Limit = 8 * 1024 * 1024;
    internal bool Valid => Name != null && EventFile.ValidName(Name) && Data is { Length: > 0 and <= Limit };
    internal string Label => $"〔附件 · {Name}〕";
}
internal sealed record NotesRun(string Text, NotesMarks Marks = NotesMarks.None, byte[]? Photo = null, NotesFile? File = null);
internal sealed record NotesLine(NotesRun[] Runs, NotesStyle Style = NotesStyle.Body, int Indent = 0, bool? Checked = null)
{
    internal string Text => (Checked == null ? "" : Checked.Value ? "◉ " : "○ ") + string.Concat(Runs.Select(r => r.Text));
}
internal sealed record NotesBlock(NotesLine? Line = null, NotesLine[][][]? Table = null)
{
    internal string Text => Line?.Text ?? string.Join('\n', Table!.Select(row =>
        string.Join('\t', row.Select(cell => string.Join('\n', cell.Select(p => p.Text))))));
}

internal sealed record NotesBody(NotesBlock[] Blocks)
{
    private string? text;
    internal string Text => text ??= string.Join('\n', Blocks.Select(b => b.Text));

    internal static NotesBody Plain(string text) => new(text.ReplaceLineEndings("\n").Split('\n')
        .Select((line, i) => new NotesBlock(new([new(line, i == 0 ? NotesMarks.Bold : NotesMarks.None)],
            i == 0 ? NotesStyle.Title : NotesStyle.Body))).ToArray());

    internal void Validate()
    {
        static void Line(NotesLine line)
        {
            if (line is not { Runs: { Length: <= 50000 }, Indent: >= 0 and <= 16 } || !Enum.IsDefined(line.Style) ||
                line.Runs.Any(r => r?.Text == null || (uint)r.Marks > 31 || r.Text.Contains('\0') ||
                    r.Photo is { } image && (r.File != null || !NotesPhoto.Supported(image)) ||
                    r.File is { } file && (!file.Valid || r.Text != file.Label)))
                throw new InvalidDataException();
        }
        if (Blocks is not { Length: > 0 and <= 50000 }) throw new InvalidDataException();
        foreach (var block in Blocks)
        {
            if (block is { Line: { } line, Table: null }) Line(line);
            else if (block is { Line: null, Table: { Length: > 0 and <= 1000 } rows })
            {
                foreach (var row in rows)
                {
                    if (row is not { Length: >= 1 and <= 30 } || row.Length != rows[0].Length) throw new InvalidDataException();
                    foreach (var cell in row)
                    {
                        if (cell is not { Length: > 0 }) throw new InvalidDataException();
                        foreach (var paragraph in cell) Line(paragraph);
                    }
                }
            }
            else throw new InvalidDataException();
        }
        if (Text.Length > 1_000_000) throw new InvalidDataException();
    }
}

internal sealed record NotesFolder(string Id, string Name);
internal sealed record LocalNote(string Id, string FolderId, NotesBody Body, DateTimeOffset Created,
    DateTimeOffset Modified, bool Pinned = false, DateTimeOffset? Deleted = null)
{
    internal string Text => Body.Text;
    internal string Title
    {
        get
        {
            var lines = Text.AsSpan().TrimStart();
            var first = lines.IndexOf('\n');
            var title = (first >= 0 ? lines[..first] : lines).TrimEnd();
            return title.Length == 0 ? "新建备忘录" : title.ToString();
        }
    }
    internal string Sample
    {
        get
        {
            var lines = Text.AsSpan().TrimStart();
            var first = lines.IndexOf('\n');
            if (first < 0) return "";
            var rest = lines[(first + 1)..].Trim();
            int limit = Math.Min(256, rest.Length);
            if (limit > 0 && char.IsHighSurrogate(rest[limit - 1])) limit--;
            return rest[..limit].ToString();
        }
    }
    internal string Preview => Sample.Replace('\n', ' ').Replace('\t', ' ');
    internal IEnumerable<string> Tags => Regex.Matches(Text, @"(?<![\p{L}\p{N}_])#([\p{L}\p{N}_-]{1,64})\b")
        .Select(m => m.Groups[1].Value).Distinct(StringComparer.CurrentCultureIgnoreCase);
}

internal sealed class NotesStore
{
    internal const string Inbox = "inbox", Trash = "trash";
    private const int Limit = 64 * 1024 * 1024;
    private static readonly byte[] Context = "WindowsCalendar.local-notes.v1"u8.ToArray();
    private sealed record Snapshot(int Version, NotesFolder[] Folders, LocalNote[] Notes);
    private Snapshot snapshot = new(1, [new(Inbox, "备忘录")], []);
    private readonly string path;
    private byte[]? generation;
    private string Backup => path + ".previous";
    internal event Action? Changed;
    internal NotesArchive? Archive { get; }
    internal NotesStore(NotesArchive archive) : this()
    {
        Archive = archive;
        archive.Changed += () => Changed?.Invoke();
    }
    internal string Version => generation == null ? "empty" : Convert.ToHexStringLower(generation);
    internal bool Available { get; private set; }
    internal bool CanRecover { get; private set; }
    internal IReadOnlyList<NotesFolder> Folders => snapshot.Folders;
    internal IReadOnlyList<LocalNote> Notes => snapshot.Notes;

    // Empty previews must not fall back to any on-disk user profile.
    internal NotesStore() => path = string.Empty;

    internal NotesStore(string directory)
    {
        path = Path.Combine(directory, "notes.protected");
        bool inspected = false;
        try
        {
            var bytes = Read(path);
            inspected = true;
            if (bytes != null)
            {
                generation = SHA256.HashData(bytes);
                snapshot = Decode(bytes);
            }
            else if (File.Exists(Backup)) throw new InvalidDataException();
            Available = true;
        }
        catch (Exception e) when (IsFileError(e))
        {
            // Do not overwrite a snapshot that belongs to another Windows user,
            // is truncated, uses a newer format, or could not be read in full.
            if (!inspected) return;
            try
            {
                if (Read(Backup) is { } previous)
                {
                    Decode(previous);
                    CanRecover = true;
                }
            }
            catch (Exception error) when (IsFileError(error)) { }
        }
    }

    internal static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException
        or CryptographicException or JsonException or InvalidDataException or NotSupportedException;

    private static byte[]? Read(string filename)
    {
        try
        {
            using var file = File.OpenRead(filename);
            if (file.Length > Limit) throw new InvalidDataException();
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static Snapshot Decode(byte[] bytes)
    {
        if (bytes.Length == 0) throw new InvalidDataException();
        var plain = ProtectedData.Unprotect(bytes, Context, DataProtectionScope.CurrentUser);
        try
        {
            var value = JsonSerializer.Deserialize<Snapshot>(plain) ?? throw new InvalidDataException();
            Validate(value);
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void Validate(Snapshot value)
    {
        if (value is not { Version: 1, Folders.Length: > 0, Notes: not null } ||
            value.Folders[0]?.Id != Inbox) throw new InvalidDataException();
        var folders = new HashSet<string>();
        var ids = new HashSet<string>();
        foreach (var f in value.Folders)
            if (f == null || f.Id != Inbox && !Guid.TryParseExact(f.Id, "N", out _) ||
                !folders.Add(f.Id) || string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 64 ||
                f.Name.Any(char.IsControl)) throw new InvalidDataException();
        foreach (var n in value.Notes)
        {
            if (n?.Body == null || !Guid.TryParseExact(n.Id, "N", out _) || !ids.Add(n.Id) ||
                !folders.Contains(n.FolderId)) throw new InvalidDataException();
            n.Body.Validate();
        }
    }

    private void Save(Snapshot next, bool recover = false, bool erase = false)
    {
        if (!Available && !recover) throw new InvalidDataException();
        Validate(next);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        byte[] encrypted;
        try
        {
            if (bytes.Length > Limit) throw new InvalidDataException();
            encrypted = ProtectedData.Protect(bytes, Context, DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (encrypted.Length > Limit) throw new InvalidDataException();

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A second window/process with an old in-memory copy must never replace a newer one.
        using (var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            var current = Read(path);
            if (current == null ? generation != null : generation == null || !SHA256.HashData(current).SequenceEqual(generation))
                throw new IOException("本机备忘录已由其他窗口更改。");
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(encrypted);
                    file.Flush(true);
                }
                if (erase)
                {
                    // A later recovery must never resurrect a permanently erased note.
                    // If refreshing the fallback fails, keep the primary untouched.
                    string fallback = temp + ".previous";
                    try
                    {
                        File.Copy(temp, fallback);
                        File.Move(fallback, Backup, overwrite: true);
                    }
                    finally { File.Delete(fallback); }
                    File.Replace(temp, path, null);
                }
                else if (current == null) File.Move(temp, path);
                else File.Replace(temp, path, recover ? temp + ".damaged" : Backup);
            }
            finally { File.Delete(temp); }
        }
        generation = SHA256.HashData(encrypted);
        snapshot = next;
        Available = true;
        CanRecover = false;
        Changed?.Invoke();
    }

    internal void Recover()
    {
        if (!CanRecover || Available || Read(Backup) is not { } previous) throw new InvalidDataException();
        Save(Decode(previous), recover: true);
    }

    internal LocalNote? Find(string? id) => snapshot.Notes.FirstOrDefault(n => n.Id == id);
    internal IReadOnlyList<LocalNote> Visible(string? folder = null, string search = "") =>
        snapshot.Notes.Where(n => (folder == Trash ? n.Deleted != null :
                n.Deleted == null && (folder == null || folder == n.FolderId)) &&
                (search.Length == 0 || n.Text.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(n => folder != Trash && n.Pinned)
            .ThenByDescending(n => n.Deleted ?? n.Modified).ToArray();

    internal NotesFolder SetFolder(string name, string? id = null)
    {
        name = name.Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl) || id == Inbox ||
            id != null && !Folders.Any(f => f.Id == id) ||
            Folders.Any(f => f.Id != id && string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            throw new ArgumentException("文件夹名称重复或无效。");
        var folder = new NotesFolder(id ?? Guid.NewGuid().ToString("N"), name);
        Save(snapshot with { Folders = id == null ? [.. Folders, folder] :
            Folders.Select(f => f.Id == id ? folder : f).ToArray() });
        return folder;
    }

    internal void RemoveFolder(string id)
    {
        if (id == Inbox || !Folders.Any(f => f.Id == id)) throw new ArgumentException();
        Save(snapshot with
        {
            Folders = Folders.Where(f => f.Id != id).ToArray(),
            Notes = Notes.Select(n => n.FolderId == id ? n with { FolderId = Inbox } : n).ToArray()
        });
    }

    internal LocalNote Import(string title, string text, string? folderId = null) =>
        Create(NotesBody.Plain(string.IsNullOrWhiteSpace(title) ? text : title + (text.Length == 0 ? "" : "\n" + text)), folderId);

    internal LocalNote Create(NotesBody body, string? folderId = null)
    {
        var now = DateTimeOffset.Now;
        var note = new LocalNote(Guid.NewGuid().ToString("N"), folderId ?? Inbox, body, now, now);
        Save(snapshot with { Notes = [note, .. Notes] });
        return note;
    }

    private LocalNote Change(LocalNote previous, LocalNote? next)
    {
        if (Find(previous.Id) != previous) throw new IOException("备忘录已更改。");
        Save(snapshot with { Notes = Notes.Where(n => n != previous || next != null)
            .Select(n => n == previous ? next! : n).ToArray() }, erase: next == null);
        return next ?? previous;
    }

    internal LocalNote Update(LocalNote note, NotesBody body) => note.Deleted != null
        ? throw new InvalidOperationException() : Change(note, note with { Body = body, Modified = DateTimeOffset.Now });
    internal LocalNote Pin(LocalNote note) => note.Deleted != null
        ? throw new InvalidOperationException() : Change(note, note with { Pinned = !note.Pinned });
    internal LocalNote Move(LocalNote note, string folderId) => note.Deleted != null
        ? throw new InvalidOperationException() : Change(note, note with { FolderId = folderId });
    internal LocalNote TrashOrRestore(LocalNote note) => Change(note, note with
        { Deleted = note.Deleted == null ? DateTimeOffset.Now : null });
    internal void Erase(LocalNote note)
    {
        if (note.Deleted == null) throw new InvalidOperationException();
        Change(note, null);
    }
}
