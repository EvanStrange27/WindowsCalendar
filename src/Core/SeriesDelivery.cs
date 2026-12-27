namespace WindowsCalendar.Core;

public sealed partial class ChangeQueue
{
    // A series change is journaled against the selected occurrence without replacing
    // that row with the master's date. Only a full refresh can enumerate the new set.
    public DeliveryAttempt BeginSeries(SourceBinding target, ItemChange change, DateTimeOffset now)
    {
        change.Data.Validate();
        if (!change.WholeSeries || !change.StrictVersion || change.Delete || change.MoveTo != null ||
            change.RequestId == Guid.Empty || Find(change.RequestId) != null || !IsCurrent(target) ||
            target.Kind != SourceKind.ICloud || change.Data.SourceId != target.Id ||
            change.Data.When == null || change.Data.Options?.Repeat == null ||
            Item(change.ItemId) is not { Value.Deleted: false, Value.Link: { Missing: false, Observed: null,
                Base: { CanEditHere: true, UniqueId.Length: > 0 } prior } } row ||
            row.Revision != change.ExpectedRevision || row.Value.Data != prior.Data ||
            prior.Recurring != (prior.SeriesMaster != null) || (prior.SeriesMaster ?? prior.Data) != change.Baseline ||
            change.Data == change.Baseline) throw new ChangeRejected("CONFLICT");
        var siblings = entries.Values.Where(r => r.Value.Data.SourceId == target.Id &&
            r.Value.Link?.Base.UniqueId == prior.UniqueId).Select(r => r.Id).ToHashSet();
        if (drafts.Keys.Any(siblings.Contains) || Outstanding.Any(o => siblings.Contains(o.Change.ItemId) ||
            o.Change.Data.SourceId == target.Id && o.State == DispatchState.Sending))
            throw new ChangeRejected("CONFLICT");
        var operation = new Operation(Guid.NewGuid(), change, DispatchState.Sending, now, 1);
        store.Commit(new StoreEdit(Section.Operation, operation.Id, 0, operation));
        requests.Add(change.RequestId, new(operation.Id, 1, operation));
        return new(target, operation, prior);
    }

    public Operation FinishSeries(DeliveryAttempt attempt, DeliveryReceipt receipt)
    {
        var operation = attempt.Operation;
        var change = operation.Change;
        if (!change.WholeSeries || !change.StrictVersion || attempt.Destination != null ||
            Find(change.RequestId) != operation || operation.State is not (DispatchState.Sending or DispatchState.NeedsReview) ||
            attempt.Remote is not { UniqueId.Length: > 0 } prior || !Matches(attempt.Target) ||
            attempt.Target.Id != change.Data.SourceId || Item(change.ItemId)?.Value.Link?.Base != prior)
            throw new ChangeRejected("CONFLICT");
        var state = receipt.Result switch
        {
            Delivery.Verified when receipt.Series is { } proof && proof.Uid == prior.UniqueId &&
                proof.Path == prior.Id.Split('#')[0] && !string.IsNullOrWhiteSpace(proof.Version) &&
                proof.Version != prior.Version && proof.Master == change.Data => DispatchState.Confirmed,
            Delivery.NotSent => DispatchState.Failed,
            Delivery.Conflict => DispatchState.Conflict,
            _ => DispatchState.NeedsReview
        };
        return Update(operation with { State = state });
    }
}
