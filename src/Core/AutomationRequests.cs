using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

public sealed record LocalApproval(string PreviewId, DateTimeOffset ExpiresAt, string Action, string SourceName,
    ItemChange Change, string[] Fields, bool Preauthorized = false, CloudMutation? Cloud = null, ItemChange? CopyFrom = null,
    AppMutation? App = null);
public sealed record LocalActivity(string ShortId, DateTimeOffset? RequestedAt, string Provider, string Action, string State,
    Guid? UndoId = null);

// Only the desktop dispatcher can decide a request. The transports cannot supply a decision.
public sealed partial class AutomationRequests
{
    private sealed record Receipt(Guid RequestId, string PreviewId, string SourceId, string State,
        DateTimeOffset? RequestedAt = null, string? Action = null, SourceKind? Provider = null,
        string? Target = null, string? Version = null, string? CatalogAccount = null);
    private readonly DemoWorkspace? demo;
    private readonly AccountScope? scope;
    private readonly Func<AccessSource, ItemChange, Action, DateTimeOffset, Task>? deliver;
    private readonly HashSet<Guid> checking = [];
    private readonly Dictionary<Guid, (DateTimeOffset Until, CancellationTokenSource Stop)> undoWindow = [];
    private readonly Func<DateTimeOffset> clock;
    private readonly Dictionary<string, LocalApproval> previews = [];
    private readonly Dictionary<Guid, LocalApproval> waiting = [];
    private readonly Dictionary<Guid, Stored<Receipt>> receipts;
    private ChangeQueue Queue { get; }
    private bool enabled;
    private bool demoAutoApprove;
    private bool demoAutoApproveDeletes;
    private bool draining;
    public bool WriteEnabled => scope?.HasWrite ?? enabled;
    public bool AutoApprove => scope?.AutoApprove ?? demoAutoApprove;
    public bool AutoApproveDeletes => scope?.AutoApproveDeletes ?? demoAutoApproveDeletes;
    public bool HasAutomaticApprovals => AutoApprove || AutoApproveDeletes || scope?.App.Automatic == true;
    public bool HasActiveRequests => draining || waiting.Count != 0 || checking.Count != 0 || undoWindow.Count != 0;
    public long Generation { get; private set; }
    public event Action? ApprovalRequested;
    public event Action? PreauthorizedRequested;
    public event Action? UndoWindowChanged;
    public IReadOnlyList<LocalApproval> Pending
    {
        get
        {
            Expire();
            return waiting.Values.Where(p => !p.Preauthorized && !checking.Contains(p.Change.RequestId)).ToArray();
        }
    }

    // The desktop can see all providers. A previous version's receipt may have neither a time nor an action.
    public IReadOnlyList<LocalActivity> Recent
    {
        get
        {
            Expire();
            var undoable = undoWindow.Keys.Where(waiting.ContainsKey)
                .Concat(Queue.Undoable(clock()).Select(o => o.Change.RequestId)).ToHashSet();
            return receipts.Values.Select(r => r.Value).OrderByDescending(r => undoable.Contains(r.RequestId))
                .ThenByDescending(r => r.RequestedAt).Take(20)
                .Select(r => new LocalActivity(r.RequestId.ToString("N")[..8], r.RequestedAt,
                    Provider(r), r.Action ?? "unknown", State(r, Queue.Find(r.RequestId)),
                    undoable.Contains(r.RequestId) ? r.RequestId : null)).ToArray();
        }
    }

    public AutomationRequests(DemoWorkspace demo, Func<DateTimeOffset>? clock = null) : this(demo.Queue, clock)
        => this.demo = demo;

    public AutomationRequests(ChangeQueue queue, AccountScope scope,
        Func<AccessSource, ItemChange, Action, DateTimeOffset, Task> deliver)
        : this(queue, null)
    {
        this.scope = scope;
        this.deliver = deliver;
        scope.PermissionsChanged += CancelPending;
    }

    private AutomationRequests(ChangeQueue queue, Func<DateTimeOffset>? clock)
    {
        Queue = queue;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        receipts = Queue.Store.List<Receipt>(Section.Request).ToDictionary(r => r.Value.RequestId);
    }

    public void SetWriteEnabled(bool enabled, bool autoApprove = false, bool autoApproveDeletes = false)
    {
        if (scope != null) throw new InvalidOperationException("Use the local scope window");
        autoApprove &= enabled;
        autoApproveDeletes &= enabled;
        if (WriteEnabled == enabled && demoAutoApprove == autoApprove && demoAutoApproveDeletes == autoApproveDeletes) return;
        this.enabled = enabled;
        demoAutoApprove = autoApprove;
        demoAutoApproveDeletes = autoApproveDeletes;
        CancelPending();
    }

    private void CancelPending()
    {
        Generation++;
        previews.Clear();
        // A receipt without a live local approval or a committed operation is cancelled, including after restart.
        waiting.Clear();
        foreach (var entry in undoWindow.Values.ToArray()) entry.Stop.Cancel();
    }

    private void Expire()
    {
        var now = clock();
        foreach (var item in previews.Values.Where(p => p.ExpiresAt <= now).ToArray()) previews.Remove(item.PreviewId);
        foreach (var value in waiting.Values.Where(p => p.ExpiresAt <= now && !checking.Contains(p.Change.RequestId)).ToArray())
            End(value.Change.RequestId, "expired");
    }

    private void End(Guid requestId, string state, CloudConfirmation? confirmed = null, bool final = true)
    {
        var receipt = receipts[requestId];
        var updated = receipt.Value with { State = state, Target = confirmed?.Id, Version = confirmed?.Version };
        Queue.Store.Commit(new StoreEdit(Section.Request, receipt.Id, receipt.Revision, updated));
        receipts[requestId] = new(receipt.Id, receipt.Revision + 1, updated);
        if (final) waiting.Remove(requestId);
    }

    private SourceKind? CheckApproval(LocalApproval approval)
    {
        var change = approval.Change;
        if (approval.App != null)
        {
            if (demo != null)
            {
                if (!WriteEnabled || approval.Action != "demo_note_change" || change.Data.SourceId != "demo_notes")
                    throw new ChangeRejected("FORBIDDEN");
            }
            else if (scope == null || AppAccess.Area(approval.Action) != change.Data.SourceId ||
                !scope.App.Supports(approval.Action)) throw new ChangeRejected("FORBIDDEN");
            approval.App.Validate();
            return null;
        }
        if (approval.Cloud == null)
        {
            if (approval.CopyFrom is { } original) CheckVersion(original);
            CheckVersion(change);
            return null;
        }
        var kind = approval.Action.StartsWith("note_", StringComparison.Ordinal) ? SourceKind.Notes : SourceKind.Reminders;
        var id = change.Data.SourceId;
        if (scope == null || !scope.Allows(kind, id) || !scope.CanWrite(id) ||
            change.Delete && !scope.CanDelete(id)) throw new ChangeRejected("FORBIDDEN");
        return kind;
    }

    private void CheckVersion(ItemChange change)
    {
        if (change.RetryOf is { } failed && RetryCreation(change, failed) != change)
            throw new ChangeRejected("CONFLICT");
        var item = Queue.Item(change.ItemId);
        if ((item?.Revision ?? 0) != change.ExpectedRevision || item?.Value.Deleted == true ||
            (change.WholeSeries ? item?.Value.Link?.Base.SeriesMaster ?? item?.Value.Data : item?.Value.Data) != change.Baseline)
            throw new ChangeRejected("CONFLICT");
        if (scope != null)
        {
            VerifyScope(change);
            if (change.ExpectedRevision > 0 && !CanModify(change.ItemId.ToString("N")))
                throw new ChangeRejected("CONFLICT");
        }
    }

    private AccessSource VerifyScope(ItemChange change)
    {
        var data = change.Data;
        var target = scope!.Granted.SingleOrDefault(row => row.Id == data.SourceId);
        if (target == null || !scope.CanWrite(target.Id) || target.Kind != (data.When != null ? SourceKind.ICloud : SourceKind.Outlook)
            || change.Delete && (!scope.CanDelete(target.Id) || change.ExpectedRevision <= 0 ||
                Queue.Drafts.Any(d => d.ItemId == change.ItemId)))
            throw new ChangeRejected("FORBIDDEN");
        if (change.MoveTo != null)
        {
            Destination(change);
            return target with { DestinationId = change.MoveTo };
        }
        return target;
    }

    public bool CanModify(string id) =>
        Guid.TryParseExact(id, "N", out var key) && Queue.Item(key) is
            { Value.Deleted: false, Value.Link: { Missing: false, Observed: null, Base.CanEditHere: true } } row &&
        (row.Value.Data.When == null || !row.Value.Data.UnresolvedReminder || row.Value.Data.Options?.First != null) &&
        scope?.CanWrite(row.Value.Data.SourceId) == true && Queue.Source(row.Value.Data.SourceId) is { } source &&
        Queue.IsCurrent(source) && !Queue.Outstanding.Any(o => o.Change.ItemId == key) &&
        !Queue.SeriesPending(key) && !Queue.Drafts.Any(d => d.ItemId == key);

    // Run only on the desktop dispatcher. A second request may arrive while the first is reading its source.
    // A changed grant invalidates waiting entries, and a restart never queues them again.
    public async Task DrainPreauthorizedAsync()
    {
        if (draining) return;
        draining = true;
        try
        {
            while (HasAutomaticApprovals && waiting.Values.FirstOrDefault(p => p.Preauthorized &&
                       !checking.Contains(p.Change.RequestId)) is { } next)
                await DecideAsync(next.Change.RequestId, true);
        }
        finally { draining = false; }
    }

    // The history window calls this directly. Automation also checks the current receipt scope.
    public bool UndoDeletion(Guid requestId)
    {
        if (!receipts.ContainsKey(requestId)) return false;
        if (demo != null && !undoWindow.ContainsKey(requestId))
        {
            try { demo.Undo(requestId, clock()); return true; }
            catch (ChangeRejected) { return false; }
        }
        if (!undoWindow.TryGetValue(requestId, out var entry) || clock() >= entry.Until ||
            !waiting.ContainsKey(requestId)) return false;
        End(requestId, "cancelled");
        entry.Stop.Cancel();
        return true;
    }

    private async Task WaitForUndoAsync(Guid requestId)
    {
        using var stop = new CancellationTokenSource();
        var duration = TimeSpan.FromSeconds(10);
        undoWindow.Add(requestId, (clock() + duration, stop));
        try
        {
            UndoWindowChanged?.Invoke();
            await Task.Delay(duration, stop.Token);
        }
        finally
        {
            undoWindow.Remove(requestId);
            UndoWindowChanged?.Invoke();
        }
    }

    // No premature local mutation. The callback first pulls the specific source, then invokes check on the
    // desktop dispatcher immediately before using the same queue as the interactive editor.
    public async Task DecideAsync(Guid requestId, bool approved)
    {
        if (demo != null && waiting.GetValueOrDefault(requestId)?.App == null) { Decide(requestId, approved); return; }
        Expire();
        if (!WriteEnabled || !waiting.TryGetValue(requestId, out var approval) || !checking.Add(requestId)) return;
        try
        {
            if (!approved) { End(requestId, "rejected"); return; }
            void Check()
            {
                scope?.Reconcile();
                if (!waiting.ContainsKey(requestId)) throw new ChangeRejected("FORBIDDEN");
                if (clock() >= approval.ExpiresAt) throw new ChangeRejected("PREVIEW_EXPIRED");
                CheckApproval(approval);
            }
            Check();
            if (approval.Change.Delete)
            {
                await WaitForUndoAsync(requestId);
                Check();
            }
            if (approval.Cloud != null || approval.App != null)
            {
                // Record uncertain delivery before crossing the network. An interrupted request
                // can be inspected after restart but must never be submitted a second time.
                var remaining = approval.ExpiresAt - clock();
                if (remaining <= TimeSpan.Zero) throw new ChangeRejected("PREVIEW_EXPIRED");
                using var stop = new CancellationTokenSource(remaining);
                if (scope != null) scope.PermissionsChanged += stop.Cancel;
                try
                {
                    End(requestId, "needsReview", final: false);
                    if (approval.App != null)
                    {
                        var result = await approval.App.Apply(stop.Token);
                        End(requestId, approval.App.Requested ? "requested" : "localSaved", result);
                    }
                    else
                    {
                        var result = await approval.Cloud!.Submit(stop.Token);
                        End(requestId, approval.Change.Delete ? "icloudDeleted" : "icloudConfirmed", result);
                    }
                }
                finally { if (scope != null) scope.PermissionsChanged -= stop.Cancel; }
                return;
            }
            await deliver!(VerifyScope(approval.Change), approval.Change, Check, approval.ExpiresAt);
            if (Queue.Find(requestId) != null) waiting.Remove(requestId);
            else if (waiting.ContainsKey(requestId)) End(requestId, "failed");
        }
        catch (Exception error)
        {
            if (Queue.Find(requestId) != null) waiting.Remove(requestId);
            else if (waiting.ContainsKey(requestId))
                End(requestId, error switch
                {
                    ChangeRejected { Code: "PREVIEW_EXPIRED" } => "expired",
                    ChangeRejected { Code: "CONFLICT" or "TARGET_REQUIRED" } => "conflict",
                    ChangeRejected { Code: "NEEDS_REVIEW" } => "needsReview",
                    _ when (approval.Cloud != null || approval.App != null) && error is not ChangeRejected => "needsReview",
                    OperationCanceledException or ChangeRejected { Code: "FORBIDDEN" } => "cancelled",
                    _ => "failed"
                });
        }
        finally { checking.Remove(requestId); }
    }

    public void Decide(Guid requestId, bool approved)
    {
        if (demo == null) throw new InvalidOperationException("Account approvals require a fresh read");
        Expire();
        if (!WriteEnabled || !waiting.TryGetValue(requestId, out var approval)) return;
        if (!approved) { End(requestId, "rejected"); return; }
        try
        {
            CheckApproval(approval);
            if (approval.App != null) throw new InvalidOperationException("Local documents use asynchronous approvals");
            demo.Apply(approval.Change, clock());
            waiting.Remove(requestId);
        }
        catch (ChangeRejected) { End(requestId, "conflict"); }
    }

    internal object Call(string name, JsonElement args, bool paused, AutomationFiles? files = null)
    {
        if (!WriteEnabled) throw new ChangeRejected("READ_ONLY");
        Expire();
        if (name == "sync_refresh")
        {
            if (Text(args, "sourceId") is not (null or DemoWorkspace.Work or DemoWorkspace.Life or DemoWorkspace.TaskSource))
                throw new ChangeRejected("NOT_FOUND");
            if (!paused) demo!.Refresh();
            return new { kind = "refresh", state = paused ? "paused" : "requested" };
        }
        if (name == "change_status") return Status(args.GetProperty("requestId").GetGuid());
        if (paused) throw new ChangeRejected("BUSY");
        if (name == "change_apply")
            return Register(Text(args, "previewId")!, args.GetProperty("requestId").GetGuid());
        if (previews.Count >= 64) throw new ChangeRejected("BUSY");
        bool calendar = name.StartsWith("event_", StringComparison.Ordinal);
        ItemChange change;
        string[] fields;
        if (name is "event_create" or "task_create")
        {
            var source = ResolveSource(Text(args, "sourceId"), calendar);
            change = new(Guid.Empty, Guid.NewGuid(), 0, Patch(new(source, ""), args, files));
            fields = args.EnumerateObject().Where(p => p.Name != "sourceId").Select(p => p.Name).Order().ToArray();
        }
        else
        {
            var item = Edit(Text(args, "id")!);
            if ((item.Data.When != null) != calendar) throw new ChangeRejected("NOT_FOUND");
            if (Text(args, "ifVersion") != $"v{item.ExpectedRevision}") throw new ChangeRejected("CONFLICT");
            if (calendar) item = EventTarget(item, name, args);
            switch (name)
            {
                case "event_move" or "task_move":
                    change = item with { MoveTo = Text(args, "destinationId") };
                    fields = ["destinationId"];
                    break;
                case "event_update" or "task_update":
                    var patch = args.GetProperty("patch");
                    change = item with { Data = Patch(item.Data, patch, files) };
                    fields = patch.EnumerateObject().Select(p => p.Name).Order().ToArray();
                    break;
                case "task_complete" or "task_reopen":
                    change = item with { Data = item.Data with { Completed = name == "task_complete" } };
                    fields = ["completed"];
                    break;
                case "task_delete" or "event_delete":
                    change = item with { Delete = true };
                    fields = ["delete"];
                    break;
                default: throw new ChangeRejected("INVALID_INPUT");
            }
            if (item == change) throw new ChangeRejected("CONFLICT");
        }
        string target;
        if (scope == null) target = DemoWorkspace.SourceName(change.Data.SourceId);
        else
        {
            var grant = VerifyScope(change);
            target = grant.DisplayName;
            change = change with { StrictVersion = true };
            if (!calendar)
            {
                if (fields.Contains("notes")) throw new ChangeRejected("FORBIDDEN");
                if (fields.Contains("location") || fields.Contains("priority") && change.Data.Priority == null)
                    throw new ChangeRejected("INVALID_INPUT");
                if (change.ExpectedRevision == 0 && change.Data.Priority == null)
                    change = change with { Data = change.Data with { Priority = TaskPriority.Normal } };
                change.Data.ValidateOutlook();
            }
        }
        if (calendar) change = NormalizeEvent(change, fields);
        if (name == "event_create" && args.TryGetProperty("retryOf", out var prior))
        {
            if (!args.TryGetProperty("sourceId", out _)) throw new ChangeRejected("TARGET_REQUIRED");
            change = RetryCreation(change, prior.GetGuid());
        }
        if (change.MoveTo != null)
        {
            var destination = Destination(change);
            target = target.Length + destination.Length <= 252 ? $"{target} → {destination}" : destination;
        }
        change.Data.Validate();
        return Preview(name, target, change, fields);
    }

    internal object PreviewCloud(string name, AccessSource source, CloudMutation mutation)
    {
        Expire();
        if (previews.Count >= 64) throw new ChangeRejected("BUSY");
        if (scope == null || !scope.Allows(source.Kind, source.Id) || source.Id != mutation.Change.Data.SourceId ||
            !scope.CanWrite(source.Id) || mutation.Change.Delete && !scope.CanDelete(source.Id) ||
            source.Kind != (name.StartsWith("note_", StringComparison.Ordinal) ? SourceKind.Notes : SourceKind.Reminders) ||
            mutation.Change.Delete != name.EndsWith("_delete", StringComparison.Ordinal) ||
            (mutation.Version == null) != (name.EndsWith("_create", StringComparison.Ordinal) && name != "reminder_section_create"))
            throw new ChangeRejected("FORBIDDEN");
        return Preview(name, mutation.TargetLabel ?? source.DisplayName, mutation.Change, mutation.Fields, mutation);
    }

    private object Preview(string name, string target, ItemChange change, string[] fields, CloudMutation? cloud = null,
        ItemChange? copyFrom = null, AppMutation? app = null)
    {
        static long Size(ItemChange item, CloudMutation? action) => (action?.StagedBytes ?? 0) +
            item.Data.Files.Where(f => f.Kind == EventFileKind.Upload).Sum(f => f.Size ?? 0);
        if (Size(change, cloud) + (app?.StagedBytes ?? 0) +
            previews.Values.Concat(waiting.Values).Sum(item => Size(item.Change, item.Cloud) + (item.App?.StagedBytes ?? 0)) >
            (demo == null ? 48 : 64) * 1024 * 1024) throw new ChangeRejected("BUSY");
        var approval = new LocalApproval("pv_" + Guid.NewGuid().ToString("N"), clock().AddMinutes(5), name,
            target, change, fields, Preauthorized: app != null
                ? (demo != null ? app.Delete ? AutoApproveDeletes : AutoApprove : scope!.App.Automatic && !app.Delete) && !app.Manual
                : change.Delete ? AutoApproveDeletes : AutoApprove && (change.MoveTo == null || scope == null || AutoApproveDeletes),
            Cloud: cloud, CopyFrom: copyFrom, App: app);
        previews.Add(approval.PreviewId, approval);
        var output = new Dictionary<string, object>
        {
            ["kind"] = "preview", ["previewId"] = approval.PreviewId, ["expiresAt"] = approval.ExpiresAt,
            ["sourceId"] = change.Data.SourceId, ["sourceName"] = approval.SourceName, ["action"] = name,
            ["approval"] = approval.Preauthorized ? "preauthorized" : "local",
            ["fields"] = fields, ["summary"] = Summary(approval)
        };
        var original = copyFrom ?? change;
        if (change.WholeSeries) output["scope"] = "series";
        else if (original.Data.When != null && Queue.Item(original.ItemId)?.Value.Link?.Base.Recurring == true)
            output["scope"] = "occurrence";
        if (original.ExpectedRevision > 0)
        {
            output["targetId"] = original.ItemId.ToString("N");
            output["ifVersion"] = cloud?.Version ?? $"v{original.ExpectedRevision}";
            output["requiresCurrentVersion"] = true;
        }
        return output;
    }

    private ItemChange Edit(string id)
    {
        if (demo != null) return demo.Edit(id);
        if (!CanModify(id)) throw new ChangeRejected("NOT_FOUND");
        var row = Queue.Item(Guid.ParseExact(id, "N"))!;
        return new(Guid.Empty, row.Id, row.Revision, row.Value.Data, Baseline: row.Value.Data);
    }

    private string ResolveSource(string? explicitId, bool calendar)
    {
        if (scope == null)
        {
            var id = explicitId ?? (calendar ? DemoWorkspace.Work : DemoWorkspace.TaskSource);
            if (calendar ? id is not (DemoWorkspace.Work or DemoWorkspace.Life) : id != DemoWorkspace.TaskSource)
                throw new ChangeRejected("TARGET_REQUIRED");
            return id;
        }
        // Resolve once for the preview. An explicit ID never falls back to a different source.
        var matches = scope.Granted.Where(s => s.Kind == (calendar ? SourceKind.ICloud : SourceKind.Outlook) &&
            scope.CanWrite(s.Id) && (explicitId == null ? s.IsDefault : s.Id == explicitId)).ToArray();
        return matches is [var target] ? target.Id : throw new ChangeRejected("TARGET_REQUIRED");
    }

    private static string Summary(LocalApproval approval)
    {
        var change = approval.Change;
        if (approval.App != null) return approval.App.Summary;
        string action = approval.Action switch
        {
            "event_create" when change.RetryOf != null => "重新提交新建日程",
            "note_create" or "event_create" or "task_create" => "新增", "task_complete" => "完成", "task_reopen" => "恢复",
            "note_delete" => "移入最近删除", "note_move" => "移动", "note_restore" => "恢复",
            "note_folder_create" => "新建文件夹", "task_section" => "更改分区", "task_move" => "移动",
            "reminder_list_create" => "新建清单", "reminder_list_update" => "重命名清单",
            "reminder_list_delete" => "删除清单", "reminder_section_create" => "新建分区",
            "event_move" => "移动", "event_duplicate" => "复制",
            "task_delete" or "event_delete" => "删除", _ => "更新"
        };
        string schedule = change.Data.When is { } span
            ? span.AllDay ? $"  {span.Start:yyyy/M/d} 至 {span.End.AddDays(-1):yyyy/M/d} 全天"
                : span.IsPoint ? $"  {span.Start:yyyy/M/d HH:mm:ss zzz}"
                : $"  {span.Start:yyyy/M/d HH:mm:ss zzz} 至 {span.End:yyyy/M/d HH:mm:ss zzz}"
            : change.Data.DueDate is { } due ? $"  {due:yyyy/M/d} 截止" : "";
        if (change.Data.RemindAt is { } alarm) schedule += $"  {alarm:yyyy/M/d HH:mm:ss zzz} 提醒";
        else if (change.Baseline?.RemindAt != null) schedule += "  取消提醒";
        if (change.Data.DueDate == null && change.Baseline?.DueDate != null) schedule += "  清除截止日";
        if (change.WholeSeries) schedule += "  整个系列";
        if (change.MoveTo != null) schedule += $"  {approval.SourceName}";
        if (change.Data.When != null)
        {
            if (approval.Fields.Any(f => f is "alarms" or "reminderMinutes"))
                schedule += change.Data.Alarms() is { Length: > 0 } alarms ? $"  提前 {string.Join("、", alarms)} 分钟提醒" : "  清除提醒";
            if (approval.Fields.Contains("repeat")) schedule += "  设置重复";
            if (approval.Fields.Contains("travelMinutes")) schedule += change.Data.Options?.TravelMinutes is int travel
                ? $"  行程 {travel} 分钟" : "  清除行程时间";
            if (approval.Fields.Contains("url")) schedule += change.Data.Options?.Url == null ? "  清除网址" : "  更新网址";
        }
        if (approval.Cloud?.Details is { Length: > 0 } detail)
            schedule += "  " + (detail.Length <= 240 ? detail : detail[..(char.IsHighSurrogate(detail[239]) ? 239 : 240)] + "…");
        if (approval.Cloud == null && approval.Fields.Contains("attachments"))
            schedule += $"  附件 {change.Baseline?.Files.Count ?? 0} → {change.Data.Files.Count}";
        return $"{action}「{change.Data.Title}」{schedule}";
    }

    private object Register(string previewId, Guid requestId)
    {
        if (receipts.TryGetValue(requestId, out var known))
        {
            if (!CanReadReceipt(known.Value)) throw new ChangeRejected("NOT_FOUND");
            return known.Value.PreviewId == previewId ? Status(requestId) :
                throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        }
        if (Queue.Find(requestId) != null) throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        if (receipts.Values.Any(r => r.Value.PreviewId == previewId)) throw new ChangeRejected("CONFLICT");
        if (!previews.TryGetValue(previewId, out var preview)) throw new ChangeRejected("PREVIEW_EXPIRED");
        if (waiting.Count >= 12) throw new ChangeRejected("BUSY");
        var provider = CheckApproval(preview);
        var receipt = new Receipt(requestId, previewId, preview.Change.Data.SourceId, "awaitingApproval",
            clock(), preview.Action, provider, CatalogAccount: preview.Action == "reminder_list_delete"
                ? scope!.Granted.Single(s => s.Id == preview.Change.Data.SourceId).AccountId : null);
        var key = Guid.NewGuid();
        Queue.Store.Commit(new StoreEdit(Section.Request, key, 0, receipt));
        receipts.Add(requestId, new(key, 1, receipt));
        waiting.Add(requestId, preview with { Change = preview.Change with { RequestId = requestId } });
        previews.Remove(previewId);
        if (preview.Preauthorized) PreauthorizedRequested?.Invoke();
        else ApprovalRequested?.Invoke();
        return Status(requestId);
    }

    private string State(Receipt receipt, Operation? operation)
    {
        if (operation != null)
            return operation.State switch
            {
                DispatchState.Cancelled => "cancelled", DispatchState.Conflict => "conflict",
                DispatchState.Queued => "queued", DispatchState.Sending => "checking",
                DispatchState.NeedsReview => "needsReview", DispatchState.LocalOnly => "localSaved",
                DispatchState.Confirmed when operation.Change.Delete =>
                    operation.Change.Data.When == null ? "outlookDeleted" : "icloudDeleted",
                DispatchState.Confirmed => operation.Change.Data.When == null ? "outlookSaved" : "icloudConfirmed",
                _ => "failed"
            };
        if (undoWindow.ContainsKey(receipt.RequestId) && waiting.ContainsKey(receipt.RequestId)) return "queued";
        if (checking.Contains(receipt.RequestId) && waiting.ContainsKey(receipt.RequestId)) return "checking";
        if (receipt.State != "awaitingApproval") return receipt.State;
        if (!waiting.TryGetValue(receipt.RequestId, out var approval)) return "cancelled";
        return approval.Preauthorized ? "checking" : "awaitingApproval";
    }

    // After a confirmed list deletion the old list no longer exists. Keep its receipt
    // queryable only while the same account still grants deletion on a remaining list.
    private bool CanReadReceipt(Receipt receipt) => scope == null || scope.CanWrite(receipt.SourceId) ||
        AppAccess.Area(receipt.Action ?? "") == receipt.SourceId && scope.App.Allows(receipt.SourceId) ||
        receipt is { Action: "reminder_list_delete", CatalogAccount: { } account, State: "icloudDeleted" } &&
        scope.Granted.Any(s => s.Kind == SourceKind.Reminders && s.AccountId == account && scope.CanDelete(s.Id));

    private object Status(Guid requestId)
    {
        if (!receipts.TryGetValue(requestId, out var receipt)) throw new ChangeRejected("NOT_FOUND");
        if (!CanReadReceipt(receipt.Value)) throw new ChangeRejected("NOT_FOUND");
        var operation = Queue.Find(requestId);
        var result = State(receipt.Value, operation);
        if (receipt.Value is { Target: { } id } saved && (saved.Provider is SourceKind.Notes or SourceKind.Reminders ||
            AppAccess.Area(saved.Action ?? "") != null || demo != null && saved.Action == "demo_note_change"))
        {
            if (saved.Version == null) return new { kind = "change", requestId, state = result, id };
            return new { kind = "change", requestId, state = result, id, version = saved.Version };
        }
        if (operation != null)
        {
            var change = operation.Change;
            if (change is { ExpectedRevision: 0, Data.When: not null } && result is "failed" or "conflict")
                return new { kind = "change", requestId, state = result, id = change.ItemId.ToString("N"),
                    detail = (result == "failed" ? "新建未成功，已将内容恢复为本机草稿。" :
                        "新建未确认，应用会核对原日历，请勿重复提交。") +
                        (operation.RefusalStatus is int status ? $"（HTTP {status}）" : "") };
            if (change.WholeSeries && scope != null)
                return new { kind = "change", requestId, state = result, id = change.ItemId.ToString("N"),
                    detail = result == "icloudConfirmed" ? "已核对系列原件，请重新查询更新后的日期和版本。" : "请核对系列原件，勿重复提交。" };
            if (change.Delete && scope != null)
                return new { kind = "change", requestId, state = result, id = change.ItemId.ToString("N"),
                    detail = result switch
                    {
                        "outlookDeleted" => "已核对原 Outlook 清单中的待办已删除。",
                        "icloudDeleted" => "已核对原 iCloud 日历中的日程已删除。",
                        "checking" or "needsReview" => "删除结果待核对，请勿重复提交。",
                        _ => "删除未完成，请重新读取原来源。"
                    } };
            return new { kind = "change", requestId, state = result, id = change.ItemId.ToString("N"),
                version = $"v{operation.ConfirmedRevision ?? change.ExpectedRevision + (change.MoveTo == null && operation.State is DispatchState.Confirmed or DispatchState.Cancelled ? 2 : 1)}",
                detail = result switch
                {
                    "localSaved" => "已保存到本机演示区。",
                    "outlookSaved" => "已从 Outlook 读回，手机同步结果尚未确认。",
                    "icloudConfirmed" => "已从 iCloud 读回，手机显示仍需核对。",
                    "queued" => "已保存到本机，尚未确认远端提交。",
                    "needsReview" when change.Data.When != null => "应用会自动核对日程，请勿重复提交。",
                    "checking" or "needsReview" => "结果待核对，请勿重新创建。",
                    "conflict" => "来源已改变，请在桌面核对。",
                    _ => "操作已终止，请在桌面核对。"
                } };
        }
        return new { kind = "change", requestId, state = result };
    }
}
