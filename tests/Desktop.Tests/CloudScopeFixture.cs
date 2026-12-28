using System.IO;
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
    private readonly ReminderList list = new(Key(), "Projects", "#007AFF", true);
    private readonly ReminderList other = new(Key(), "Reading", "#339966", true);
    private readonly CloudFolder folder = new(Key(), "Notes", null, false, true, true);
    private readonly AccountWorkspace workspace;
    private readonly AutomationRequests requests;
    private CloudNote? note;
    private readonly CloudFolder trash = new(Key(), "Trash", null, true, IsPrivate: true);
    private readonly List<CloudFolder> added = [];
    private readonly Dictionary<string, byte[]> files = [];
    private ReminderItem? reminder;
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
        string[] ids = groups.Select(g => g.Id).ToArray();
        workspace.Permissions.ApplyGroups(groups, true, false, ids, false, step == "cloud-delete" ? ids : [],
            false, [], attachments: step == "cloud-delete");
    }

    public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
    {
        if (request.Region != "CN") throw new Exception("Wrong account");
        string? id = null;
        if (request.Change is { } c)
        {
            if (c.SourceId != list.Id || c.Id != reminder?.Id || c.Version != reminder?.Version)
                throw new ReminderException("conflict");
            id = c.Id ?? Key();
            reminder = c.Action == "delete" ? null : new()
            {
                SourceId = list.Id, Version = Key(), Id = id, Editable = true,
                Title = c.Patch!.GetValueOrDefault("title") as string ?? reminder!.Title,
                Completed = c.Patch!.GetValueOrDefault("completed") as bool? ?? reminder?.Completed ?? false
            };
        }
        return Task.FromResult(new ReminderBatch
        {
            Backend = "cloudkit", Account = account, Session = "fixture", Lists = [list, other],
            Tasks = reminder == null ? [] : [reminder], ChangedId = id
        });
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
            note = new(query.Id ?? Key(), target, query.Title ?? note!.Title, "", now, false,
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
