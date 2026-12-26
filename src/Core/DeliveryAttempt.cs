namespace WindowsCalendar.Core;

public sealed record DeliveryAttempt(SourceBinding Target, Operation Operation, RemoteItem? Remote);
public sealed record DeliveryReceipt(Delivery Result, RemoteItem? Item = null, TimeSpan? RetryAfter = null);

public sealed partial class ChangeQueue
{
    // The interactive user authorized one exact request, not the next available operation.
    public DeliveryAttempt? BeginDelivery(SourceBinding target, Guid requestId, DateTimeOffset now, bool paused = false)
    {
        if (paused || !IsCurrent(target) || Find(requestId) is not { State: DispatchState.Queued } op ||
            op.NotBefore > now || op.Change.Data.SourceId != target.Id || op.Change.Delete) return null;
        var change = op.Change;
        if (Outstanding.Any(o => (o.Change.Data.SourceId == target.Id && o.State == DispatchState.Sending) ||
            (o.Change.ItemId == change.ItemId && o.Change.ExpectedRevision < change.ExpectedRevision))) return null;
        if (Item(change.ItemId) is not { Value.Deleted: false } row) return null;
        var link = row.Value.Link;
        if (link is { Missing: true } or { Base.Editable: false } or { Observed.Editable: false } ||
            (change.ExpectedRevision == 0) != (link == null)) return null;
        var active = Update(op with { State = DispatchState.Sending, Attempts = op.Attempts + 1 });
        return new DeliveryAttempt(target, active, link?.Base);
    }

    public Operation FinishDelivery(DeliveryAttempt attempt, DeliveryReceipt receipt, DateTimeOffset now)
    {
        var operation = attempt.Operation;
        var change = operation.Change;
        if (Find(change.RequestId) != operation ||
            operation.State is not (DispatchState.Sending or DispatchState.NeedsReview) ||
            Item(change.ItemId) is not { } row || !Matches(attempt.Target) || attempt.Target.Id != change.Data.SourceId ||
            row.Value.Link?.Base != attempt.Remote)
            throw new ChangeRejected("CONFLICT");

        if (receipt.Result is Delivery.Uncertain or Delivery.NotSent || receipt.Item == null)
            return Complete(operation, receipt.Result == Delivery.Verified ? Delivery.Uncertain : receipt.Result,
                now, receipt.RetryAfter);
        var item = receipt.Item;
        var remote = attempt.Remote;
        if (string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Version) ||
            item.Data.SourceId != attempt.Target.Id || (item.Data.When == null) != (change.Data.When == null) ||
            (remote != null && (remote.Id != item.Id || remote.UniqueId != item.UniqueId)) ||
            entries.Values.Any(r => r.Id != row.Id && r.Value.Data.SourceId == attempt.Target.Id &&
                r.Value.Link?.Base.Id == item.Id))
            return Complete(operation, Delivery.Uncertain, now);

        var next = row.Value;
        var status = DispatchState.Conflict;
        if (receipt.Result == Delivery.Verified)
        {
            if (remote == null ? item.Data != change.Data : !MatchesChange(change, remote, item))
                return Complete(operation, Delivery.Uncertain, now);
            var data = row.Value.Data == change.Data ? item.Data : row.Value.Data;
            next = next with { Data = data, Link = new RemoteLink(item) };
            status = DispatchState.Confirmed;
        }
        else if (remote != null)
            next = next with { Link = new RemoteLink(remote, item) };
        var result = operation with { State = status };
        var original = requests[change.RequestId];
        store.Commit(new(Section.Operation, original.Id, original.Revision, result),
            new(Section.Entry, row.Id, row.Revision, next));
        requests[change.RequestId] = new(original.Id, original.Revision + 1, result);
        entries[row.Id] = new(row.Id, row.Revision + 1, next);
        return result;
    }

    private static bool MatchesChange(ItemChange change, RemoteItem remote, RemoteItem saved)
    {
        var merged = ItemMerge.Compare(change.Baseline ?? remote.Data, change.Data, saved.Data);
        return !merged.HasConflict && merged.Resolve() == saved.Data;
    }

    public bool ConfirmObserved(SourceBinding source, Guid requestId, DateTimeOffset now)
    {
        if (!IsCurrent(source) || Find(requestId) is not { State: DispatchState.NeedsReview } operation ||
            operation.Change.Data.SourceId != source.Id || operation.Change.ExpectedRevision == 0 ||
            operation.Change.Delete || Item(operation.Change.ItemId)?.Value.Link is not
                { Missing: false, Observed: { } latest } link || !latest.Editable ||
            !MatchesChange(operation.Change, link.Base, latest)) return false;
        var attempt = new DeliveryAttempt(source, operation, link.Base);
        return FinishDelivery(attempt, new(Delivery.Verified, latest), now).State == DispatchState.Confirmed;
    }

    public ItemChange ReturnConflict(SourceBinding source, Guid requestId)
    {
        if (!IsCurrent(source) || Find(requestId) is not { State: DispatchState.Conflict } operation ||
            operation.Change.Data.SourceId != source.Id || operation.Change.ExpectedRevision == 0 ||
            operation.Change.Delete || Item(operation.Change.ItemId) is not
                { Value.Link: { Missing: false, Observed: { Editable: true } latest } link } row ||
            drafts.ContainsKey(row.Id) || Outstanding.Count(op => op.Change.ItemId == row.Id) != 1)
            throw new ChangeRejected("CONFLICT");
        var draft = operation.Change with { RequestId = Guid.NewGuid(),
            Baseline = operation.Change.Baseline ?? link.Base.Data };
        var restored = new LocalItem(latest.Data, false, new RemoteLink(latest));
        var cancelled = operation with { State = DispatchState.Cancelled };
        var original = requests[requestId];
        store.Commit(new(Section.Operation, original.Id, original.Revision, cancelled),
            new(Section.Entry, row.Id, row.Revision, restored), new(Section.Draft, row.Id, 0, draft));
        requests[requestId] = new(original.Id, original.Revision + 1, cancelled);
        entries[row.Id] = new(row.Id, row.Revision + 1, restored);
        drafts[row.Id] = new(row.Id, 1, draft);
        return draft;
    }
}
