using WindowsCalendar.Core;
using WindowsCalendar.Storage;

internal static class DeliveryChecks
{
    internal static int Run(string path, string marker)
    {
        int passed = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new Exception(name);
            passed++;
        }
        var now = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        SourceBinding source;
        ItemChange create;
        RemoteItem stored;
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            source = queue.Bind(SourceKind.Outlook, "identity", "tasks");
            queue.Refresh(source, "identity", [], now);
            var other = queue.Bind(SourceKind.Outlook, "other", "tasks");
            queue.Refresh(other, "other", [], now);
            create = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, new(source.Id, marker));
            stored = new RemoteItem("physical", "1", create.Data, true);
            queue.Submit(create, now);
            Check(queue.BeginDelivery(other, create.RequestId, now) == null, "Never cross source grants");
            Check(queue.BeginDelivery(source, Guid.NewGuid(), now) == null, "Never dispatch another request");
            Check(queue.BeginDelivery(source, create.RequestId, now, true) == null, "Honor pause");
            var sending = queue.BeginDelivery(source, create.RequestId, now)!;
            Check(sending.Remote == null && queue.BeginDelivery(source, create.RequestId, now) == null,
                "A single new item in flight");
            var result = queue.FinishDelivery(sending, new(Delivery.Verified, stored), now);
            Check(result.State == DispatchState.Confirmed && queue.Item(create.ItemId)!.Value.Link!.Base == stored,
                "Persist receipt and physical identity together");
            Check(queue.BeginDelivery(source, create.RequestId, now) == null, "Confirmed requests never replay");
        }
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            queue.Refresh(source, "identity", [stored], now);
            var row = queue.Items.Single();
            Check(row.Id == create.ItemId && row.Value.Link!.Base == stored, "No duplicate on first pull after write");
            var edit = new ItemChange(Guid.NewGuid(), row.Id, row.Revision, create.Data with { Title = "desktop" },
                Baseline: create.Data);
            queue.Submit(edit, now);
            var pending = queue.BeginDelivery(source, edit.RequestId, now)!;
            var phone = stored with { Version = "2", Data = edit.Data with { Completed = true } };
            Check(queue.FinishDelivery(pending, new(Delivery.Verified, phone), now).State == DispatchState.Confirmed &&
                queue.Item(row.Id)!.Value.Data.Completed, "Keep independently merged phone change");
            row = queue.Item(row.Id)!;
            var stale = new ItemChange(Guid.NewGuid(), row.Id, row.Revision, phone.Data with { Title = "mine" },
                Baseline: phone.Data);
            queue.Submit(stale, now);
            var second = queue.BeginDelivery(source, stale.RequestId, now)!;
            var conflict = stored with { Version = "3", Data = phone.Data with { Title = "latest" } };
            Check(queue.FinishDelivery(second, new(Delivery.Conflict, conflict), now).State == DispatchState.Conflict,
                "Retain conflict");
            Check(queue.Item(row.Id)!.Value.Link is { } link && link.Base == phone && link.Observed == conflict &&
                queue.Item(row.Id)!.Value.Data == stale.Data, "Keep baseline, local and remote");
            var recovered = queue.ReturnConflict(source, stale.RequestId);
            Check(recovered.RequestId != stale.RequestId && recovered.Data == stale.Data &&
                queue.Review(recovered)!.Comparison.Fields.SequenceEqual([ChangeField.Title]) &&
                queue.Find(stale.RequestId)!.State == DispatchState.Cancelled, "Return conflict to explicit review");
            var reviewed = queue.Resolve(queue.Review(recovered)!, ConflictChoice.Local);
            queue.Submit(reviewed, now);
            var retry = queue.BeginDelivery(source, reviewed.RequestId, now)!;
            queue.FinishDelivery(retry, new(Delivery.Uncertain), now);
            queue.Refresh(source, source.Identity, [conflict], now);
            Check(!queue.ConfirmObserved(source, reviewed.RequestId, now), "A changed stamp alone proves nothing");
            var acknowledged = conflict with { Version = "4", Data = reviewed.Data };
            queue.Refresh(source, source.Identity, [acknowledged], now);
            Check(queue.ConfirmObserved(source, reviewed.RequestId, now) &&
                queue.Item(row.Id)!.Value.Link!.Base == acknowledged && queue.Drafts.Count == 0,
                "Read-only reconciliation of an exact existing item");
            var unknown = create with { ItemId = Guid.NewGuid(), RequestId = Guid.NewGuid() };
            queue.Submit(unknown, now);
            var attempt = queue.BeginDelivery(source, unknown.RequestId, now)!;
            Check(queue.FinishDelivery(attempt, new(Delivery.Verified, stored), now).State == DispatchState.NeedsReview,
                "An existing physical identity cannot be attached to another creation");
            var uncertain = create with { ItemId = Guid.NewGuid(), RequestId = Guid.NewGuid() };
            queue.Submit(uncertain, now);
            var sent = queue.BeginDelivery(source, uncertain.RequestId, now)!;
            Check(queue.FinishDelivery(sent, new(Delivery.Verified), now).State == DispatchState.NeedsReview,
                "No verified state without a matching resource");
            Check(queue.BeginDelivery(source, uncertain.RequestId, now.AddDays(1)) == null,
                "Uncertain state cannot be resent");
            Check(!queue.ConfirmObserved(source, uncertain.RequestId, now), "Do not infer a physical ID by title");
        }
        return passed;
    }
}
