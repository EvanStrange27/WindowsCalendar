using System.IO;
using System.Text.Json;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;
using WindowsCalendar.Storage;

// Run the actual permission store, adapters, previews, approvals and both
// transports. Only the provider boundary is replaced by an in-memory account.
internal sealed class CloudScopeFixture : IRemindersClient, INotesClient, IDisposable
{
    private static string Key() => Guid.NewGuid().ToString("N");
    private readonly string account = Key();
    private readonly List<ReminderList> lists =
    [
        new(Key(), "Projects", "#007AFF", true) { Version = Key(), IsDefault = true, SectionsLoaded = true },
        new(Key(), "Reading", "#339966", true) { Version = Key(), SectionsLoaded = true }
    ];
    private readonly CloudFolder folder = new(Key(), "Notes", null, false, true, true);
    private readonly AccountWorkspace workspace;
    private readonly AutomationRequests requests;
    private CloudNote? note;
    private readonly CloudFolder trash = new(Key(), "Trash", null, true, IsPrivate: true);
    private readonly List<CloudFolder> added = [];
    private readonly Dictionary<string, byte[]> files = [];
    private readonly Dictionary<string, ReminderItem> reminders = [];
    internal ReadService Service { get; }
    public bool Installed => true;
    internal CloudScopeFixture(string directory)
    {
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        workspace = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(directory, "fixture.sqlite")),
            new SavedConnections(directory), this);
        var manager = workspace.Reminders!;
        manager.SetActiveAsync(true).GetAwaiter().GetResult();
        manager.ConnectAsync(new("import", "CN", Session: "fixture"), null, default).GetAwaiter().GetResult();
        requests = workspace.CreateRequests((_, _) => throw new InvalidOperationException("Incorrect provider"));
        Service = new ReadService(book, requests, workspace.Access) { Cloud = manager };
        manager.Notes = new NotesSync(manager, new NotesArchive(null), new());
        workspace.EnableRefresh((_, _) => throw new InvalidOperationException("Incorrect provider"));
        Step("cloud");
    }

    internal void Step(string step)
    {
        if (step == "cloud-confirm")
        {
            requests.DecideAsync(requests.Pending.Single().Change.RequestId, true).GetAwaiter().GetResult();
            return;
        }
        if (step == "cloud-off") { workspace.Permissions.Revoke(); return; }
        var groups = workspace.Permissions.Groups();
        if (groups.Length != 2 || workspace.Access.Grantable.Count != 3) throw new Exception("Account grouping");
        if (step == "cloud-notes")
        {
            workspace.Permissions.ApplyGroups(groups.Where(g => g.Kind == SourceKind.Notes).ToArray(), false, false,
                [], false, [], false, []);
            return;
        }
        string[] ids = groups.Select(g => g.Id).ToArray();
        workspace.Permissions.ApplyGroups(groups, true, false, ids, false, step == "cloud-delete" ? ids : [],
            false, [], attachments: step == "cloud-delete", reminderDetails: step == "cloud-delete");
    }

    public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
    {
        if (request.Region != "CN") throw new Exception("Wrong account");
        string? id = null;
        if (request.Change is { } c)
        {
            var p = c.Patch ?? new Dictionary<string, object?>();
            if (c.Action == "createList" && c.SourceId == account)
            {
                id = Key();
                lists.Add(new(id, (string)p["name"]!, null, true) { Version = Key(), SectionsLoaded = true });
            }
            else
            {
                var list = lists.Single(l => l.Id == c.SourceId);
                int index = lists.IndexOf(list);
                if (c.IsCatalog && list.Version != c.Version) throw new ReminderException("conflict");
                lists[index] = list with { Version = Key() };
                id = list.Id;
                switch (c.Action)
                {
                    case "renameList": lists[index] = lists[index] with { Name = (string)p["name"]! }; break;
                    case "createSection":
                        id = Key();
                        lists[index] = lists[index] with { Sections = [.. list.Sections, new(id, (string)p["name"]!, Key())] };
                        break;
                    case "deleteList":
                        if (list.IsDefault) throw new ReminderException("lastList");
                        lists.RemoveAt(index);
                        foreach (var key in reminders.Values.Where(r => r.SourceId == list.Id).Select(r => r.Id).ToArray())
                            reminders.Remove(key);
                        break;
                    default: id = ApplyTask(c, list, index, p); break;
                }
            }
        }
        return Task.FromResult(new ReminderBatch
        {
            Backend = "cloudkit", Account = account, Session = "fixture", Lists = lists.ToArray(),
            Tasks = reminders.Values.ToArray(), ChangedId = id, CanUrgent = true
        });
    }

    private string ApplyTask(ReminderChange c, ReminderList list, int index, IReadOnlyDictionary<string, object?> patch)
    {
        var id = c.Id ?? Key();
        if (c.Id != null && (!reminders.TryGetValue(id, out var item) || item.SourceId != list.Id || item.Version != c.Version))
            throw new ReminderException("conflict");
        var row = reminders.GetValueOrDefault(id) ?? new ReminderItem
        {
            Id = id, Title = "", Version = Key(), SourceId = list.Id, ParentId = c.ParentId, Editable = true,
            CanSchedule = true, CanSection = c.ParentId == null, CanLocation = true, CanUrgent = true, CanTags = true,
            CanUrl = true, Flagged = false, Urgent = false
        };
        if (c.ParentId != null && reminders[c.ParentId].Version != c.ParentVersion) throw new ReminderException("conflict");
        if (c.Action == "delete") reminders.Remove(id);
        else
        {
            foreach (var (key, obj) in patch)
            {
                row = key switch
                {
                    "title" => row with { Title = (string)obj! },
                    "notes" => row with { Notes = (string)obj! },
                    "url" => row with { Url = (string)obj! },
                    "completed" => row with { Completed = (bool)obj!, CompletedAt = (bool)obj! ? DateTimeOffset.UtcNow : null },
                    "flagged" => row with { Flagged = (bool)obj! },
                    "urgent" => row with { Urgent = (bool)obj! },
                    "priority" => row with { Priority = (int)obj! },
                    "tags" => row with { Tags = (string[])obj! },
                    "location" => row with { Location = (ReminderLocation?)obj },
                    "image" when obj is ReminderImage { Width: > 0, Height: > 0 } => row with { ImageCount = row.ImageCount + 1 },
                    "repeat" => row with { Recurring = obj != null, Repeat = (string?)obj },
                    "dueDate" => row with { DueDate = obj is string day ? DateOnly.Parse(day) : null },
                    "time" => row with { Time = obj is string time ? new DateTimeOffset(DateTime.Parse($"{patch["dueDate"]} {time}")) : null },
                    "section" => row with { SectionId = Section(obj) },
                    "destination" => row with { SourceId = (string)obj!, SectionId = null },
                    _ => throw new ReminderException("input")
                };
            }
            reminders[id] = row with { Version = Key() };
        }
        if (row.ParentId is { } parent)
            reminders[parent] = reminders[parent] with { HasChildren = reminders.Values.Any(r => r.ParentId == parent), Version = Key() };
        return id;

        string? Section(object? input)
        {
            if (input == null) return null;
            var value = JsonSerializer.SerializeToElement(input);
            if (value.TryGetProperty("id", out var key))
                return list.Sections.Single(s => s.Id == key.GetString() &&
                    s.Version == value.GetProperty("version").GetString()).Id;
            var section = new ReminderSection(Key(), value.GetProperty("name").GetString()!, Key());
            lists[index] = lists[index] with { Sections = [.. list.Sections, section] };
            return section.Id;
        }
    }

    public Task<CloudNotesResult> RunNotesAsync(string region, string owner, string session, NotesQuery query,
        CancellationToken token)
    {
        query.Validate();
        if (region != "CN" || account != owner || session != "fixture") throw new Exception("Wrong account");
        bool browse = query.Action is "browse" or "createFolder";
        string? created = null;
        if (query.Action == "createFolder")
        {
            created = Key();
            added.Add(new(created, query.Title!, null, false, IsPrivate: true));
        }
        if (!browse && (query.Id != note?.Id || query.Folder != null && query.Folder != folder.Id &&
            !added.Any(f => f.Id == query.Folder) || (query.Mutation || query.Action == "asset") &&
            query.Version != note?.Version)) throw new ReminderException("conflict");
        if (query.Action == "asset")
        {
            var piece = note!.Paper!.Objects.Single(o => o.Key == query.Piece && o.Version == query.PieceVersion);
            return Task.FromResult(new CloudNotesResult { Account = account, Handle = "fixture", Asset = files[piece.Key] });
        }
        if (!browse && query.Mutation)
        {
            var version = Key();
            var paper = query.Paper;
            if (paper != null)
            {
                var saved = paper.Objects.Select(p =>
                {
                    var key = p.Version == null ? Key() : p.Key;
                    if (p.Data != null) files.Add(key, p.Data);
                    return p with { Data = null, Key = key, Version = p.Kind == "table" || p.Version == null ? Key() : p.Version };
                }).ToArray();
                paper = paper.Rebase(paper, paper with { Objects = saved });
            }
            var body = query.Body is { } text ? (paper == null && text.EndsWith('\n') ? text[..^1] : text) : note!.Body!;
            var target = query.Action == "trash" ? trash.Id : query.Folder ?? note!.Folder;
            var now = DateTimeOffset.UtcNow;
            note = new(query.Id ?? Key(), target, query.Title ?? note!.Title, body.Split('\n')[0], now.AddDays(-3), false,
                query.Action == "trash", body, version, true, version, true, Pinned: query.Action != "trash",
                SyncedAt: now, Paper: paper ?? (query.Body == null ? note?.Paper : CloudPaper.FromText(body)));
        }
        var result = new CloudNotesResult
        {
            Account = account, Handle = "fixture", Folders = browse ? [folder, trash, .. added] : [], CreatedFolder = created,
            Rows = browse && note != null ? [NotesArchive.Row(note)] : [],
            Selected = browse ? null : note
        };
        result.Validate(account, query);
        return Task.FromResult(result);
    }

    public void Dispose() => workspace.Dispose();
}
