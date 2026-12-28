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
internal sealed partial class NotesAutomation(ReminderManager manager)
{
    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    internal static string SourceId(ReminderAccount account) =>
        Digest($"WindowsCalendar.notes.account.v1\0{account.Region}\0{account.Saved!.Account}");

    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString() : null;

    internal static string Label(string name, int limit = 256)
    {
        if (string.IsNullOrWhiteSpace(name)) return "无标题";
        if (name.Length <= limit) return name;
        return name[..(char.IsHighSurrogate(name[limit - 2]) ? limit - 2 : limit - 1)] + "…";
    }

    // A read-only item may not have a change tag. In that case bind continuations
    // to the exact text returned by the service, never to just a timestamp.
    internal static string Version(CloudNote note) => note.Revision ?? note.Version ??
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

    private static bool Flag(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.GetBoolean();

    private static bool PrivateTrash(CloudNote note, CloudNotesResult catalog) => note is
        { IsPrivate: true, Trash: true, Locked: false } && catalog.Folders.Any(f => f.Id == note.Folder &&
            f.Trash && f.IsPrivate && f.Parent == null);

    internal async Task<object> ExecuteAsync(AccessSource source, string name, JsonElement args,
        bool canWrite, CancellationToken token, AutomationFiles? files = null)
    {
        if (source.Kind != SourceKind.Notes || Text(args, "sourceId") != source.Id ||
            manager.Accounts.SingleOrDefault(a => a.Live && SourceId(a) == source.Id) is not { } account)
            throw new ChangeRejected("FORBIDDEN");
        bool writing = name is "note_create" or "note_update" or "note_delete" or "note_move" or
            "note_restore" or "note_folder_create";
        if (!writing && name is not ("note_folders" or "note_list" or "note_get" or "note_document" or "file_download"))
            throw new ChangeRejected("INVALID_INPUT");
        bool media = name == "file_download" || Flag(args, "includeAttachments");
        if (writing && (!canWrite || !source.CanWrite || name == "note_delete" && !source.SupportsDelete) ||
            media && files == null) throw new ChangeRejected("FORBIDDEN");
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        var expected = Text(args, "ifVersion");
        int fileStart = args.TryGetProperty("attachmentOffset", out var first) ? first.GetInt32() : 0;
        if (offset < 0 || fileStart > 0 && !media || (offset > 0 || fileStart > 0) && expected == null)
            throw new ChangeRejected("INVALID_INPUT");
        string owner = account.Saved!.Account;
        var catalog = await RequestAsync(account, owner, new("browse"), token);
        var folders = ActiveFolders(catalog);
        bool deleted = name == "note_restore" || Flag(args, "trash");
        bool InScope(CloudNote item) => deleted ? PrivateTrash(item, catalog) : Visible(item, folders);
        var allowed = deleted ? catalog.Folders.Where(f => f.Trash && f.IsPrivate && f.Parent == null)
            .ToDictionary(f => f.Id) : folders;
        string? folder = Text(args, "folderId"), id = Text(args, "id");
        if (name == "note_folders")
            return allowed.Values.OrderByDescending(f => f.IsDefault).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal).Select(f => (object)new
                {
                    kind = "noteFolder", sourceId = source.Id, id = f.Id, name = Label(f.Name),
                    parentId = f.Parent, isDefault = f.IsDefault, trash = f.Trash
                }).ToArray();
        if (name == "note_list")
        {
            if (folder != null && !allowed.ContainsKey(folder)) throw new ChangeRejected("NOT_FOUND");
            var query = Text(args, "query") ?? "";
            bool? pinned = args.TryGetProperty("pinned", out var pin) ? pin.GetBoolean() : null;
            bool excerpts = Text(args, "searchIn") == "preview";
            bool alphabetic = Text(args, "sort") == "title";
            bool preview = Flag(args, "includePreview");
            return catalog.Rows.Where(n => InScope(n) && (folder == null || n.Folder == folder) &&
                    (pinned == null || n.Pinned == pinned) && (n.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        excerpts && n.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(n => n.Pinned && !n.Trash)
                .ThenBy(n => alphabetic ? n.Title : "", StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(n => n.Modified).ThenBy(n => n.Id, StringComparer.Ordinal)
                .Select(n =>
                {
                    var item = new Dictionary<string, object?>
                    {
                        ["kind"] = "note", ["sourceId"] = source.Id, ["id"] = n.Id, ["folderId"] = n.Folder,
                        ["pinned"] = n.Pinned, ["trash"] = n.Trash, ["title"] = Label(n.Title, 512),
                        ["modified"] = n.Modified, ["version"] = Version(n)
                    };
                    if (preview) item["preview"] = string.IsNullOrWhiteSpace(n.Snippet) ? "" : Label(n.Snippet, 512);
                    return (object)item;
                }).ToArray();
        }
        if (name == "note_folder_create")
        {
            var label = Text(args, "name")!;
            if (string.IsNullOrWhiteSpace(label) || label.Length > 64 || label.Trim() != label ||
                label.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) throw new ChangeRejected("INVALID_INPUT");
            return Folder(source, account, owner, label, folders);
        }
        CloudNote? original = null;
        if (name != "note_create")
        {
            var row = catalog.Rows.SingleOrDefault(n => n.Id == id && InScope(n)) ?? throw new ChangeRejected("NOT_FOUND");
            if (expected != null && row.Revision != null && expected != row.Revision) throw new ChangeRejected("CONFLICT");
            var opened = await RequestAsync(account, owner, new("open", catalog.Handle, id, Structured: true, SkipPreviews: true), token);
            original = opened.Selected;
            if (original?.Body == null || original.Id != id || !InScope(original)) throw new ChangeRejected("NOT_FOUND");
            if (original.Folder != row.Folder || expected != null && expected != Version(original) ||
                row.Revision != null && row.Revision != Version(original)) throw new ChangeRejected("CONFLICT");
            original = original with { Pinned = row.Pinned, SyncedAt = original.SyncedAt ?? DateTimeOffset.UtcNow };
            if (name == "note_get") return Detail(source, original, offset, canWrite, media, fileStart);
            if (name == "note_document") return Document(source, original, offset, media);
            if (name == "file_download")
            {
                var file = original.Paper?.Objects.SingleOrDefault(p => p.Key == Text(args, "fileId")) ??
                    throw new ChangeRejected("NOT_FOUND");
                if (!Downloadable(file, original)) throw new ChangeRejected("READ_ONLY");
                var result = await RequestAsync(account, owner, new("asset", opened.Handle, id, original.Version,
                    Structured: true, Piece: file.Key, PieceVersion: file.Version), token);
                if (result.Asset is not { } bytes || file.Size > 0 && bytes.Length != file.Size)
                    throw new ChangeRejected("CONFLICT");
                return new AttachmentContent(FileName(file), EventFile.TypeFor(FileName(file)), bytes);
            }
            if (!(name == "note_update" ? original.Editable : original.CanRelocate) ||
                original.Version == null || original.Folder == null) throw new ChangeRejected("READ_ONLY");
            if (expected != original.Version) throw new ChangeRejected("CONFLICT");
            if (name is not ("note_move" or "note_restore")) folder = original.Folder;
            else if (folder == original.Folder) throw new ChangeRejected("CONFLICT");
        }
        if (PathTo(folders, folder) is not { Length: > 0 } destination) throw new ChangeRejected("TARGET_REQUIRED");
        var patch = name == "note_update" ? args.GetProperty("patch") : args;
        ItemData? baseline = original == null ? null : new(source.Id, original.Title, original.Body);
        var title = Text(patch, "title") ?? original?.Title ?? "";
        var body = Text(patch, "body")?.ReplaceLineEndings("\n") ?? original?.Body ?? "";
        CloudPaper? paper = null;
        var fields = new HashSet<string>();
        string? detail = null;
        if (name is "note_create" or "note_update")
        {
            if (patch.TryGetProperty("title", out _)) fields.Add("title");
            if (patch.TryGetProperty("body", out _)) fields.Add("body");
            if (name == "note_create") fields.Add("folderId");
            if (original?.Paper != null || patch.TryGetProperty("edits", out _) || patch.TryGetProperty("editsUploadId", out _))
            {
                if (original != null && original.Paper == null && original.Issue != null) throw new ChangeRejected("READ_ONLY");
                var edits = new NotesPaperEdits(original?.Paper ?? CloudPaper.FromText(original?.Body ?? ""), source.Id, files);
                if (body != original?.Body) edits.SetBody(body);
                paper = edits.Build(patch);
                body = paper.Text;
                fields.UnionWith(edits.Fields);
                if (edits.Fields.Any()) detail = EditSummary(paper, original?.Paper, fields);
            }
            if (NotesCloudText.Problem(title, body, paper) != null) throw new ChangeRejected("INVALID_INPUT");
            if (title == original?.Title && body == original.Body && (paper == null || paper.Same(original.Paper)))
                throw new ChangeRejected("CONFLICT");
        }
        else fields.Add(name == "note_delete" ? "delete" : "folderId");
        var data = new ItemData(source.Id, title, body);
        var change = new ItemChange(Guid.Empty, original == null ? Guid.NewGuid() : Guid.ParseExact(original.Id, "N"),
            original == null ? 0 : 1, data, Delete: name == "note_delete", Baseline: baseline, StrictVersion: true);
        var target = source.DisplayName + " / " + NotesCloudText.FolderPath(destination[^1], folders);
        if (name is "note_move" or "note_restore")
            detail = "从" + (deleted ? "最近删除" : NotesCloudText.FolderPath(folders[original!.Folder!], folders)) + "移至所选文件夹";
        if (target.Length > 256 || target.Any(char.IsControl)) throw new ChangeRejected("TARGET_REQUIRED");
        return Prepare(source, account, owner, destination, change, fields.Order().ToArray(), original?.Version, target,
            name, original?.Folder, paper, detail);
    }

    private CloudMutation Folder(AccessSource source, ReminderAccount account, string owner, string label,
        Dictionary<string, CloudFolder> folders)
    {
        bool Exists(Dictionary<string, CloudFolder> rows) => rows.Values.Any(f => f.Parent == null &&
            string.Equals(f.Name, label, StringComparison.OrdinalIgnoreCase));
        if (Exists(folders)) throw new ChangeRejected("CONFLICT");
        int sent = 0;
        async Task<CloudConfirmation> Submit(CancellationToken token)
        {
            if (Interlocked.Exchange(ref sent, 1) != 0) throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
            var catalog = await RequestAsync(account, owner, new("browse"), token);
            if (Exists(ActiveFolders(catalog))) throw new ChangeRejected("CONFLICT");
            var result = await RequestAsync(account, owner, new("createFolder", catalog.Handle, Title: label), token);
            if (result.CreatedFolder == null || !ActiveFolders(result).Values.Any(f => f.Id == result.CreatedFolder &&
                f.Parent == null && f.Name == label)) throw new ChangeRejected("NEEDS_REVIEW");
            manager.NotifyNoteConfirmed(account, owner);
            return new(result.CreatedFolder, null);
        }
        return new(new(Guid.Empty, Guid.NewGuid(), 0, new(source.Id, label)), ["folder"], null, Submit);
    }

    private CloudMutation Prepare(AccessSource source, ReminderAccount account, string owner, CloudFolder[] destination,
        ItemChange change, string[] fields, string? version, string target, string name, string? previousFolder,
        CloudPaper? paper, string? detail)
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
                bool VisibleNow(CloudNote n) => name == "note_restore" ? PrivateTrash(n, catalog) : Visible(n, folders);
                var row = catalog.Rows.SingleOrDefault(n => n.Id == id);
                if (row == null || !VisibleNow(row) || row.Folder != previousFolder ||
                    row.Revision != null && row.Revision != version) throw new ChangeRejected("CONFLICT");
                if (row.Revision == null)
                {
                    var check = await RequestAsync(account, owner, new("open", catalog.Handle, id, Structured: true, SkipPreviews: true), token);
                    if (check.Selected is not { } live || !VisibleNow(live) ||
                        !(name == "note_update" ? live.Editable : live.CanRelocate) ||
                        live.Id != id || live.Folder != previousFolder || live.Version != version) throw new ChangeRejected("CONFLICT");
                }
            }
            var data = change.Data;
            var local = manager.Notes?.Archive.Load(owner);
            if (id != null && local?.Outbox.Any(c => c.Id == id) == true) throw new ChangeRejected("CONFLICT");
            var query = name switch
            {
                "note_delete" => new NotesQuery("trash", catalog.Handle, id, version, Structured: true),
                "note_move" or "note_restore" => new NotesQuery(name == "note_move" ? "move" : "restore",
                    catalog.Handle, id, version, folder, Structured: true),
                _ => new NotesQuery(id == null ? "create" : "update", catalog.Handle, id, version,
                    id == null ? folder : null, data.Title, paper == null ? NotesCloudText.ForWrite(data.Notes!) : data.Notes,
                    Structured: paper != null, Paper: paper, Replica: paper != null ? local?.Replica : null, SkipPreviews: true)
            };
            var result = await RequestAsync(account, owner, query, token);
            if (result.Selected is not { Locked: false, IsPrivate: true } saved || id != null && saved.Id != id ||
                saved.Trash != change.Delete || saved.Title != data.Title ||
                name is "note_create" or "note_update" && saved.Body != data.Notes ||
                paper != null && !paper.Same(saved.Paper, receipt: true) ||
                !change.Delete && (saved.Folder != folder || (saved.Revision ?? saved.Version) == null ||
                    (saved.Revision ?? saved.Version) == version))
                throw new ChangeRejected("NEEDS_REVIEW");
            manager.NotifyNoteConfirmed(account, owner);
            return new(saved.Id, change.Delete ? null : Version(saved));
        }
        return new(change, fields, version, Submit, target, detail, paper?.MediaBytes ?? 0, paper?.Readable());
    }
}
