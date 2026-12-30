namespace WindowsCalendar.Core;

public sealed record DeliveryAttempt(SourceBinding Target, Operation Operation, RemoteItem? Remote, SourceBinding? Destination = null);
public sealed record VerifiedSeries(string Path, string Uid, string Version, ItemData Master);
public sealed record DeliveryReceipt(Delivery Result, RemoteItem? Item = null, TimeSpan? RetryAfter = null,
    VerifiedSeries? Series = null, IReadOnlyList<VerifiedUpload>? Uploads = null, int? RefusalStatus = null);

public sealed partial class ChangeQueue
{
    // Desktop deletion is queued during undo. The verified original stays in
    // the store until readback proves removal. Automation already waited for undo.
    public DeliveryAttempt BeginDeletion(SourceBinding target, ItemChange change, DateTimeOffset now, bool desktop = false)
    {
        if (change.WholeSeries || change.MoveTo != null || !change.Delete || !change.StrictVersion || change.RequestId == Guid.Empty ||
            Find(change.RequestId) != null || !IsCurrent(target) || change.Data.SourceId != target.Id ||
            drafts.ContainsKey(change.ItemId) || Outstanding.Any(o => o.Change.ItemId == change.ItemId ||
                !desktop && o.Change.Data.SourceId == target.Id && o.State == DispatchState.Sending) ||
            Item(change.ItemId) is not { Value.Deleted: false, Value.Link: { Missing: false, Observed: null,
                Base: { CanEditHere: true } remote } } row ||
            row.Revision != change.ExpectedRevision || row.Value.Data != change.Data ||
            change.Data != change.Baseline || remote.Data != change.Data)
            throw new ChangeRejected("CONFLICT");
        var operation = desktop ? new Operation(Guid.NewGuid(), change, DispatchState.Queued, now.AddSeconds(10)) { Desktop = true } :
            new Operation(Guid.NewGuid(), change, DispatchState.Sending, now, 1);
        store.Commit(new StoreEdit(Section.Operation, operation.Id, 0, operation));
        requests.Add(change.RequestId, new(operation.Id, 1, operation));
        return new(target, operation, remote);
    }

    // The interactive user authorized one exact request, not the next available operation.
    public DeliveryAttempt? BeginDelivery(SourceBinding target, Guid requestId, DateTimeOffset now, bool paused = false)
    {
        if (paused || !IsCurrent(target) || Find(requestId) is not { State: DispatchState.Queued } op ||
            op.NotBefore > now || op.Change.Data.SourceId != target.Id || op.Change.Delete || op.Change.WholeSeries || op.Change.MoveTo != null) return null;
        var change = op.Change;
        if (Outstanding.Any(o => (o.Change.Data.SourceId == target.Id && o.State == DispatchState.Sending) ||
            (o.Change.ItemId == change.ItemId && o.Change.ExpectedRevision < change.ExpectedRevision))) return null;
        if (Item(change.ItemId) is not { Value.Deleted: false } row) return null;
        var link = row.Value.Link;
        if (link is { Missing: true } or { Base.CanEditHere: false } or { Observed.CanEditHere: false } ||
            (change.ExpectedRevision == 0) != (link == null)) return null;
        var active = Update(op with { State = DispatchState.Sending, Attempts = op.Attempts + 1 });
        return new DeliveryAttempt(target, active, link?.Base);
    }

    public Operation FinishDelivery(DeliveryAttempt attempt, DeliveryReceipt receipt, DateTimeOffset now)
    {
        var operation = attempt.Operation;
        var change = operation.Change;
        if (change.WholeSeries || change.MoveTo != null || Find(change.RequestId) != operation ||
            operation.State is not (DispatchState.Sending or DispatchState.NeedsReview) ||
            Item(change.ItemId) is not { } row || !Matches(attempt.Target) || attempt.Target.Id != change.Data.SourceId ||
            row.Value.Link?.Base != attempt.Remote)
            throw new ChangeRejected("CONFLICT");

        if (change.Delete)
        {
            if (operation.Desktop && receipt.Result == Delivery.NotSent)
                return Complete(operation, Delivery.NotSent, now, receipt.RetryAfter);
            // A failed condition or an unsent request leaves no local edit to rebase.
            var state = receipt.Result switch
            {
                Delivery.Verified when receipt.Item == null && attempt.Remote != null &&
                    row.Revision == change.ExpectedRevision && change.StrictVersion => DispatchState.Confirmed,
                Delivery.Conflict => DispatchState.Conflict,
                Delivery.NotSent => DispatchState.Failed,
                _ => DispatchState.NeedsReview
            };
            if (state != DispatchState.Confirmed) return Update(operation with { State = state });
            return SaveDelivery(operation with { State = state }, row,
                row.Value with { Deleted = true, Link = new RemoteLink(attempt.Remote!, Missing: true) });
        }
        if (change.ExpectedRevision == 0 && attempt.Target.Kind == SourceKind.ICloud &&
            receipt is { Result: Delivery.Conflict, Item: null, RefusalStatus: >= 300 and < 500 })
            return Update(operation with { State = DispatchState.Conflict, RefusalStatus = receipt.RefusalStatus });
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
            var projected = VerifiedUpload.Resolve(change.Data, item.Data, receipt.Uploads);
            if (projected == null || (remote == null ? item.Data != projected && !HasConfirmedSeriesEdit(operation, item) :
                !MatchesChange(change with { Data = projected }, remote, item)))
                return Complete(operation, Delivery.Uncertain, now);
            var data = row.Value.Data == change.Data ? item.Data : row.Value.Data;
            if (projected != change.Data)
            {
                // A fresh edit can arrive during the round trip. Substitute only
                // the exact pending files that were confirmed, never later input.
                if (data != item.Data && Equals(data.Options?.Attachments, change.Data.Options?.Attachments))
                    data = data.WithFiles(projected.Files);
                var names = change.Data.Files.Where(f => f.Kind == EventFileKind.Upload &&
                        projected.Files.Any(saved => saved.Name != f.Name && f.MatchesUpload(saved) &&
                            receipt.Uploads!.Any(proof => proof.Key == f.Key && proof.SavedKey == saved.Key)))
                    .ToDictionary(f => f.TransferName(), f => f.Name);
                operation = operation with { Change = change with { Data = projected },
                    OriginalUploadNames = names.Count == 0 ? null : names };
            }
            next = data == item.Data ? next.Confirmed(item) : next with { Data = data, Link = new RemoteLink(item) };
            status = DispatchState.Confirmed;
        }
        else if (remote != null)
            next = next with { Link = new RemoteLink(remote, item) };
        return SaveDelivery(operation with { State = status }, row, next);
    }

    // A sibling can be edited while the first occurrence is still awaiting
    // attachment readback. Only an acknowledged edit to this very same series
    // can account for newer fields. File receipts are checked independently.
    public bool HasConfirmedSeriesEdit(Operation creation, RemoteItem first)
    {
        var change = creation.Change;
        if (creation.State != DispatchState.NeedsReview || change.ExpectedRevision != 0 ||
            change.Delete || change.WholeSeries || change.MoveTo != null ||
            !change.Data.Files.Any(f => f.Kind == EventFileKind.Upload) ||
            first is not { Recurring: true, OccurrenceKey: not null, SeriesMaster: { } master } ||
            first.UniqueId != creation.CreationUid || master != first.Data ||
            master.SourceId != change.Data.SourceId || master.When != change.Data.When ||
            master.Options?.Repeat != change.Data.Options?.Repeat ||
            Item(change.ItemId)?.Value is not { Deleted: false, Link: null } row || row.Data != change.Data)
            return false;
        return requests.Values.Any(r => r.Value is { State: DispatchState.Confirmed,
                Change: { WholeSeries: true, Delete: false, MoveTo: null } edit } &&
            r.Value.NotBefore >= creation.NotBefore && edit.Data == master &&
            Item(edit.ItemId)?.Value.Link is { Missing: false, Observed: null, Base: { } sibling } &&
            sibling.UniqueId == first.UniqueId && sibling.SeriesMaster == master &&
            sibling.Id.Split('#')[0] == first.Id.Split('#')[0]);
    }

    private Operation SaveDelivery(Operation result, Stored<LocalItem> row, LocalItem next)
    {
        if (result.State == DispatchState.Confirmed && result.Change.Data.When != null && !result.Change.Delete)
            result = result with { ConfirmedRevision = row.Revision + 1 };
        var original = requests[result.Change.RequestId];
        store.Commit(new(Section.Operation, original.Id, original.Revision, result),
            new(Section.Entry, row.Id, row.Revision, next));
        requests[result.Change.RequestId] = new(original.Id, original.Revision + 1, result);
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
            operation.Change.WholeSeries || operation.Change.MoveTo != null || operation.Change.Delete || Item(operation.Change.ItemId)?.Value.Link is not
                { Missing: false, Observed: { } latest } link || !latest.CanEditHere) return false;
        if (source.Kind == SourceKind.ICloud &&
            (latest.Version == link.Base.Version || string.IsNullOrEmpty(latest.UniqueId) ||
             latest.UniqueId != link.Base.UniqueId || latest.Id != link.Base.Id ||
             operation.Change.Data.Files.Any(f => f.Kind == EventFileKind.Upload))) return false;
        var change = operation.Change;
        var comparison = ItemMerge.Compare(change.Baseline ?? link.Base.Data, change.Data, latest.Data);
        if (comparison.HasConflict)
        {
            // Only a different edit to the same field requires a decision. Keep
            // both versions for ReturnConflict. A stale or unrelated edit waits.
            if (source.Kind == SourceKind.ICloud)
                Update(operation with { State = DispatchState.Conflict });
            return false;
        }
        if (comparison.Resolve() != latest.Data) return false;
        var attempt = new DeliveryAttempt(source, operation, link.Base);
        return FinishDelivery(attempt, new(Delivery.Verified, latest), now).State == DispatchState.Confirmed;
    }

    public ItemChange ReturnConflict(SourceBinding source, Guid requestId)
    {
        if (!IsCurrent(source) || Find(requestId) is not { State: DispatchState.Conflict } operation ||
            operation.Change.Data.SourceId != source.Id || operation.Change.ExpectedRevision == 0 ||
            operation.Change.WholeSeries || operation.Change.Delete || Item(operation.Change.ItemId) is not
                { Value.Link: { Missing: false, Observed: { CanEditHere: true } latest } link } row ||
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
