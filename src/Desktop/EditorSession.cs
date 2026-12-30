using System.Threading;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

// A window can see only the explicitly selected targets. Reopening the app creates no account session.
internal sealed class EditorSession
{
    private readonly DemoWorkspace? demo;
    private readonly Dictionary<string, SourceBinding> targets;
    private readonly Func<bool> active;
    private readonly Func<DeliveryAttempt, CancellationToken, Task<DeliveryReceipt>>? send;
    private readonly Func<CancellationToken, Task>? refresh;
    private readonly Action changed;
    internal ChangeQueue Queue { get; }
    internal bool Local => demo != null;
    internal DesktopDelivery? Desktop { get; set; }
    internal void Repaint() { if (active()) changed(); }
    internal string? Calendar { get; }
    internal IReadOnlyDictionary<string, string>? CalendarColors { get; init; }
    internal string? TaskList { get; }
    internal string[] TaskLists => targets.Values.Where(t => t.Kind == SourceKind.Outlook).Select(t => t.Id).ToArray();
    internal IReadOnlyDictionary<string, string>? DisplayNames { get; init; }
    internal Func<SourceBinding, RemoteItem, EventFile, CancellationToken, Task<byte[]>>? LoadEventFile { get; init; }

    internal async Task<byte[]> GetEventFileAsync(Guid id, long revision, EventFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!active()) throw new ChangeRejected("FORBIDDEN");
        if (file.Kind is EventFileKind.Upload or EventFileKind.Inline) return file.Bytes();
        if (Queue.Item(id) is not { Value: { Deleted: false, Link: { Missing: false, Base: { } remote } } } row ||
            row.Revision != revision || !targets.TryGetValue(remote.Data.SourceId, out var source) ||
            !Queue.IsCurrent(source) || LoadEventFile == null ||
            !remote.Data.Files.Contains(file) && remote.SeriesMaster?.Files.Contains(file) != true)
            throw new ChangeRejected("CONFLICT");
        var bytes = await LoadEventFile(source, remote.Data.Files.Contains(file) ? remote :
            remote with { Data = remote.SeriesMaster! }, file, ct);
        ct.ThrowIfCancellationRequested();
        if (!active() || !Queue.IsCurrent(source) || Queue.Item(id) != row) throw new ChangeRejected("CONFLICT");
        return bytes;
    }

    internal Func<Guid, CancellationToken, Task<string>>? LoadTaskNotes { get; init; }
    internal IReadOnlyDictionary<string, string[]> MoveTargets { get; init; } = new Dictionary<string, string[]>();
    internal IReadOnlyDictionary<string, string?> CalendarOwners { get; init; } = new Dictionary<string, string?>();
    internal bool CrossAccount(string from, string to) => CalendarOwners.TryGetValue(from, out var a) &&
        CalendarOwners.TryGetValue(to, out var b) && a != b;
    internal string[] Deletable { get; init; } = [];
    internal string[] Destinations(ItemChange item)
    {
        string origin = item.Data.SourceId;
        if (!CanEdit(item) || item.ExpectedRevision == 0 ||
            Queue.Item(item.ItemId)?.Value.Link?.Base is { Recurring: true } repeat &&
                (!item.WholeSeries || !repeat.CanMoveSeries || !Deletable.Contains(origin))) return [origin];
        if (Local && item.Data.When != null) return WritableCalendars;
        var remote = Queue.Item(item.ItemId)?.Value.Link?.Base;
        bool managed = item.Data.Files.Any(f => f.Kind == EventFileKind.Managed) ||
            remote?.SeriesMaster?.Files.Any(f => f.Kind == EventFileKind.Managed) == true;
        return [origin, .. (MoveTargets.GetValueOrDefault(origin) ?? []).Where(to => !managed || !CrossAccount(origin, to))];
    }
    internal string[] WritableCalendars { get; init; } = [];
    internal string Provider => Local ? "离线演示" : TaskLists.Length > 0 ? "Outlook" : "iCloud";
    internal string Name(string id) => targets.TryGetValue(id, out var value) ? DisplayNames?.GetValueOrDefault(id) ?? value.Name :
        throw new ChangeRejected("TARGET_REQUIRED");
    internal bool Visible(string id) => targets.ContainsKey(id);

    internal EditorSession(DemoWorkspace workspace)
    {
        demo = workspace;
        Queue = workspace.Queue;
        TaskList = DemoWorkspace.TaskSource;
        Calendar = DemoWorkspace.Work;
        WritableCalendars = [Calendar, DemoWorkspace.Life];
        targets = new[] { Calendar, DemoWorkspace.Life, TaskList }.ToDictionary(id => id, id =>
            new SourceBinding(id, id == TaskList ? SourceKind.Outlook : SourceKind.ICloud, id, DemoWorkspace.SourceName(id)));
        active = () => true;
        changed = () => { };
    }

    internal EditorSession(ChangeQueue queue, IEnumerable<SourceBinding> sources, string? calendar,
        Func<bool> active, Action changed, Func<DeliveryAttempt, CancellationToken, Task<DeliveryReceipt>> send,
        Func<CancellationToken, Task> refresh, string? defaultTask = null)
    {
        Queue = queue;
        targets = sources.ToDictionary(t => t.Id);
        if (defaultTask != null && !TaskLists.Contains(defaultTask)) throw new ChangeRejected("TARGET_REQUIRED");
        TaskList = defaultTask;
        if (calendar != null && (!targets.TryGetValue(calendar, out var target) || target.Kind != SourceKind.ICloud))
            throw new ChangeRejected("TARGET_REQUIRED");
        Calendar = calendar;
        this.active = active;
        this.changed = changed;
        this.send = send;
        this.refresh = refresh;
    }

    internal ItemChange Edit(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var key) || Queue.Item(key) is not { Value.Deleted: false } item ||
            !Visible(item.Value.Data.SourceId)) throw new ChangeRejected("NOT_FOUND");
        return new(Guid.NewGuid(), key, item.Revision, item.Value.Data, Baseline: item.Value.Data);
    }

    internal Operation? Pending(Guid id) =>
        Queue.Outstanding.FirstOrDefault(o => o.Change.ItemId == id && Visible(o.Change.Data.SourceId));

    internal bool AwaitingCalendar(Guid id)
    {
        if (Queue.SeriesPending(id)) return true;
        if (Pending(id) is not { Change.Data.When: not null } pending) return false;
        return pending.State != DispatchState.Conflict || Queue.Item(id)?.Value.Link?.Observed == null;
    }

    internal ItemChange? RestoredCreation(Guid id) => !Local && Queue.Item(id) == null
        ? Queue.Drafts.SingleOrDefault(d => d.ItemId == id && d.RetryOf != null && Visible(d.Data.SourceId)) : null;

    internal bool CanReviewCalendar(Guid id) => CanReviewCalendar(Queue, Pending(id)) ||
        RestoredCreation(id) != null ||
        !Local && Queue.Drafts.FirstOrDefault(d => d.ItemId == id) is { Data.When: not null, Baseline: not null } draft &&
        Queue.Item(id) is { Value.Deleted: false, Value.Link.Missing: false } row &&
        row.Revision > draft.ExpectedRevision && Queue.Review(draft)?.Comparison.HasConflict == true;

    internal static bool CanReviewCalendar(ChangeQueue queue, Operation? pending) =>
        pending is { State: DispatchState.Conflict, Change: { ExpectedRevision: > 0, Data.When: not null } edit }
        && queue.Item(edit.ItemId)?.Value.Link is { Missing: false, Observed.CanEditHere: true }
        && !queue.Drafts.Any(d => d.ItemId == edit.ItemId);

    internal bool CanEdit(ItemChange edit)
    {
        if (!targets.TryGetValue(edit.Data.SourceId, out var source)) return false;
        if (Local) return true;
        if (!active() || !Queue.IsCurrent(source) || Pending(edit.ItemId) != null || Queue.SeriesPending(edit.ItemId)) return false;
        if (edit.ExpectedRevision == 0)
            return source.Kind == SourceKind.Outlook || WritableCalendars.Contains(source.Id);
        return Queue.Item(edit.ItemId) is
            { Value.Deleted: false, Value.Link: { Base.CanEditHere: true, Missing: false } } row &&
            row.Value.Data.SourceId == source.Id;
    }

    internal ItemChange QuickTarget(EditorRequest request)
    {
        if (!request.Direct || request.Id == null) throw new ChangeRejected("INVALID_INPUT");
        var edit = Edit(request.Id);
        if (edit.ExpectedRevision != request.Revision || !CanEdit(edit) ||
            Queue.Drafts.Any(d => d.ItemId == edit.ItemId) || Pending(edit.ItemId) != null)
            throw new ChangeRejected("CONFLICT");
        return edit with { StrictVersion = true };
    }

    private ItemChange? QuickChange(EditorRequest request)
    {
        var edit = QuickTarget(request);
        var data = edit.Data;
        if (request.Command == ItemCommand.Delete)
        {
            edit = edit with { Delete = true };
            if (!Local && !Deletable.Contains(data.SourceId)) throw new ChangeRejected("FORBIDDEN");
            return edit;
        }
        if (request.Command == ItemCommand.Move && request.Destination is { } target && target != data.SourceId
            && Destinations(edit).Contains(target))
            edit = edit with { MoveTo = target };
        else if (request.Command == ItemCommand.Duplicate && data.When is { } span &&
                 WritableCalendars.Contains(data.SourceId))
        {
            if (data.Options is { } options) data = data with { Options = (options with { Repeat = null }).Compact() };
            if (!Local && !span.AllDay)
                data = data with { When = new(span.Start.ToUniversalTime(), span.End.ToUniversalTime(), "UTC") };
            edit = new(Guid.NewGuid(), Guid.NewGuid(), 0, data);
        }
        else if (data.When == null)
        {
            data = request switch
            {
                { Completed: { } completed } => data with { Completed = completed },
                { Command: ItemCommand.Due, PickDate: false } => data with { DueDate = request.Due },
                { Command: ItemCommand.Priority, Priority: { } priority } => data with { Priority = priority },
                _ => throw new ChangeRejected("INVALID_INPUT")
            };
            if (data == edit.Data) return null;
            edit = edit with { Data = data };
        }
        else throw new ChangeRejected("TARGET_REQUIRED");
        return edit;
    }

    internal async Task<ItemChange?> PrepareQuickAsync(EditorRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var edit = QuickChange(request);
        if (Local || edit == null || request.Command != ItemCommand.Duplicate || edit.Data.Files.Count == 0) return edit;
        var source = QuickTarget(request);
        var copies = new List<EventFile>();
        try
        {
            foreach (var file in edit.Data.Files)
            {
                // A managed URL belongs only to the original. A link is a user
                // field, not an instruction to download an arbitrary remote URL.
                if (file.Kind == EventFileKind.Link) copies.Add(ICloud.ICloudClient.CopyEventLink(file));
                else
                {
                    var bytes = await GetEventFileAsync(source.ItemId, source.ExpectedRevision, file, ct);
                    copies.Add(EventFile.Upload(file.Name, bytes, file.MediaType));
                }
            }
        }
        catch (Exception error) when (error is not (OperationCanceledException or ChangeRejected))
        { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
        ct.ThrowIfCancellationRequested();
        if (QuickTarget(request).Data != source.Data) throw new ChangeRejected("CONFLICT");
        return edit with { Data = edit.Data.WithFiles(copies) };
    }

    internal async Task<Operation?> QuickAsync(EditorRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (await PrepareQuickAsync(request, ct) is not { } edit) return null;
        if (!Local && edit.Delete) return await DeleteVerifiedAsync(edit, ct);
        var op = Apply(edit, DateTimeOffset.UtcNow);
        return Local ? op : await DeliverAsync(op, ct);
    }

    internal Operation Stage(ItemChange edit, DateTimeOffset now)
    {
        if (Local || !edit.Delete && !edit.WholeSeries) return Apply(edit, now, desktop: !Local);
        if (!CanEdit(edit)) throw new ChangeRejected("FORBIDDEN");
        var source = targets[edit.Data.SourceId];
        DeliveryAttempt pending;
        if (edit.Delete)
        {
            if (!Deletable.Contains(source.Id)) throw new ChangeRejected("FORBIDDEN");
            pending = Queue.BeginDeletion(source, edit, now, desktop: true);
        }
        else
        {
            SourceBinding? destination = null;
            if (!WritableCalendars.Contains(source.Id) || edit.MoveTo is { } to &&
                (!Destinations(edit).Contains(to) || !WritableCalendars.Contains(to) || !targets.TryGetValue(to, out destination)))
                throw new ChangeRejected("FORBIDDEN");
            pending = Queue.BeginSeries(source, edit, now, destination, desktop: true);
        }
        changed();
        return pending.Operation;
    }

    internal Task<Operation> Schedule(Operation operation) => Local ? Task.FromResult(operation) :
        Desktop?.Start(this, operation) ?? (operation.Desktop ? DispatchAsync(operation, default) : DeliverAsync(operation, default));

    internal async Task<Operation> DispatchAsync(Operation operation, CancellationToken ct, DateTimeOffset? now = null)
    {
        ct.ThrowIfCancellationRequested();
        var edit = operation.Change;
        if (!operation.Desktop || !active() || send == null || !targets.TryGetValue(edit.Data.SourceId, out var source) ||
            !Queue.IsCurrent(source) || edit.Delete && !Deletable.Contains(source.Id) ||
            source.Kind == SourceKind.ICloud && !edit.Delete && edit.MoveTo == null && !WritableCalendars.Contains(source.Id))
            throw new ChangeRejected("FORBIDDEN");
        SourceBinding? destination = null;
        if (edit.MoveTo is { } to && (!targets.TryGetValue(to, out destination) || !Queue.IsCurrent(destination) ||
            !MoveTargets.TryGetValue(source.Id, out var allowed) || !allowed.Contains(to)))
            throw new ChangeRejected("TARGET_REQUIRED");
        var attempt = Queue.BeginDesktop(source, destination, edit.RequestId, now ?? DateTimeOffset.UtcNow);
        if (attempt == null)
        {
            Repaint();
            return Queue.Find(edit.RequestId) ?? throw new ChangeRejected("CONFLICT");
        }
        Operation result;
        if (edit.WholeSeries)
        {
            DeliveryReceipt receipt;
            try { receipt = await send(attempt, ct); }
            catch (Exception) { receipt = new(Delivery.Uncertain); }
            result = Queue.FinishSeries(attempt, receipt);
        }
        else result = await SendAsync(attempt, ct);
        if (result.State == DispatchState.Confirmed && (edit.WholeSeries || edit.Data.Options?.Repeat != null) &&
            active() && !ct.IsCancellationRequested)
            await RefreshAsync(ct, retainSnapshot: true);
        else if (edit.WholeSeries) Repaint();
        return result;
    }

    internal Operation Apply(ItemChange edit, DateTimeOffset now, bool desktop = false, bool automation = false)
    {
        if (!CanEdit(edit)) throw new ChangeRejected("FORBIDDEN");
        if (demo != null) return demo.Apply(edit, now);
        bool task = targets[edit.Data.SourceId].Kind == SourceKind.Outlook;
        if (edit.Delete || (edit.Data.When == null) != task)
            throw new ChangeRejected("FORBIDDEN");
        if (task)
        {
            if (edit.ExpectedRevision == 0 && edit.Data.Priority == null)
                edit = edit with { Data = edit.Data with { Priority = TaskPriority.Normal } };
            edit.Data.ValidateOutlook();
            if (edit.ExpectedRevision == 0 && edit.Data.Completed) throw new ChangeRejected("INVALID_INPUT");
        }
        if (edit.MoveTo is { } to)
        {
            if (!Destinations(edit).Contains(to)) throw new ChangeRejected("FORBIDDEN");
            var move = Queue.BeginMove(targets[edit.Data.SourceId], targets[to], edit, now, desktop, automation);
            changed();
            return move;
        }
        var op = Queue.Submit(edit, now, desktop: desktop);
        changed();
        return op;
    }

    internal void Undo(Guid id, DateTimeOffset now)
    {
        if (demo == null) throw new ChangeRejected("FORBIDDEN");
        demo.Undo(id, now);
    }

    internal async Task<Operation> DeliverAsync(Operation operation, CancellationToken ct)
    {
        if (send == null || !active() || ct.IsCancellationRequested ||
            !targets.TryGetValue(operation.Change.Data.SourceId, out var target))
            throw new ChangeRejected("FORBIDDEN");
        if (operation.Change.MoveTo is { } to)
        {
            if (!targets.TryGetValue(to, out var destination) || !Queue.IsCurrent(target) || !Queue.IsCurrent(destination) ||
                !MoveTargets.TryGetValue(target.Id, out var valid) || !valid.Contains(to) ||
                Queue.Find(operation.Change.RequestId) != operation || operation.State != DispatchState.Sending ||
                Queue.Item(operation.Change.ItemId) is not { Value.Link.Base: { } original } row ||
                row.Revision != operation.Change.ExpectedRevision) throw new ChangeRejected("CONFLICT");
            return await SendAsync(new(target, operation, original, destination), ct);
        }
        var attempt = Queue.BeginDelivery(target, operation.Change.RequestId, DateTimeOffset.UtcNow);
        if (attempt == null) return Queue.Find(operation.Change.RequestId) ?? throw new ChangeRejected("CONFLICT");
        return await SendAsync(attempt, ct);
    }

    internal async Task<Operation> ChangeSeriesAsync(ItemChange change, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (send == null || !CanEdit(change) || !change.WholeSeries)
            throw new ChangeRejected("FORBIDDEN");
        SourceBinding? destination = null;
        if (change.MoveTo is { } to && (!Destinations(change).Contains(to) || !WritableCalendars.Contains(to) ||
            !targets.TryGetValue(to, out destination) || !Queue.IsCurrent(destination)))
            throw new ChangeRejected("FORBIDDEN");
        var attempt = Queue.BeginSeries(targets[change.Data.SourceId], change, DateTimeOffset.UtcNow, destination);
        DeliveryReceipt result;
        try { result = await send(attempt, ct); }
        catch (Exception) { result = new(Delivery.Uncertain); }
        var final = Queue.FinishSeries(attempt, result);
        if (active()) changed();
        return final;
    }

    internal Task<Operation> DeleteVerifiedAsync(ItemChange change, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (send == null || !CanEdit(change)) throw new ChangeRejected("FORBIDDEN");
        return SendAsync(Queue.BeginDeletion(targets[change.Data.SourceId], change, DateTimeOffset.UtcNow), ct);
    }

    private async Task<Operation> SendAsync(DeliveryAttempt attempt, CancellationToken ct)
    {
        DeliveryReceipt result;
        try { result = await send!(attempt, ct); }
        catch (Exception) { result = new(Delivery.Uncertain); }
        var final = attempt.Destination == null ? Queue.FinishDelivery(attempt, result, DateTimeOffset.UtcNow) :
            Queue.FinishMove(attempt, result);
        if (active()) changed();
        return final;
    }

    internal ItemChange ReopenConflict(Operation op)
    {
        if (!active() || !targets.TryGetValue(op.Change.Data.SourceId, out var target))
            throw new ChangeRejected("FORBIDDEN");
        var draft = Queue.ReturnConflict(target, op.Change.RequestId);
        changed();
        return draft;
    }

    internal async Task RefreshAsync(CancellationToken ct, bool retainSnapshot = false)
    {
        if (refresh == null || !active()) throw new ChangeRejected("FORBIDDEN");
        if (!retainSnapshot) foreach (var source in targets.Values) Queue.Suspend(source);
        try { await refresh(ct); }
        catch (OperationCanceledException) when (retainSnapshot && ct.IsCancellationRequested) { throw; }
        catch
        {
            foreach (var source in targets.Values) Queue.Suspend(source);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        if (!active()) throw new ChangeRejected("FORBIDDEN");
        foreach (var op in Queue.Outstanding.Where(o => o.State == DispatchState.NeedsReview))
            if (targets.TryGetValue(op.Change.Data.SourceId, out var source))
                Queue.ConfirmObserved(source, op.Change.RequestId, DateTimeOffset.UtcNow);
        changed();
    }
}
