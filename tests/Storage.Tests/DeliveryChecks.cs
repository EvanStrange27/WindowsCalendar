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

        SourceBinding calendar;
        ItemChange removed, interrupted;
        Guid replacementId;
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            calendar = queue.Bind(SourceKind.ICloud, "delete-scope", "calendar");
            var data = new ItemData(calendar.Id, marker, When: new EventSpan(now, now.AddHours(1), "UTC"));
            RemoteItem Event(string id) => new(id, "1", data, true, UniqueId: id);
            RemoteItem[] items = [Event("remove"), Event("unknown"), Event("changed"), Event("interrupted")];
            void Pull() => queue.Refresh(calendar, calendar.Identity, items, now);
            ItemChange Delete(string id)
            {
                var row = queue.Items.Single(x => x.Value.Link?.Base.Id == id);
                return new(Guid.NewGuid(), row.Id, row.Revision, row.Value.Data, true, row.Value.Data, true);
            }
            bool Blocked(ItemChange change, SourceBinding? target = null)
            {
                try { queue.BeginDeletion(target ?? calendar, change, now); return false; }
                catch (ChangeRejected error) when (error.Code == "CONFLICT") { return true; }
            }

            Pull();
            var stale = Delete("remove");
            items[0] = items[0] with { Version = "2" };
            Pull();
            Check(Blocked(stale) && queue.Find(stale.RequestId) == null, "A version-only change invalidates deletion");
            var original = Delete("remove");
            Check(Blocked(original with { StrictVersion = false }) && Blocked(original with { Baseline = null }) &&
                Blocked(original with { Data = data with { Title = "other" } }) &&
                Blocked(original, calendar with { Identity = "wrong" }), "Deletion requires an exact current baseline and source");
            queue.SaveDraft(original with { Delete = false, RequestId = Guid.NewGuid() });
            Check(Blocked(original), "Keep a pending local draft safe");
            queue.DiscardDraft(original.ItemId);
            var conflict = queue.BeginDeletion(calendar, original, now);
            Check(conflict.Operation.State == DispatchState.Sending && conflict.Remote == items[0] &&
                !queue.Item(original.ItemId)!.Value.Deleted && Blocked(original) && Blocked(Delete("unknown")),
                "A single delete is durably in flight, without hiding the original");
            Check(queue.FinishDelivery(conflict, new(Delivery.Conflict), now).State == DispatchState.Conflict &&
                !queue.Item(original.ItemId)!.Value.Deleted && Blocked(original),
                "A conflicting delete keeps the original and cannot replay");
            var unsent = queue.BeginDeletion(calendar, Delete("remove"), now);
            Check(queue.FinishDelivery(unsent, new(Delivery.NotSent), now).State == DispatchState.Failed &&
                !queue.Item(original.ItemId)!.Value.Deleted && queue.BeginNext(calendar.Id, now.AddDays(1)) == null,
                "An unsent deletion must not enter the retry queue");
            removed = Delete("remove");
            var sent = queue.BeginDeletion(calendar, removed, now);
            Check(queue.FinishDelivery(sent, new(Delivery.Verified), now).State == DispatchState.Confirmed &&
                queue.Item(removed.ItemId)!.Value is { Deleted: true, Link.Missing: true } &&
                queue.Item(removed.ItemId)!.Revision == removed.ExpectedRevision + 1,
                "Only confirmed removal writes the tombstone");
            var unknown = Delete("unknown");
            var uncertain = queue.BeginDeletion(calendar, unknown, now);
            Check(queue.FinishDelivery(uncertain, new(Delivery.Uncertain), now).State == DispatchState.NeedsReview &&
                !queue.Item(unknown.ItemId)!.Value.Deleted && Blocked(Delete("unknown")) &&
                !queue.ConfirmObserved(calendar, unknown.RequestId, now),
                "Lost deletion responses cannot be inferred or resent");
            var changed = Delete("changed");
            var racing = queue.BeginDeletion(calendar, changed, now);
            items[2] = items[2] with { Version = "2" };
            Pull();
            Check(queue.FinishDelivery(racing, new(Delivery.Verified), now).State == DispatchState.NeedsReview &&
                !queue.Item(changed.ItemId)!.Value.Deleted, "A concurrent revision blocks a stale deletion receipt");
            Check(queue.Item(removed.ItemId)!.Value.Deleted &&
                queue.Items.Count(r => r.Value.Link?.Base.Id == "remove") == 1,
                "A stale copy with the deleted UID cannot resurrect the item");
            items[0] = items[0] with { UniqueId = "replacement" };
            Pull();
            replacementId = queue.Items.Single(r => r.Value.Link?.Base.Id == "remove").Id;
            Check(replacementId != removed.ItemId && queue.Item(removed.ItemId)!.Value.Deleted &&
                !queue.Item(replacementId)!.Value.Deleted && Blocked(removed),
                "A new UID reusing the path of a confirmed deletion gets a separate local ID");
            items[0] = items[0] with { Version = "3" };
            Pull();
            Check(queue.Items.Single(r => r.Value.Link?.Base.Id == "remove").Id == replacementId &&
                queue.Item(replacementId)!.Value.Link!.Base == items[0],
                "A retired tombstone cannot claim the new resource on later scans");
            interrupted = Delete("interrupted");
            queue.BeginDeletion(calendar, interrupted, now);
        }
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            Check(queue.Item(removed.ItemId)!.Value.Deleted && queue.Find(removed.RequestId)!.State == DispatchState.Confirmed,
                "Confirmed removal and receipt survive a restart");
            Check(queue.Find(interrupted.RequestId)!.State == DispatchState.NeedsReview &&
                !queue.Item(interrupted.ItemId)!.Value.Deleted, "Restart never replays interrupted deletion");
            var fresh = queue.Item(replacementId)!.Value.Link!.Base with { Version = "4" };
            queue.Refresh(calendar, calendar.Identity, [fresh], now);
            Check(queue.Items.Single(r => r.Value.Link?.Base.Id == "remove").Id == replacementId &&
                queue.Item(replacementId)!.Value.Link!.Base == fresh && queue.Item(removed.ItemId)!.Value.Deleted,
                "A reused path still maps to the new item after reopening the store");
            bool conflict = false;
            try { queue.Refresh(calendar, calendar.Identity, [fresh with { UniqueId = "foreign" }], now); }
            catch (ChangeRejected error) when (error.Code == "CONFLICT") { conflict = true; }
            Check(conflict, "A live binding still rejects a different UID at the same path");
            queue.Refresh(calendar, calendar.Identity, [fresh], now);
            var row = queue.Item(replacementId)!;
            var deleting = new ItemChange(Guid.NewGuid(), row.Id, row.Revision, row.Value.Data, true, row.Value.Data, true);
            var attempt = queue.BeginDeletion(calendar, deleting, now);
            queue.FinishDelivery(attempt, new(Delivery.Verified), now);
            var restored = fresh with { Version = "5" };
            queue.Refresh(calendar, calendar.Identity, [restored], now);
            Check(queue.Item(replacementId)!.Value is { Deleted: true, Link: null } &&
                queue.Items.Single(r => r.Value.Link?.Base.Id == "remove").Value is { Deleted: false } visible &&
                visible.Link!.Base == restored && queue.Find(deleting.RequestId)!.State == DispatchState.Confirmed,
                "An external restore at the same path and UID with a different version is visible as a new item");
        }
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            var seriesCalendar = queue.Bind(SourceKind.ICloud, "series", "测试日历");
            var data = new ItemData(seriesCalendar.Id, "系列", When: new(now, now.AddHours(1), "UTC"),
                Options: new(Repeat: "FREQ=DAILY"));
            const string key = "20310101T000000Z";
            var prior = new RemoteItem("/fixture#" + key, "v1", data, false, UniqueId: "fixture",
                Recurring: true, OccurrenceKey: key, SeriesMaster: data) { SeriesContentTag = new string('A', 64) };
            var another = prior with { Id = "/fixture#20310102T000000Z", OccurrenceKey = "20310102T000000Z",
                Data = data with { When = new(now.AddDays(1), now.AddDays(1).AddHours(1), "UTC") } };
            queue.Refresh(seriesCalendar, seriesCalendar.Identity, [prior, another], now);
            var row = queue.Items.Single(r => r.Value.Link?.Base == prior);
            var sibling = queue.Items.Single(r => r.Value.Link?.Base == another);
            var edit = new ItemChange(Guid.NewGuid(), row.Id, row.Revision, data with { Title = "全系列" },
                Baseline: data, StrictVersion: true, WholeSeries: true);
            queue.SaveDraft(new(Guid.NewGuid(), sibling.Id, sibling.Revision, sibling.Value.Data));
            try { queue.BeginSeries(seriesCalendar, edit, now); throw new Exception("Overwrote sibling draft"); }
            catch (ChangeRejected) { passed++; }
            queue.DiscardDraft(sibling.Id);
            try { queue.Submit(edit, now); throw new Exception("Series edit entered ordinary queue"); }
            catch (ChangeRejected) { passed++; }
            var attempt = queue.BeginSeries(seriesCalendar, edit, now);
            Check(queue.Item(row.Id)!.Value.Data == prior.Data && queue.BeginNext(seriesCalendar.Id, now) == null,
                "No optimistic rewrite of an occurrence or automatic series replay");
            var op = queue.FinishSeries(attempt, new(Delivery.Verified, Series: new("/other", "fixture", "v2", edit.Data)));
            Check(op.State == DispatchState.NeedsReview, "Matching UID in a different resource proves nothing");
            var result = queue.FinishSeries(attempt with { Operation = op },
                new(Delivery.Verified, Series: new("/fixture", "fixture", "v2", edit.Data)));
            Check(result.State == DispatchState.Confirmed, "Verified series receipt leaves no outstanding write");

            var destination = queue.Bind(SourceKind.ICloud, "series-target", "另一账户");
            queue.Refresh(destination, destination.Identity, [], now);
            var move = new ItemChange(Guid.NewGuid(), sibling.Id, sibling.Revision, data, Baseline: data,
                StrictVersion: true, MoveTo: destination.Id, WholeSeries: true);
            try { queue.BeginMove(seriesCalendar, destination, move, now); throw new Exception("Ordinary move accepted a series"); }
            catch (ChangeRejected) { passed++; }
            try { queue.BeginSeries(seriesCalendar, move with { Data = edit.Data }, now, destination); throw new Exception("Series field edits could be lost"); }
            catch (ChangeRejected) { passed++; }
            queue.SaveDraft(new(Guid.NewGuid(), row.Id, row.Revision, row.Value.Data));
            try { queue.BeginSeries(seriesCalendar, move, now, destination); throw new Exception("A sibling has an unfinished draft"); }
            catch (ChangeRejected) { passed++; }
            queue.DiscardDraft(row.Id);
            var moving = queue.BeginSeries(seriesCalendar, move, now, destination);
            var moved = another with
            {
                Id = $"/dest/wcal-move-{moving.Operation.Id:N}.ics#{another.OccurrenceKey}",
                Version = "new", Data = another.Data with { SourceId = destination.Id },
                SeriesMaster = data with { SourceId = destination.Id }
            };
            var wrong = queue.FinishSeries(moving, new(Delivery.Verified, moved with { SeriesContentTag = new string('B', 64) }));
            Check(wrong.State == DispatchState.NeedsReview && queue.BeginNext(seriesCalendar.Id, now) == null,
                "A different series body cannot complete the move or permit automatic retries");
            Check(queue.FinishSeries(moving with { Operation = wrong }, new(Delivery.Verified, moved)).State ==
                DispatchState.Confirmed, "Only the selected slot, full series content and destination prove the move");
            queue.Refresh(seriesCalendar, seriesCalendar.Identity, [], now);
            queue.Refresh(destination, destination.Identity, [moved], now);
            Check(queue.Items.Single(r => r.Value.Link?.Base == moved).Value.Data == moved.Data &&
                queue.Item(row.Id)!.Value.Link?.Missing == true && queue.Item(sibling.Id)!.Value.Link?.Missing == true,
                "After refreshing, only the target shows the moved series");
        }
        var upload = EventFile.Upload("测试.txt", [3, 4, 5]);
        var confirmed = new EventFile(Guid.NewGuid().ToString("N"), upload.Name, upload.MediaType, upload.Size, EventFileKind.Managed);
        var fileRequest = Guid.NewGuid();
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            var target = queue.Bind(SourceKind.ICloud, "attachments", "文件");
            queue.Refresh(target, target.Identity, [], now);
            var data = new ItemData(target.Id, marker, When: new(now, now.AddHours(1), "UTC")).WithFiles([upload]);
            queue.Submit(new(fileRequest, Guid.NewGuid(), 0, data), now);
        }
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            var request = queue.Find(fileRequest)!;
            var data = request.Change.Data;
            var target = queue.Source(data.SourceId)!;
            queue.Refresh(target, target.Identity, [], now);
            Check(data.Files.Single() == upload && data.Files.Single().Bytes().SequenceEqual(new byte[] { 3, 4, 5 }),
                "An offline upload survives encrypted restart without the original file");
            var attempt = queue.BeginDelivery(target, fileRequest, now)!;
            var saved = new RemoteItem("sample", "2", data.WithFiles([confirmed]), true, UniqueId: "fixture");
            Check(queue.FinishDelivery(attempt, new(Delivery.Verified, saved), now).State == DispatchState.NeedsReview,
                "A managed id and filename alone cannot confirm a staged upload");
            attempt = attempt with { Operation = queue.Find(fileRequest)! };
            var proof = VerifiedUpload.From(upload, confirmed, [3, 4, 5]);
            var result = queue.FinishDelivery(attempt, new(Delivery.Verified, saved, Uploads: [proof]), now);
            Check(result.State == DispatchState.Confirmed && result.Change.Data.Files.Single() == confirmed &&
                queue.Item(request.Change.ItemId)!.Value.Data.Files.Single() == confirmed,
                "Verified server identity replaces local attachment bytes in both rows");
        }
        using (var db = new WorkspaceStore(path))
            Check(new ChangeQueue(db).Find(fileRequest)!.Change.Data.Files.Single().Content == null,
                "No uploaded body remains in the confirmed operation after restart");
        return passed;
    }
}
