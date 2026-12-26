using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

public sealed record LocalApproval(string PreviewId, DateTimeOffset ExpiresAt, string Action, string SourceName,
    ItemChange Change, string[] Fields);

// Only the desktop dispatcher can decide a request. The transports cannot supply a decision.
public sealed class AutomationRequests
{
    private sealed record Receipt(Guid RequestId, string PreviewId, string SourceId, string State);
    private readonly DemoWorkspace demo;
    private readonly Func<DateTimeOffset> clock;
    private readonly Dictionary<string, LocalApproval> previews = [];
    private readonly Dictionary<Guid, LocalApproval> waiting = [];
    private readonly Dictionary<Guid, Stored<Receipt>> receipts;
    private ChangeQueue Queue => demo.Queue;
    public bool WriteEnabled { get; private set; }
    public long Generation { get; private set; }
    public event Action? ApprovalRequested;
    public IReadOnlyList<LocalApproval> Pending
    {
        get { Expire(); return waiting.Values.ToArray(); }
    }

    public AutomationRequests(DemoWorkspace demo, Func<DateTimeOffset>? clock = null)
    {
        this.demo = demo;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        receipts = Queue.Store.List<Receipt>(Section.Request).ToDictionary(r => r.Value.RequestId);
    }

    public void SetWriteEnabled(bool enabled)
    {
        if (WriteEnabled == enabled) return;
        WriteEnabled = enabled;
        Generation++;
        previews.Clear();
        // A receipt without a live local approval or a committed operation is cancelled, including after restart.
        waiting.Clear();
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
    }

    public void Decide(Guid requestId, bool approved)
    {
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
            if (!paused) demo.Refresh();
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
            var source = Text(args, "sourceId") ?? (calendar ? DemoWorkspace.Work : DemoWorkspace.TaskSource);
            if (calendar ? source is not (DemoWorkspace.Work or DemoWorkspace.Life) : source != DemoWorkspace.TaskSource)
                throw new ChangeRejected("TARGET_REQUIRED");
            change = new(Guid.Empty, Guid.NewGuid(), 0, Patch(new(source, ""), args));
            fields = args.EnumerateObject().Where(p => p.Name != "sourceId").Select(p => p.Name).Order().ToArray();
        }
        else
        {
            var item = demo.Edit(Text(args, "id")!);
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
        change.Data.Validate();
        var approval = new LocalApproval("pv_" + Guid.NewGuid().ToString("N"), clock().AddMinutes(5), name,
            DemoWorkspace.SourceName(change.Data.SourceId), change, fields);
        previews.Add(approval.PreviewId, approval);
        var output = new Dictionary<string, object>
        {
            ["kind"] = "preview", ["previewId"] = approval.PreviewId, ["expiresAt"] = approval.ExpiresAt,
            ["sourceId"] = change.Data.SourceId, ["sourceName"] = approval.SourceName, ["action"] = name,
            ["approval"] = "local", ["fields"] = fields, ["summary"] = Summary(approval)
        };
        if (change.ExpectedRevision > 0)
        {
            output["targetId"] = change.ItemId.ToString("N");
            output["ifVersion"] = $"v{change.ExpectedRevision}";
        }
        return output;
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
                : $"  {span.Start:yyyy/M/d HH:mm:ss zzz} 至 {span.End:yyyy/M/d HH:mm:ss zzz}"
            : change.Data.DueDate is { } due ? $"  {due:yyyy/M/d} 截止" : "";
        return $"{action}「{change.Data.Title}」{schedule}";
    }

    private object Register(string previewId, Guid requestId)
    {
        if (receipts.TryGetValue(requestId, out var known))
            return known.Value.PreviewId == previewId ? Status(requestId) :
                throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        if (Queue.Find(requestId) != null) throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        if (receipts.Values.Any(r => r.Value.PreviewId == previewId)) throw new ChangeRejected("CONFLICT");
        if (!previews.TryGetValue(previewId, out var preview)) throw new ChangeRejected("PREVIEW_EXPIRED");
        if (waiting.Count >= 12) throw new ChangeRejected("BUSY");
        CheckVersion(preview.Change);
        var receipt = new Receipt(requestId, previewId, preview.Change.Data.SourceId, "awaitingApproval");
        var key = Guid.NewGuid();
        Queue.Store.Commit(new StoreEdit(Section.Request, key, 0, receipt));
        receipts.Add(requestId, new(key, 1, receipt));
        waiting.Add(requestId, preview with { Change = preview.Change with { RequestId = requestId } });
        previews.Remove(previewId);
        ApprovalRequested?.Invoke();
        return Status(requestId);
    }

    private object Status(Guid requestId)
    {
        if (!receipts.TryGetValue(requestId, out var receipt)) throw new ChangeRejected("NOT_FOUND");
        if (Queue.Find(requestId) is { } operation)
        {
            var change = operation.Change;
            return new { kind = "change", requestId, state = operation.State == DispatchState.Cancelled ? "cancelled" : "localSaved",
                id = change.ItemId.ToString("N"), version = $"v{change.ExpectedRevision + 1}",
                detail = operation.State == DispatchState.Cancelled ? "已撤销删除。" : "已保存到本机演示区。" };
        }
        var state = receipt.Value.State;
        if (state == "awaitingApproval" && !waiting.ContainsKey(requestId)) state = "cancelled";
        return new { kind = "change", requestId, state };
    }
}
