using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud.Reminders;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

namespace WindowsCalendar.Desktop;

/// <summary>Owns the current user's explicit selections on the desktop dispatcher.</summary>
internal sealed partial class AccountWorkspace : IDisposable
{
    private readonly CalendarBook book;
    private readonly Func<WorkspaceStore> open;
    private WorkspaceStore? database;
    private ChangeQueue? queue;
    private readonly Dictionary<string, SourceBinding> taskSources = [];
    private readonly Dictionary<string, (string Id, string Name)> taskAccounts = [];
    private readonly Dictionary<string, string> taskNames = [];
    private readonly HashSet<string> movableLists = [];
    private Dictionary<string, string> memoryListIds = [];
    internal SourceBinding? TaskSource { get; private set; }
    internal string? CloudHint { get; set; }
    internal string? OutlookHint { get; set; }
    internal ReminderManager? Reminders { get; }
    internal ReminderActions? ReminderUI { get; set; }
    internal AccountPermissions Permissions { get; }
    internal AccountScope Access => Permissions.Scope;
    internal bool CanOpenTasks => taskSources.Count > 0 && taskSources.Values.All(Queue.IsCurrent);
    internal bool CanOpenCalendars => selection != null && visible.Count > 0 && visible.Values.All(Queue.IsCurrent);

    internal bool CanMoveList(string? id) => id != null && movableLists.Contains(id);

    internal (bool Edit, bool Delete, bool Move) CalendarActions(string id)
    {
        if (!CanOpenCalendars || selection == null || !Guid.TryParseExact(id, "N", out var key) ||
            Queue.Item(key) is not { Value.Deleted: false, Value.Link: { Missing: false, Base.CanEditHere: true } } row ||
            Queue.SeriesPending(key) || Queue.Outstanding.Any(o => o.Change.ItemId == key) || Queue.Drafts.Any(d => d.ItemId == key)) return default;
        var calendar = selection.Visible.Single(c => visible[c.Id].Id == row.Value.Data.SourceId);
        return (calendar.CanWrite, calendar.CanDelete, !row.Value.Link.Base.Recurring && selection.Visible.Any(calendar.CanMoveTo));
    }

    internal HashSet<string> TaskToggleTargets()
    {
        if (!CanOpenTasks) return [];
        var blocked = Queue.Outstanding.Select(op => op.Change.ItemId)
            .Concat(Queue.Drafts.Select(d => d.ItemId)).ToHashSet();
        return Queue.Items.Where(row => taskNames.ContainsKey(row.Value.Data.SourceId) &&
            row.Value is { Deleted: false, Link: { Missing: false, Base.Editable: true } } &&
            !blocked.Contains(row.Id)).Select(row => row.Id.ToString("N")).ToHashSet();
    }

    internal AccountWorkspace(CalendarBook book, Func<WorkspaceStore> open, SavedConnections? saved = null,
        IRemindersClient? reminderClient = null, LegacyReminderClient? legacy = null)
    {
        if (book.Demo) throw new InvalidOperationException();
        this.book = book;
        this.open = open;
        Permissions = new AccountPermissions(new AccountScope(AccessSources), saved);
        if (saved != null) Reminders = new ReminderManager(book, saved, Permissions, reminderClient ?? new PyiCloudClient(), legacy);
    }

    // A conditional write verifies one item. Only a complete source refresh moves LastFullRead.
    private SnapshotStatus StatusFor(IEnumerable<SourceBinding> sources)
    {
        var ids = sources.Select(s => s.Id).ToHashSet();
        var read = ids.Min(id => Queue.Source(id)?.LastFullRead ?? throw new ChangeRejected("SOURCE_UNAVAILABLE"));
        var pending = Queue.Outstanding.Where(o => ids.Contains(o.Change.Data.SourceId)).ToArray();
        int uncertain = pending.Count(o => o.State is DispatchState.Conflict or DispatchState.NeedsReview);
        return new(read, pending.Length - uncertain, uncertain);
    }

    private IReadOnlyList<AccessSource> AccessSources()
    {
        var choices = Reminders?.AccessSources().ToList() ?? [];
        if (Reminders?.CanReadNotes == true)
            foreach (var a in Reminders.Accounts.Where(a => a.Live && a.LastRead != null && a.Batch!.Account == a.Saved!.Account))
            {
                var id = NotesAutomation.SourceId(a);
                choices.Add(new(id, "iCloud 备忘录", SourceKind.Notes, false, a.CatalogRead ?? a.LastRead!.Value,
                    CanWrite: true, SupportsDelete: true, Label: "iCloud 备忘录 · " + a.Name,
                    AccountId: id, AccountLabel: "iCloud · " + a.Name) { CatalogRead = a.CatalogRead });
            }
        if (queue == null) return choices;
        void Add(SourceBinding source, bool standard, bool canWrite, bool supportsDelete, string? label,
            string? account, string? accountLabel)
        {
            if (!Queue.IsCurrent(source)) return;
            var status = StatusFor([source]);
            choices.Add(new(source.Id, source.Name, source.Kind, standard, status.ReadAt, status.Pending,
                status.Uncertain, canWrite, Label: label, SupportsDelete: supportsDelete,
                AccountId: account, AccountLabel: accountLabel));
        }
        if (selection != null)
            foreach (var calendar in selection.Visible)
                Add(visible[calendar.Id], calendar.Id == selection.ConfirmedDefault?.Id, calendar.CanWrite,
                    calendar.CanDelete, calendar.DisplayName, calendar.AccessAccountId, calendar.AccountLabel ?? "iCloud");
        foreach (var list in taskSources.Values)
        {
            var account = taskAccounts[list.Id];
            Add(list, list == TaskSource, true, true, null, account.Id, account.Name);
        }
        return choices;
    }

    internal void StopSharing(SourceKind kind)
    {
        Access.Revoke(kind);
        if (kind == SourceKind.Reminders) Access.Revoke(SourceKind.Notes);
        if (kind == SourceKind.Outlook)
            foreach (var list in taskSources.Values) Queue.Suspend(list);
        if (kind == SourceKind.ICloud)
            foreach (var source in visible.Values) Queue.Suspend(source);
    }

    private ChangeQueue Queue => queue ??= new ChangeQueue(database ??= open());
    internal void Backup() => database!.CreateRecoveryPoint();

    internal delegate Task UseSource(AccessSource source, Func<EditorSession, CancellationToken, Task> action);

    internal void EnableRefresh(UseSource use) => Access.EnableRefresh((source, ct) =>
        source.Kind is SourceKind.Reminders or SourceKind.Notes
            ? Reminders?.RefreshSourceAsync(source, ct) ?? throw new ChangeRejected("FORBIDDEN")
            : use(source, async (session, lifetime) =>
        {
            if (!session.Visible(source.Id)) throw new ChangeRejected("FORBIDDEN");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            linked.Token.ThrowIfCancellationRequested();
            await session.RefreshAsync(linked.Token, retainSnapshot: true);
        }));

    internal AutomationRequests CreateRequests(UseSource use) => new(Queue, Access,
        (source, change, check, expiresAt) => use(source, async (session, token) =>
        {
            if (!session.Visible(source.Id) || !session.CanEdit(change)) throw new ChangeRejected("FORBIDDEN");
            await session.RefreshAsync(token, retainSnapshot: true);
            token.ThrowIfCancellationRequested();
            check();
            // A grant can change while a provider is fetching the final original.
            using var authorized = CancellationTokenSource.CreateLinkedTokenSource(token);
            var remaining = expiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new ChangeRejected("PREVIEW_EXPIRED");
            authorized.CancelAfter(remaining);
            Access.PermissionsChanged += authorized.Cancel;
            try
            {
                var operation = change.Delete ? await session.DeleteVerifiedAsync(change, authorized.Token)
                    : change.WholeSeries ? await session.ChangeSeriesAsync(change, authorized.Token)
                    : await session.DeliverAsync(session.Apply(change, DateTimeOffset.UtcNow, automation: true), authorized.Token);
                // A write to one occurrence changes the resource version shared by every sibling.
                if (operation.State == DispatchState.Confirmed && (change.WholeSeries || change.Data.Options?.Repeat != null))
                    await session.RefreshAsync(authorized.Token, retainSnapshot: true);
            }
            finally { Access.PermissionsChanged -= authorized.Cancel; }
            Backup();
        }))
    {
        CalendarMoveAllowed = (from, to) => selection?.Visible.SingleOrDefault(c => visible[c.Id].Id == from) is { } origin &&
            selection.Visible.SingleOrDefault(c => visible[c.Id].Id == to) is { } destination && origin.CanMoveTo(destination)
    };

    internal EditorSession OutlookEditor(OutlookTaskReader reader, OutlookTaskFolder folder, Func<bool> enabled,
        Action refreshPanel) => OutlookEditor(reader, new OutlookSelection([folder], folder.Identity), enabled, refreshPanel);

    internal EditorSession OutlookEditor(OutlookTaskReader reader, OutlookSelection selected, Func<bool> enabled,
        Action refreshPanel, string? onlySource = null, string? destination = null)
    {
        if (selected.Folders.Length != taskSources.Count || selected.Folders.DistinctBy(f => f.Identity).Count() != taskSources.Count ||
            selected.DefaultIdentity != TaskSource?.Identity ||
            selected.Folders.Any(f => !taskSources.TryGetValue(f.Identity, out var binding) || binding.Name != f.Name))
            throw new ChangeRejected("TARGET_REQUIRED");
        var targets = taskSources.Values.Where(f => onlySource == null || f.Id == onlySource || f.Id == destination).ToArray();
        if (destination != null && (onlySource == null || targets.Length != 2)) throw new ChangeRejected("TARGET_REQUIRED");
        if (targets.Length == 0 || !targets.All(Queue.IsCurrent)) throw new ChangeRejected("TARGET_REQUIRED");
        var folders = selected.Folders.ToDictionary(f => f.Identity);
        bool Active() => enabled() && targets.All(f => ReferenceEquals(taskSources.GetValueOrDefault(f.Identity), f));
        return new EditorSession(Queue, targets, null, Active, () =>
        {
            if (!Active()) return;
            DisplayTasks();
            refreshPanel();
        }, (attempt, ct) => reader.SaveAsync(folders[attempt.Target.Identity], attempt, ct,
            attempt.Destination is { } dest ? folders[dest.Identity] : null), async ct =>
        {
            var results = new List<(SourceBinding Source, IReadOnlyList<RemoteItem> Items)>();
            foreach (var source in targets)
            {
                var snapshot = await reader.ReadForSyncAsync(folders[source.Identity], ct);
                ct.ThrowIfCancellationRequested();
                if (!Active()) throw new ChangeRejected("FORBIDDEN");
                results.Add((source, snapshot.ForSync(source)));
            }
            foreach (var (source, items) in results)
                Queue.Refresh(source, source.Identity, items, DateTimeOffset.UtcNow);
        }, targets.SingleOrDefault(t => t == TaskSource)?.Id)
        {
            MoveTargets = targets.ToDictionary(t => t.Id, t => targets.Where(other =>
                folders[t.Identity].CanMoveTo(folders[other.Identity])).Select(other => other.Id).ToArray()),
            Deletable = targets.Select(t => t.Id).ToArray(),
            DisplayNames = targets.ToDictionary(t => t.Id, t => taskNames[t.Id]),
            LoadTaskNotes = onlySource != null && !Access.Notes ? null : async (id, ct) =>
            {
                if (!Active() || onlySource != null && !Access.Notes || Queue.Item(id)?.Value.Link is not { Missing: false, Base: var original } ||
                    targets.SingleOrDefault(s => s.Id == original.Data.SourceId) is not { } source ||
                    !Queue.IsCurrent(source)) throw new ChangeRejected("FORBIDDEN");
                var notes = await reader.ReadTaskNotesAsync(folders[source.Identity], original, ct);
                if (!Active() || !Queue.IsCurrent(source) || Queue.Item(id)?.Value.Link?.Base != original)
                    throw new ChangeRejected("CONFLICT");
                return notes;
            }
        };
    }

    internal void DetachOutlook()
    {
        Access.Revoke(SourceKind.Outlook);
        memoryListIds.Clear();
        ClearOutlook();
    }

    private void ClearOutlook()
    {
        foreach (var list in taskSources.Values) Queue.Suspend(list);
        taskSources.Clear();
        taskAccounts.Clear();
        taskNames.Clear();
        movableLists.Clear();
        TaskSource = null;
        book.ClearOutlookSnapshot();
    }

    internal void ReadOutlook(OutlookTaskFolder folder, OutlookSnapshot result, bool track) =>
        ReadOutlook(new OutlookBatch(new OutlookSelection([folder], folder.Identity), [result]), track);

    internal void ReadOutlook(OutlookBatch batch, bool track)
    {
        ClearOutlook();
        try { ImportTasks(batch, track); }
        catch
        {
            DetachOutlook();
            throw;
        }
        if (track) Permissions.Restore();
        else Access.Revoke(SourceKind.Outlook);
    }

    private void ImportTasks(OutlookBatch batch, bool track)
    {
        var folders = batch.Selection.Folders;
        if (folders.Length == 0 || folders.Length != batch.Snapshots.Length ||
            folders.DistinctBy(f => f.Identity).Count() != folders.Length ||
            batch.Selection.DefaultIdentity is { } id && !folders.Any(f => f.Identity == id))
            throw new ChangeRejected("TARGET_REQUIRED");
        if (batch.Snapshots.Any(result => result.State is not (OutlookState.TasksFound or OutlookState.Empty) ||
                track && (result.IsOffline || result.IsPartial)))
            throw new ChangeRejected("SOURCE_UNAVAILABLE");
        string Label(OutlookTaskFolder f) => folders.Count(other => other.Name == f.Name) == 1 ? f.Name : f.DisplayName;
        if (!track)
        {
            // Keep the desktop's selected list across polls without exposing
            // provider identifiers or opening the persistent workspace.
            memoryListIds = folders.ToDictionary(f => f.Identity, f =>
                memoryListIds.TryGetValue(f.Identity, out var id) ? id : Guid.NewGuid().ToString("N"));
            var names = new Dictionary<string, string>();
            var tasks = new List<Todo>();
            foreach (var (folder, result) in folders.Zip(batch.Snapshots))
            {
                var label = Label(folder) + (result.IsOffline ? "（离线）" : "") + (result.IsPartial ? "（部分）" : "");
                var key = memoryListIds[folder.Identity];
                names.Add(key, label);
                tasks.AddRange(result.Tasks.Select(item =>
                    new Todo(item.SessionId(key), item.Title, item.DueDate, item.Completed, List: label,
                        SourceId: key, RemindAt: item.RemindAt, UnresolvedReminder: item.UnresolvedReminder,
                        Priority: item.Priority, CreatedAt: item.CreatedAt) { CompletedDate = item.CompletedDate }));
            }
            book.DisplayOutlookSnapshot(Summary(names), tasks, lists: names);
            return;
        }
        memoryListIds.Clear();
        var imports = folders.Zip(batch.Snapshots).Select(pair =>
        {
            var folder = pair.First;
            var source = Queue.Bind(SourceKind.Outlook, folder.Identity, folder.Name);
            taskSources.Add(folder.Identity, source);
            taskAccounts.Add(source.Id, (folder.AccessAccountId, folder.AccountLabel));
            taskNames.Add(source.Id, Label(folder));
            if (folders.Any(folder.CanMoveTo)) movableLists.Add(source.Id);
            if (folder.Identity == batch.Selection.DefaultIdentity) TaskSource = source;
            return (source, items: pair.Second.ForSync(source));
        }).ToArray();
        foreach (var (source, items) in imports)
            Queue.Refresh(source, source.Identity, items, DateTimeOffset.UtcNow);
        DisplayTasks();
    }

    private static string Summary(Dictionary<string, string> names) =>
        names.Count == 1 ? names.Values.Single() : $"{names.Count} 个清单";

    private void DisplayTasks()
    {
        var tasks = Queue.DesktopItems().Where(r => taskNames.ContainsKey(r.Value.Data.SourceId) &&
            !r.Value.Deleted && r.Value.Link?.Missing != true).Select(row =>
        {
            var d = row.Value.Data;
            return new Todo(row.Id.ToString("N"), d.Title, d.DueDate, d.Completed, checked((int)row.Revision),
                taskNames[d.SourceId], d.Notes, d.RemindAt, d.SourceId, d.UnresolvedReminder, d.Priority, row.Value.Link?.Base.CreatedAt)
            {
                CompletedAt = row.Value.CompletedAt,
                CompletedDate = d.Completed && row.Value.CompletedAt == null ? row.Value.Link?.Base.CompletedDate : null
            };
        });
        book.DisplayOutlookSnapshot(Summary(taskNames), tasks, StatusFor(taskSources.Values), new(taskNames));
    }

    public void Dispose()
    {
        Reminders?.Dispose();
        Access.Revoke();
        database?.Dispose();
    }
}
