using System.Threading;
using System.Threading.Tasks;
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
    internal SourceBinding? TaskSource { get; private set; }
    internal string? CloudHint { get; set; }
    internal string? OutlookHint { get; set; }
    internal AccountPermissions Permissions { get; }
    internal AccountScope Access => Permissions.Scope;
    internal bool CanOpenTasks => TaskSource != null && Queue.IsCurrent(TaskSource);
    internal bool CanOpenCalendars => selection != null && visible.Count > 0 && visible.Values.All(Queue.IsCurrent);

    internal HashSet<string> TaskToggleTargets()
    {
        if (!CanOpenTasks) return [];
        var blocked = Queue.Outstanding.Select(op => op.Change.ItemId)
            .Concat(Queue.Drafts.Select(d => d.ItemId)).ToHashSet();
        return Queue.Items.Where(row => row.Value.Data.SourceId == TaskSource!.Id &&
            row.Value is { Deleted: false, Link: { Missing: false, Base.Editable: true } } &&
            !blocked.Contains(row.Id)).Select(row => row.Id.ToString("N")).ToHashSet();
    }

    internal AccountWorkspace(CalendarBook book, Func<WorkspaceStore> open, SavedConnections? saved = null)
    {
        if (book.Demo) throw new InvalidOperationException();
        this.book = book;
        this.open = open;
        Permissions = new AccountPermissions(new AccountScope(AccessSources), saved);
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
        if (queue == null) return [];
        var choices = new List<AccessSource>();
        void Add(SourceBinding source, bool standard, bool canWrite, bool hasDuplicateName = false)
        {
            if (!Queue.IsCurrent(source)) return;
            var status = StatusFor([source]);
            choices.Add(new(source.Id, source.Name, source.Kind, standard, status.ReadAt, status.Pending,
                status.Uncertain, canWrite, HasDuplicateName: hasDuplicateName));
        }
        if (selection != null)
            foreach (var calendar in selection.Visible)
                Add(visible[calendar.Id], calendar.Id == selection.ConfirmedDefault?.Id, calendar.CanWrite,
                    calendar.HasDuplicateName);
        if (TaskSource != null) Add(TaskSource, true, true);
        return choices;
    }

    internal void StopSharing(SourceKind kind)
    {
        Access.Revoke(kind);
        if (kind == SourceKind.Outlook && TaskSource != null) Queue.Suspend(TaskSource);
        if (kind == SourceKind.ICloud)
            foreach (var source in visible.Values) Queue.Suspend(source);
    }

    private ChangeQueue Queue => queue ??= new ChangeQueue(database ??= open());
    internal void Backup() => database!.CreateRecoveryPoint();

    internal delegate Task UseSource(AccessSource source, Func<EditorSession, CancellationToken, Task> action);

    internal void EnableRefresh(UseSource use) => Access.EnableRefresh((source, ct) =>
        use(source, async (session, lifetime) =>
        {
            if (!session.Visible(source.Id)) throw new ChangeRejected("FORBIDDEN");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            linked.Token.ThrowIfCancellationRequested();
            await session.RefreshAsync(linked.Token, retainSnapshot: true);
        }));

    internal AutomationRequests CreateRequests(UseSource use) => new(Queue, Access,
        (source, change, check) => use(source, async (session, token) =>
        {
            if (!session.Visible(source.Id) || !session.CanEdit(change)) throw new ChangeRejected("FORBIDDEN");
            await session.RefreshAsync(token, retainSnapshot: true);
            token.ThrowIfCancellationRequested();
            check();
            var operation = session.Apply(change, DateTimeOffset.UtcNow);
            await session.DeliverAsync(operation, token);
            Backup();
        }));

    internal EditorSession OutlookEditor(OutlookTaskReader reader, OutlookTaskFolder folder, Func<bool> enabled,
        Action refreshPanel)
    {
        var source = TaskSource;
        if (source == null || source.Identity != folder.Identity || !Queue.IsCurrent(source))
            throw new ChangeRejected("TARGET_REQUIRED");
        bool Active() => TaskSource == source && enabled();
        return new EditorSession(Queue, [source], null, Active, () =>
        {
            if (TaskSource != source) return;
            DisplayTasks(source);
            refreshPanel();
        }, (attempt, ct) => reader.SaveAsync(folder, attempt, ct), async ct =>
        {
            var snapshot = await reader.ReadForSyncAsync(folder, ct);
            ct.ThrowIfCancellationRequested();
            if (!Active()) throw new ChangeRejected("FORBIDDEN");
            Queue.Refresh(source, folder.Identity, snapshot.ForSync(source), DateTimeOffset.UtcNow);
        });
    }

    internal void DetachOutlook()
    {
        Access.Revoke(SourceKind.Outlook);
        ClearOutlook();
    }

    private void ClearOutlook()
    {
        if (TaskSource != null) Queue.Suspend(TaskSource);
        TaskSource = null;
        book.ClearOutlookSnapshot();
    }

    internal void ReadOutlook(OutlookTaskFolder folder, OutlookSnapshot result, bool track)
    {
        ClearOutlook();
        try { ImportTasks(folder, result, track); }
        catch
        {
            DetachOutlook();
            throw;
        }
        if (track) Permissions.Restore();
        else Access.Revoke(SourceKind.Outlook);
    }

    private void ImportTasks(OutlookTaskFolder folder, OutlookSnapshot result, bool track)
    {
        if (result.State is not (OutlookState.TasksFound or OutlookState.Empty))
            throw new ChangeRejected("SOURCE_UNAVAILABLE");
        if (!track)
        {
            var label = folder.Name + (result.IsOffline ? "（离线）" : "") + (result.IsPartial ? "（部分）" : "");
            book.DisplayOutlookSnapshot(label, result.Tasks.Select(item =>
                new Todo(Guid.NewGuid().ToString("N"), item.Title, item.DueDate, item.Completed, List: label,
                    RemindAt: item.RemindAt, UnresolvedReminder: item.UnresolvedReminder)));
            return;
        }
        if (result.IsOffline || result.IsPartial) throw new ChangeRejected("SOURCE_UNAVAILABLE");
        var source = Queue.Bind(SourceKind.Outlook, folder.Identity, folder.Name);
        Queue.Refresh(source, folder.Identity, result.ForSync(source), DateTimeOffset.UtcNow);
        TaskSource = source;
        DisplayTasks(source);
    }

    private void DisplayTasks(SourceBinding source)
    {
        var tasks = Queue.Items.Where(r => r.Value.Data.SourceId == source.Id &&
            !r.Value.Deleted && r.Value.Link?.Missing != true).Select(row =>
        {
            var d = row.Value.Data;
            return new Todo(row.Id.ToString("N"), d.Title, d.DueDate, d.Completed, checked((int)row.Revision),
                source.Name, d.Notes, d.RemindAt, source.Id, d.UnresolvedReminder);
        });
        book.DisplayOutlookSnapshot(source.Name, tasks, StatusFor([source]));
    }

    public void Dispose()
    {
        Access.Revoke();
        database?.Dispose();
    }
}
