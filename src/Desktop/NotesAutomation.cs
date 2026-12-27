using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderManager
{
    internal event Action<ReminderAccount, string>? NoteConfirmed;
    internal void NotifyNoteConfirmed(ReminderAccount account, string owner) => NoteConfirmed?.Invoke(account, owner);
}

// Each call resolves exactly one live account. The opaque worker handle and
// unselected snippets stay on the desktop, outside the automation response.
internal sealed class NotesAutomation(ReminderManager manager)
{
    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    internal static string SourceId(ReminderAccount account) =>
        Digest($"WindowsCalendar.notes.account.v1\0{account.Region}\0{account.Saved!.Account}");

    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static string Label(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "无标题";
        if (name.Length <= 256) return name;
        return name[..(char.IsHighSurrogate(name[254]) ? 254 : 255)] + "…";
    }

    // A read-only item may not have a change tag. In that case bind continuations
    // to the exact text returned by the service, never to just a timestamp.
    private static string Version(CloudNote note) => note.Revision ?? note.Version ??
        "ro_" + Digest($"notes.read.v1\0{note.Id}\0{note.Folder}\0{note.Modified:O}\0{note.Title}\0{note.Body}");

    private static CloudFolder[]? PathTo(Dictionary<string, CloudFolder> folders, string? id)
    {
        var path = new List<CloudFolder>();
        var visited = new HashSet<string>();
        while (id != null)
        {
            if (!visited.Add(id) || !folders.TryGetValue(id, out var folder) || folder.Trash || !folder.IsPrivate) return null;
            path.Add(folder);
            id = folder.Parent;
        }
        path.Reverse();
        return path.ToArray();
    }

    private static Dictionary<string, CloudFolder> ActiveFolders(CloudNotesResult catalog)
    {
        var all = catalog.Folders.ToDictionary(f => f.Id);
        return catalog.Folders.Where(f => PathTo(all, f.Id) != null).ToDictionary(f => f.Id);
    }

    private static bool Visible(CloudNote note, Dictionary<string, CloudFolder> folders) =>
        note.IsPrivate && !note.Trash && !note.Locked && (note.Folder == null || folders.ContainsKey(note.Folder));

    private static ChangeRejected Reject(Exception error, bool writing = false) => error switch
    {
        ChangeRejected rejected => rejected,
        ReminderException { Code: "uncertain" } => new("NEEDS_REVIEW"),
        ReminderException { Code: "conflict" } => new("CONFLICT"),
        ReminderException { Code: "lockedNote" } => new(writing ? "CONFLICT" : "NOT_FOUND"),
        ReminderException { Code: "target" } => new("TARGET_REQUIRED"),
        ReminderException { Code: "identity" or "consent" } => new("FORBIDDEN"),
        ReminderException { Code: "input" } => new("INVALID_INPUT"),
        ReminderException { Code: "readonly" or "complex" } => new("READ_ONLY"),
        ReminderException { Code: "rate" } => new("BUSY"),
        OperationCanceledException when !writing => new("FORBIDDEN"),
        _ => new(writing ? "NEEDS_REVIEW" : "SOURCE_UNAVAILABLE")
    };

    private async Task<CloudNotesResult> RequestAsync(ReminderAccount account, string owner, NotesQuery query,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || !manager.CanReadNotes || !account.Live ||
            account.Saved?.Account != owner || account.Batch?.Account != owner) throw new ChangeRejected("FORBIDDEN");
        try
        {
            return await manager.NotesAsync(account, owner, query, token);
        }
        catch (Exception e) { throw Reject(e, query.Mutation); }
    }

    internal async Task<object> ExecuteAsync(AccessSource source, string name, JsonElement args,
        bool canWrite, CancellationToken token)
    {
        if (source.Kind != SourceKind.Notes || Text(args, "sourceId") != source.Id ||
            manager.Accounts.SingleOrDefault(a => a.Live && SourceId(a) == source.Id) is not { } account)
            throw new ChangeRejected("FORBIDDEN");
        if (name is not ("note_folders" or "note_list" or "note_get" or "note_create" or "note_update" or "note_delete"))
            throw new ChangeRejected("INVALID_INPUT");
        if (name is "note_create" or "note_update" or "note_delete" && (!canWrite || !source.CanWrite ||
            name == "note_delete" && !source.SupportsDelete)) throw new ChangeRejected("FORBIDDEN");
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        var expected = Text(args, "ifVersion");
        if (offset < 0 || offset > 0 && expected == null) throw new ChangeRejected("INVALID_INPUT");
        string owner = account.Saved!.Account;
        var catalog = await RequestAsync(account, owner, new("browse"), token);
        var folders = ActiveFolders(catalog);
        string? folder = Text(args, "folderId"), id = Text(args, "id");
        if (name == "note_folders")
            return folders.Values.OrderByDescending(f => f.IsDefault).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal).Select(f => (object)new
                {
                    kind = "noteFolder", sourceId = source.Id, id = f.Id, name = Label(f.Name),
                    parentId = f.Parent, isDefault = f.IsDefault
                }).ToArray();
        if (name == "note_list")
        {
            if (folder != null && !folders.ContainsKey(folder)) throw new ChangeRejected("NOT_FOUND");
            var query = Text(args, "query") ?? "";
            return catalog.Rows.Where(n => Visible(n, folders) && (folder == null || n.Folder == folder) &&
                    n.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n.Modified).ThenBy(n => n.Id, StringComparer.Ordinal)
                .Select(n => (object)new
                {
                    kind = "note", sourceId = source.Id, id = n.Id, folderId = n.Folder,
                    title = Label(n.Title), modified = n.Modified, version = Version(n)
                }).ToArray();
        }

        CloudNote? original = null;
        if (name != "note_create")
        {
            if (!catalog.Rows.Any(n => n.Id == id && Visible(n, folders))) throw new ChangeRejected("NOT_FOUND");
            var opened = await RequestAsync(account, owner, new("open", catalog.Handle, id), token);
            original = opened.Selected;
            if (original?.Body == null || original.Id != id || !Visible(original, folders))
                throw new ChangeRejected("NOT_FOUND");
            folder = original.Folder;
            if (expected != null && expected != Version(original)) throw new ChangeRejected("CONFLICT");
            if (name == "note_get") return Detail(source, original, offset, canWrite);
            if (!(name == "note_delete" ? original.CanRelocate : original.Editable) || original.Version == null || folder == null) throw new ChangeRejected("READ_ONLY");
            if (expected != original.Version) throw new ChangeRejected("CONFLICT");
        }

        if (PathTo(folders, folder) is not { Length: > 0 } destination) throw new ChangeRejected("TARGET_REQUIRED");
        bool deleting = name == "note_delete";
        var patch = name == "note_update" ? args.GetProperty("patch") : args;
        ItemData? baseline = original == null ? null : new(source.Id, original.Title, original.Body);
        var data = new ItemData(source.Id, Text(patch, "title") ?? original?.Title ?? "",
            Text(patch, "body")?.ReplaceLineEndings("\n") ?? original?.Body ?? "");
        if (!deleting)
        {
            if (NotesCloudText.Problem(data.Title, data.Notes!) != null) throw new ChangeRejected("INVALID_INPUT");
            if (data == baseline) throw new ChangeRejected("CONFLICT");
        }
        var change = new ItemChange(Guid.Empty, original == null ? Guid.NewGuid() : Guid.ParseExact(original.Id, "N"),
            original == null ? 0 : 1, data, Delete: deleting, Baseline: baseline, StrictVersion: true);
        string[] fields = deleting ? ["delete"] :
            patch.EnumerateObject().Where(p => p.Name != "sourceId").Select(p => p.Name).Order().ToArray();
        var target = source.DisplayName + " / " + NotesCloudText.FolderPath(destination[^1], folders);
        if (target.Length > 256 || target.Any(char.IsControl)) throw new ChangeRejected("TARGET_REQUIRED");
        return Prepare(source, account, owner, destination, change, fields, original?.Version, target);
    }

    private static object Detail(AccessSource source, CloudNote note, int offset, bool canWrite)
    {
        var text = note.Body!;
        if (offset > text.Length || offset < text.Length && char.IsLowSurrogate(text[offset]))
            throw new ChangeRejected("INVALID_INPUT");
        int end = Math.Min(offset + 4096, text.Length);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        return new
        {
            kind = "note", sourceId = source.Id, id = note.Id, title = Label(note.Title), folderId = note.Folder,
            modified = note.Modified, version = Version(note),
            writable = canWrite && source.CanWrite && note.Editable && note.Version != null && note.Folder != null,
            body = text[offset..end], nextOffset = end == text.Length ? (int?)null : end
        };
    }

    private CloudMutation Prepare(AccessSource source, ReminderAccount account, string owner, CloudFolder[] destination,
        ItemChange change, string[] fields, string? version, string target)
    {
        int started = 0;
        async Task<CloudConfirmation> Submit(CancellationToken token)
        {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
            var catalog = await RequestAsync(account, owner, new("browse"), token);
            var folders = ActiveFolders(catalog);
            var folder = destination[^1].Id;
            if (PathTo(folders, folder) is not { } path || !path.SequenceEqual(destination) ||
                source.DisplayName + " / " + NotesCloudText.FolderPath(path[^1], folders) != target)
                throw new ChangeRejected("CONFLICT");
            string? id = version == null ? null : change.ItemId.ToString("N");
            if (id != null)
            {
                var row = catalog.Rows.SingleOrDefault(n => n.Id == id);
                if (row == null || !Visible(row, folders) || row.Folder != folder ||
                    row.Revision != null && row.Revision != version) throw new ChangeRejected("CONFLICT");
                // The worker also checks the exact version before its single conditional mutation.
                if (row.Revision == null)
                {
                    var check = await RequestAsync(account, owner, new("open", catalog.Handle, id), token);
                    if (check.Selected is not { Trash: false, Locked: false, IsPrivate: true } live ||
                        !(change.Delete ? live.CanRelocate : live.Editable) ||
                        live.Id != id || live.Folder != folder || live.Version != version) throw new ChangeRejected("CONFLICT");
                }
            }
            var data = change.Data;
            var query = change.Delete ? new NotesQuery("trash", catalog.Handle, id, version) :
                new NotesQuery(id == null ? "create" : "update", catalog.Handle, id, version, id == null ? folder : null,
                    data.Title, NotesCloudText.ForWrite(data.Notes!));
            var result = await RequestAsync(account, owner, query, token);
            if (result.Selected is not { Locked: false, IsPrivate: true } saved || id != null && saved.Id != id ||
                saved.Trash != change.Delete || saved.Title != data.Title || saved.Body != data.Notes ||
                !change.Delete && (saved.Folder != folder || (saved.Revision ?? saved.Version) == null ||
                    (saved.Revision ?? saved.Version) == version))
                throw new ChangeRejected("NEEDS_REVIEW");
            manager.NotifyNoteConfirmed(account, owner);
            return new(saved.Id, change.Delete ? null : Version(saved));
        }
        return new(change, fields, version, Submit, target);
    }
}
