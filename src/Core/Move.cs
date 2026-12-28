namespace WindowsCalendar.Core;

public sealed partial class ChangeQueue
{
    // A move is a separate, explicitly confirmed operation. The entry remains bound to
    // its original source until the provider verifies the destination AND the old path.
    public Operation BeginMove(SourceBinding from, SourceBinding to, ItemChange edit, DateTimeOffset now, bool desktop = false,
        bool automation = false)
    {
        if (automation && (desktop || edit.Data != edit.Baseline || drafts.ContainsKey(edit.ItemId)) ||
            edit.WholeSeries || from.Id == to.Id || from.Kind != to.Kind || !IsCurrent(from) || !IsCurrent(to) ||
            edit.Data.SourceId != from.Id || edit.MoveTo != to.Id || edit.Delete ||
            edit.RequestId == Guid.Empty || Find(edit.RequestId) != null ||
            Item(edit.ItemId) is not { Value.Deleted: false, Value.Link: { Missing: false, Observed: null,
                Base: { Editable: true, Recurring: false } remote } } row ||
            row.Revision != edit.ExpectedRevision || row.Value.Data != edit.Baseline || remote.Data != edit.Baseline ||
            Outstanding.Any(o => o.Change.ItemId == edit.ItemId || !desktop && o.State == DispatchState.Sending &&
                (o.Change.Data.SourceId == from.Id || o.Change.Data.SourceId == to.Id ||
                 o.Change.MoveTo == from.Id || o.Change.MoveTo == to.Id)) ||
            drafts.TryGetValue(edit.ItemId, out var draft) && draft.Value.RequestId != edit.RequestId)
            throw new ChangeRejected("CONFLICT");
        if (from.Kind == SourceKind.Outlook) edit.Data.ValidateOutlook();
        else edit.Data.Validate();
        // Keep unsubmitted field edits in a draft. A verified move will rebase them to
        // the new physical identity. A refused move leaves that draft at the original.
        if (!automation) SaveDraft(edit);
        var change = edit with { RequestId = automation ? edit.RequestId : Guid.NewGuid(), Data = remote.Data, StrictVersion = true };
        var op = desktop ? new Operation(Guid.NewGuid(), change, DispatchState.Queued, now) { Desktop = true } :
            new Operation(Guid.NewGuid(), change, DispatchState.Sending, now, 1);
        store.Commit(new StoreEdit(Section.Operation, op.Id, 0, op));
        requests.Add(change.RequestId, new(op.Id, 1, op));
        return op;
    }

    public Operation FinishMove(DeliveryAttempt attempt, DeliveryReceipt receipt)
    {
        var op = attempt.Operation;
        var change = op.Change;
        if (change.WholeSeries || attempt.Destination is not { } to || !Matches(to) || !Matches(attempt.Target) ||
            change.MoveTo != to.Id || change.Data.SourceId != attempt.Target.Id ||
            op.State is not (DispatchState.Sending or DispatchState.NeedsReview) || Find(change.RequestId) != op ||
            Item(change.ItemId) is not { Value.Deleted: false } row ||
            attempt.Remote == null || row.Value.Link?.Base != attempt.Remote)
            throw new ChangeRejected("CONFLICT");
        if (op.Desktop && receipt.Result == Delivery.NotSent)
            return Complete(op, Delivery.NotSent, DateTimeOffset.UtcNow, receipt.RetryAfter);
        if (receipt.Result is Delivery.Conflict or Delivery.NotSent)
            return Update(op with { State = DispatchState.Failed });
        if (receipt.Result != Delivery.Verified || receipt.Item is not { Editable: true, Recurring: false } item ||
            string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Version) ||
            item.UniqueId != attempt.Remote.UniqueId || item.Data != (change.Data with { SourceId = to.Id }))
            return Update(op with { State = DispatchState.NeedsReview });

        // A destination-only refresh can import the exact member before both sides
        // of an uncertain move are readable. Only coalesce an untouched cache entry.
        var aliases = entries.Values.Where(e => e.Id != row.Id && e.Value.Data.SourceId == to.Id &&
            e.Value.Link?.Base.Id == item.Id).ToArray();
        if (aliases.Length != 0 && (op.State != DispatchState.NeedsReview || to.Kind != SourceKind.ICloud ||
            attempt.Target.Kind != SourceKind.ICloud || string.IsNullOrEmpty(item.UniqueId) ||
            row.Value.Data != change.Data || row.Value.Link?.Observed != null ||
            aliases is not [var cached] || cached.Value != new LocalItem(item.Data, false, new RemoteLink(item)) ||
            drafts.ContainsKey(cached.Id) || requests.Values.Any(r => r.Value.Change.ItemId == cached.Id)))
            return op.State == DispatchState.NeedsReview ? op : Update(op with { State = DispatchState.NeedsReview });

        var result = op with { State = DispatchState.Confirmed, ConfirmedRevision = row.Revision + 1 };
        var next = new LocalItem(item.Data, false, new RemoteLink(item));
        var prior = requests[change.RequestId];
        var edits = new List<StoreEdit>
        {
            new(Section.Operation, prior.Id, prior.Revision, result), new(Section.Entry, row.Id, row.Revision, next)
        };
        foreach (var alias in aliases) edits.Add(new(Section.Entry, alias.Id, alias.Revision, null));
        ItemChange? rebased = null;
        var draft = drafts.GetValueOrDefault(row.Id);
        if (draft != null)
        {
            if (draft.Value.Data != change.Data)
                rebased = draft.Value with { Data = draft.Value.Data with { SourceId = to.Id },
                    MoveTo = null, Baseline = item.Data, ExpectedRevision = row.Revision + 1 };
            edits.Add(new(Section.Draft, row.Id, draft.Revision, rebased));
        }
        store.Commit(edits.ToArray());
        foreach (var alias in aliases) entries.Remove(alias.Id);
        entries[row.Id] = new(row.Id, row.Revision + 1, next);
        requests[change.RequestId] = new(prior.Id, prior.Revision + 1, result);
        if (rebased != null) drafts[row.Id] = new(row.Id, draft!.Revision + 1, rebased);
        else drafts.Remove(row.Id);
        return result;
    }
}
