using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

public sealed record LocalApproval(string PreviewId, DateTimeOffset ExpiresAt, string Action, string SourceName,
    ItemChange Change, string[] Fields, bool Preauthorized = false);
public sealed record LocalActivity(string ShortId, DateTimeOffset? RequestedAt, string Provider, string Action, string State,
    Guid? UndoId = null);

// Only the desktop dispatcher can decide a request. The transports cannot supply a decision.
public sealed class AutomationRequests
{
    private sealed record Receipt(Guid RequestId, string PreviewId, string SourceId, string State,
        DateTimeOffset? RequestedAt = null, string? Action = null);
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
    public bool HasAutomaticApprovals => AutoApprove || AutoApproveDeletes;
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

    // Local desktop only. A previous version's receipt may have neither a time nor an action.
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
                    demo != null ? "demo" : Queue.Source(r.SourceId)?.Kind switch
                    {
                        SourceKind.Outlook => "outlook", SourceKind.ICloud => "icloud", _ => "account"
                    }, r.Action ?? "unknown", State(r, Queue.Find(r.RequestId)),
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
        foreach (var value in waiting.Values.Where(p => p.ExpiresAt <= now).ToArray())
            End(value.Change.RequestId, "expired");
    }

    private void End(Guid requestId, string state)
    {
        var receipt = receipts[requestId];
        var updated = receipt.Value with { State = state };
        Queue.Store.Commit(new StoreEdit(Section.Request, receipt.Id, receipt.Revision, updated));
        receipts[requestId] = new(receipt.Id, receipt.Revision + 1, updated);
        waiting.Remove(requestId);
    }

    private void CheckVersion(ItemChange change)
    {
        var item = Queue.Item(change.ItemId);
        if ((item?.Revision ?? 0) != change.ExpectedRevision || item?.Value.Deleted == true ||
            item?.Value.Data != change.Baseline)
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
        if (target == null || !scope.CanWrite(target.Id) || (target.Kind == SourceKind.ICloud) != (data.When != null)
            || change.Delete && (!scope.CanDelete(target.Id) || change.ExpectedRevision <= 0 ||
                Queue.Drafts.Any(d => d.ItemId == change.ItemId)))
            throw new ChangeRejected("FORBIDDEN");
        return target;
    }

    public bool CanModify(string id) =>
        Guid.TryParseExact(id, "N", out var key) && Queue.Item(key) is
            { Value.Deleted: false, Value.Link: { Missing: false, Base: { Editable: true, Recurring: false } } } row &&
        (row.Value.Data.When == null || !row.Value.Data.UnresolvedReminder && row.Value.Data.ReminderMinutes == null) &&
        scope?.CanWrite(row.Value.Data.SourceId) == true && Queue.Source(row.Value.Data.SourceId) is { } source &&
        Queue.IsCurrent(source) && !Queue.Outstanding.Any(o => o.Change.ItemId == key);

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

    // Only the local history window may cancel a deletion. Never expose an approval or undo tool.
    public bool UndoDeletion(Guid requestId)
    {
        if (!receipts.ContainsKey(requestId)) return false;
        if (demo != null)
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
        if (demo != null) { Decide(requestId, approved); return; }
        Expire();
        if (!WriteEnabled || !waiting.TryGetValue(requestId, out var approval) || !checking.Add(requestId)) return;
        try
        {
            if (!approved) { End(requestId, "rejected"); return; }
            void Check()
            {
                scope!.Reconcile();
                if (!waiting.ContainsKey(requestId)) throw new ChangeRejected("FORBIDDEN");
                if (clock() >= approval.ExpiresAt) throw new ChangeRejected("PREVIEW_EXPIRED");
                CheckVersion(approval.Change);
            }
            Check();
            if (approval.Change.Delete)
            {
                await WaitForUndoAsync(requestId);
                Check();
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
            CheckVersion(approval.Change);
            demo.Apply(approval.Change, clock());
            waiting.Remove(requestId);
        }
        catch (ChangeRejected) { End(requestId, "conflict"); }
    }

    internal object Call(string name, JsonElement args, bool paused)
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
            change = new(Guid.Empty, Guid.NewGuid(), 0, Patch(new(source, ""), args));
            fields = args.EnumerateObject().Where(p => p.Name != "sourceId").Select(p => p.Name).Order().ToArray();
        }
        else
        {
            var item = Edit(Text(args, "id")!);
            if ((item.Data.When != null) != calendar) throw new ChangeRejected("NOT_FOUND");
            if (Text(args, "ifVersion") != $"v{item.ExpectedRevision}") throw new ChangeRejected("CONFLICT");
            switch (name)
            {
                case "event_update" or "task_update":
                    var patch = args.GetProperty("patch");
                    change = item with { Data = Patch(item.Data, patch) };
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
            if (calendar)
            {
                if (fields.Contains("reminderMinutes") || fields.Contains("notes") && !scope.Notes ||
                    fields.Contains("location") && !scope.Locations) throw new ChangeRejected("FORBIDDEN");
                if (fields.Contains("notes") && change.Data.Notes is { } notes)
                {
                    if (notes.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                        throw new ChangeRejected("INVALID_INPUT");
                    change = change with { Data = change.Data with { Notes = notes.ReplaceLineEndings("\n") } };
                }
                var span = change.Data.When!;
                if (!span.AllDay)
                {
                    string zone = change.Baseline?.When is { AllDay: false } prior ? prior.Zone : "UTC";
                    var original = TimeZoneInfo.FindSystemTimeZoneById(zone);
                    // Validate the supplied offset before normalizing the instant to the resource's original zone.
                    change.Data.Validate();
                    if (span.Start.Ticks % TimeSpan.TicksPerSecond != 0 || span.End.Ticks % TimeSpan.TicksPerSecond != 0)
                        throw new ChangeRejected("INVALID_INPUT");
                    change = change with { Data = change.Data with { When = new EventSpan(
                        TimeZoneInfo.ConvertTime(span.Start, original), TimeZoneInfo.ConvertTime(span.End, original), zone) } };
                }
            }
            else
            {
                if (fields.Contains("notes") || change.Delete && (change.Data.DueDate != null || change.Data.RemindAt != null))
                    throw new ChangeRejected("FORBIDDEN");
                if (change.ExpectedRevision == 0)
                    change = change with { Data = change.Data with { Priority = TaskPriority.Normal } };
                change.Data.ValidateOutlook();
            }
        }
        change.Data.Validate();
        var approval = new LocalApproval("pv_" + Guid.NewGuid().ToString("N"), clock().AddMinutes(5), name,
            target, change, fields, Preauthorized: change.Delete ? AutoApproveDeletes : AutoApprove);
        previews.Add(approval.PreviewId, approval);
        var output = new Dictionary<string, object>
        {
            ["kind"] = "preview", ["previewId"] = approval.PreviewId, ["expiresAt"] = approval.ExpiresAt,
            ["sourceId"] = change.Data.SourceId, ["sourceName"] = approval.SourceName, ["action"] = name,
            ["approval"] = approval.Preauthorized ? "preauthorized" : "local",
            ["fields"] = fields, ["summary"] = Summary(approval)
        };
        if (change.ExpectedRevision > 0)
        {
            output["targetId"] = change.ItemId.ToString("N");
            output["ifVersion"] = $"v{change.ExpectedRevision}";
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
        var matches = scope.Granted.Where(s => (s.Kind == SourceKind.ICloud) == calendar &&
            scope.CanWrite(s.Id) && (explicitId == null ? s.IsDefault : s.Id == explicitId)).ToArray();
        return matches is [var target] ? target.Id : throw new ChangeRejected("TARGET_REQUIRED");
    }

    private static string Summary(LocalApproval approval)
    {
        var change = approval.Change;
        string action = approval.Action switch
        {
            "event_create" or "task_create" => "新增", "task_complete" => "完成", "task_reopen" => "恢复",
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
        return $"{action}「{change.Data.Title}」{schedule}";
    }

    private object Register(string previewId, Guid requestId)
    {
        if (receipts.TryGetValue(requestId, out var known))
        {
            if (scope != null && !scope.CanWrite(known.Value.SourceId)) throw new ChangeRejected("NOT_FOUND");
            return known.Value.PreviewId == previewId ? Status(requestId) :
                throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        }
        if (Queue.Find(requestId) != null) throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        if (receipts.Values.Any(r => r.Value.PreviewId == previewId)) throw new ChangeRejected("CONFLICT");
        if (!previews.TryGetValue(previewId, out var preview)) throw new ChangeRejected("PREVIEW_EXPIRED");
        if (waiting.Count >= 12) throw new ChangeRejected("BUSY");
        CheckVersion(preview.Change);
        var receipt = new Receipt(requestId, previewId, preview.Change.Data.SourceId, "awaitingApproval",
            clock(), preview.Action);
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

    private object Status(Guid requestId)
    {
        if (!receipts.TryGetValue(requestId, out var receipt)) throw new ChangeRejected("NOT_FOUND");
        if (scope != null && !scope.CanWrite(receipt.Value.SourceId)) throw new ChangeRejected("NOT_FOUND");
        var operation = Queue.Find(requestId);
        var result = State(receipt.Value, operation);
        if (operation != null)
        {
            var change = operation.Change;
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
                version = $"v{change.ExpectedRevision + (operation.State is DispatchState.Confirmed or DispatchState.Cancelled ? 2 : 1)}",
                detail = result switch
                {
                    "localSaved" => "已保存到本机演示区。",
                    "outlookSaved" => "已从 Outlook 读回，手机同步结果尚未确认。",
                    "icloudConfirmed" => "已从 iCloud 读回，手机显示仍需核对。",
                    "queued" => "已保存到本机，尚未确认远端提交。",
                    "checking" or "needsReview" => "结果待核对，请勿重新创建。",
                    "conflict" => "来源已改变，请在桌面核对。",
                    _ => "操作已终止，请在桌面核对。"
                } };
        }
        return new { kind = "change", requestId, state = result };
    }
}
