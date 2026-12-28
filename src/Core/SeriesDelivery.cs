namespace WindowsCalendar.Core;

public sealed partial class ChangeQueue
{
    // A series change is journaled against the selected occurrence without replacing
    // that row with the master's date. Only a full refresh can enumerate the new set.
    public DeliveryAttempt BeginSeries(SourceBinding target, ItemChange change, DateTimeOffset now,
        SourceBinding? destination = null, bool desktop = false)
    {
        change.Data.Validate();
        if (!change.WholeSeries || !change.StrictVersion || change.Delete || change.MoveTo != destination?.Id ||
            change.RequestId == Guid.Empty || Find(change.RequestId) != null || !IsCurrent(target) ||
            target.Kind != SourceKind.ICloud || change.Data.SourceId != target.Id ||
            change.Data.When == null || change.Data.Options?.Repeat == null ||
            Item(change.ItemId) is not { Value.Deleted: false, Value.Link: { Missing: false, Observed: null,
                Base: { CanEditHere: true, UniqueId.Length: > 0 } prior } } row ||
            row.Revision != change.ExpectedRevision || row.Value.Data != prior.Data ||
            prior.Recurring != (prior.SeriesMaster != null) || (prior.SeriesMaster ?? prior.Data) != change.Baseline ||
            (destination == null ? change.Data == change.Baseline :
                !prior.CanMoveSeries || change.Data != change.Baseline || destination.Kind != SourceKind.ICloud ||
                destination.Id == target.Id || !IsCurrent(destination) ||
                entries.Values.Any(r => r.Value.Data.SourceId == destination.Id && !r.Value.Deleted &&
                    r.Value.Link is { Missing: false } link && link.Base.UniqueId == prior.UniqueId)))
            throw new ChangeRejected("CONFLICT");
        var siblings = entries.Values.Where(r => r.Value.Data.SourceId == target.Id &&
            r.Value.Link?.Base.UniqueId == prior.UniqueId).Select(r => r.Id).ToHashSet();
        if (drafts.Keys.Any(siblings.Contains) || Outstanding.Any(o => siblings.Contains(o.Change.ItemId) ||
            !desktop && o.State == DispatchState.Sending && (o.Change.Data.SourceId == target.Id || o.Change.MoveTo == target.Id ||
                destination != null && (o.Change.Data.SourceId == destination.Id || o.Change.MoveTo == destination.Id))))
            throw new ChangeRejected("CONFLICT");
        var operation = desktop ? new Operation(Guid.NewGuid(), change, DispatchState.Queued, now) { Desktop = true } :
            new Operation(Guid.NewGuid(), change, DispatchState.Sending, now, 1);
        store.Commit(new StoreEdit(Section.Operation, operation.Id, 0, operation));
        requests.Add(change.RequestId, new(operation.Id, 1, operation));
        return new(target, operation, prior, destination);
    }

    public Operation FinishSeries(DeliveryAttempt attempt, DeliveryReceipt receipt)
    {
        var operation = attempt.Operation;
        var change = operation.Change;
        var destination = attempt.Destination;
        if (!change.WholeSeries || !change.StrictVersion || change.MoveTo != destination?.Id ||
            destination != null && (!Matches(destination) || destination.Kind != SourceKind.ICloud ||
                change.Data != change.Baseline || destination.Id == attempt.Target.Id) ||
            Find(change.RequestId) != operation || operation.State is not (DispatchState.Sending or DispatchState.NeedsReview) ||
            attempt.Remote is not { UniqueId.Length: > 0 } prior || !Matches(attempt.Target) ||
            attempt.Target.Id != change.Data.SourceId || Item(change.ItemId)?.Value.Link?.Base != prior)
            throw new ChangeRejected("CONFLICT");
        if (operation.Desktop && receipt.Result == Delivery.NotSent)
            return Complete(operation, Delivery.NotSent, DateTimeOffset.UtcNow, receipt.RetryAfter);
        var state = receipt.Result switch
        {
            Delivery.Verified when destination != null && receipt.Item is { } copy &&
                !string.IsNullOrWhiteSpace(copy.Version) && prior.SeriesMaster == change.Data &&
                copy.Id.EndsWith($"/wcal-move-{operation.Id:N}.ics#{prior.OccurrenceKey}", StringComparison.Ordinal) &&
                prior.MatchesSeriesCopy(copy, destination.Id) => DispatchState.Confirmed,
            Delivery.Verified when destination == null && receipt.Series is { } proof && proof.Uid == prior.UniqueId &&
                proof.Path == prior.Id.Split('#')[0] && !string.IsNullOrWhiteSpace(proof.Version) &&
                proof.Version != prior.Version &&
                proof.Master == VerifiedUpload.Resolve(change.Data, proof.Master, receipt.Uploads) => DispatchState.Confirmed,
            Delivery.NotSent => DispatchState.Failed,
            Delivery.Conflict => DispatchState.Conflict,
            _ => DispatchState.NeedsReview
        };
        if (state == DispatchState.Confirmed && receipt.Series != null && receipt.Uploads?.Count > 0)
            operation = operation with { Change = change with { Data = receipt.Series.Master } };
        return Update(operation with { State = state });
    }
}
