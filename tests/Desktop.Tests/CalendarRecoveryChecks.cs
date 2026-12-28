using System.IO;
using System.Net;
using System.Net.Http;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.Storage;

internal static partial class ReminderChecks
{
    private static void RecoverRetainedMove(Action<bool, string> check, string root)
    {
        var day = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(day.Date);
        var path = Path.Combine(root, "retained-move.db");
        var server = new FakeServer { OnlyStored = true, RetainMoveName = true };
        using var client = new ICloudAccounts();
        client.AddAsync("fixture", new ICloudClient("fixture", "fake", false, server), default).GetAwaiter().GetResult();
        var work = CalendarSelection.SuggestDefault(client.Calendars)!;
        var other = client.Calendars.Single(c => c.Name == "生活");
        var scope = new CalendarSelection([work, other], work);
        CalendarSnapshot Read() => client.ReadForSyncAsync(scope, day, day.AddDays(1)).GetAwaiter().GetResult();
        var start = day.AddHours(9);
        var data = new ItemData("fixture", "One", When: new(start, start.AddHours(1), "UTC"));
        var prior = server.Address = new Uri(work.Address, "retained.ics");
        server.Stored = EventDocument.Create("known-uid", data, start);
        Guid id, request, imported;
        using (var first = new AccountWorkspace(new CalendarBook(false, today), () => new WorkspaceStore(path)))
        {
            first.ReadCalendars(scope, Read(), today, today.AddDays(1));
            var session = first.CalendarEditor(client, scope, () => true, () => { });
            var queue = session.Queue;
            var row = queue.Items.Single();
            id = row.Id;
            var from = queue.Source(session.Calendar!)!;
            var to = queue.Source(session.WritableCalendars.Single(c => c != from.Id))!;
            var op = queue.BeginMove(from, to, new(Guid.NewGuid(), id, row.Revision, row.Value.Data,
                Baseline: row.Value.Data, MoveTo: to.Id), day, automation: true);
            request = op.Change.RequestId;
            var attempt = new DeliveryAttempt(from, op, row.Value.Link!.Base, to);
            server.Override = r => server.MoveCount > 0 && r.Method == HttpMethod.Get ?
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            var receipt = client.SaveAsync(scope, attempt).GetAwaiter().GetResult();
            check(queue.FinishMove(attempt, receipt).State == DispatchState.NeedsReview,
                "Move response unavailable after the server kept the old filename");
            server.Override = null;
            var partial = new CalendarSelection([other]);
            var snapshot = client.ReadForSyncAsync(partial, day, day.AddDays(1)).GetAwaiter().GetResult();
            first.VerifyPendingAsync(client, partial, snapshot, default).GetAwaiter().GetResult();
            first.ReadCalendars(partial, snapshot, today, today.AddDays(1));
            imported = queue.Items.Single(i => i.Id != id).Id;
            check(queue.Outstanding.Count == 1, "A destination-only read cannot prove the old member is gone");
        }

        var book = new CalendarBook(false, today);
        using (var owner = new AccountWorkspace(book, () => new WorkspaceStore(path)))
        {
            void Pull()
            {
                var snapshot = Read();
                owner.VerifyPendingAsync(client, scope, snapshot, default).GetAwaiter().GetResult();
                owner.ReadCalendars(scope, snapshot, today, today.AddDays(1));
            }
            server.Override = r => r.Method == HttpMethod.Get && r.RequestUri == prior ?
                new HttpResponseMessage(HttpStatusCode.OK) : null;
            Pull();
            var queue = owner.CalendarEditor(client, scope, () => true, () => { }).Queue;
            check(queue.Outstanding.Count == 1, "An empty source range does not prove a missing original");
            server.Override = r => r.Method == HttpMethod.Get && r.RequestUri == server.Address ?
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(server.Stored!),
                    Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"newer\"") }
                } : null;
            Pull();
            check(queue.Outstanding.Count == 1, "A different destination version must be read again before merging");
            server.Override = null;
            var cached = queue.Item(imported)!;
            queue.SaveDraft(new(Guid.NewGuid(), imported, cached.Revision, cached.Value.Data with { Title = "Draft" }));
            Pull();
            check(queue.Outstanding.Count == 1 && queue.Items.Count == 2 && queue.Drafts.Single().ItemId == imported,
                "A local edit at the destination prevents coalescing");
            queue.DiscardDraft(imported);
            Pull();
            Pull();
            check(queue.Outstanding.Count == 0 && queue.Items.Single().Id == id &&
                book.Events.Single().Id == id.ToString("N") && queue.Find(request)?.ConfirmedRevision == queue.Item(id)?.Revision &&
                server.MoveCount == 1 && server.PutCount == 0 && server.DeleteCount == 0,
                "A verified retained-name move keeps its original local ID and never replays a write");
        }
        using var db = new WorkspaceStore(path);
        var reloaded = new ChangeQueue(db);
        check(reloaded.Items.Single().Id == id && reloaded.Find(request)?.State == DispatchState.Confirmed,
            "The move receipt and unique local entry survive another restart");
    }

    private static void RecoverSeriesUpload(Action<bool, string> check, string root)
    {
        var day = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(day.Date);
        var book = new CalendarBook(false, today);
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(root, "series-file.db")));
        var cal = new CloudCalendar("one", new Uri("https://caldav.icloud.com/one/"), "日历", null, true);
        var scope = new CalendarSelection([cal], cal);
        var provider = new LostFileSession();
        CalendarSnapshot Snapshot(params RemoteItem[] rows) => new([], 0) { Resources = new() { [cal.Id] = [.. rows] } };
        owner.ReadCalendars(scope, Snapshot(), today, today.AddDays(3));
        var session = owner.CalendarEditor(provider, scope, () => true, () => { });
        var queue = session.Queue;
        var file = EventFile.Upload("资料.txt", "Hi"u8.ToArray());
        var input = new ItemData(session.Calendar!, "Fixture", When: new(day, day.AddHours(1), "UTC"),
            Options: new(Repeat: "FREQ=DAILY;COUNT=2")).WithFiles([file]);
        var queued = session.Stage(new(Guid.NewGuid(), Guid.NewGuid(), 0, input), day);
        var lost = session.DispatchAsync(queued, default, day.AddSeconds(5)).GetAwaiter().GetResult();
        var uid = $"wcal-{lost.Id:N}";
        var path = "/one/" + uid + ".ics";
        var saved = new EventFile(Guid.NewGuid().ToString("N"), file.TransferName(), file.MediaType, 2, EventFileKind.Managed);
        var original = input.WithFiles([saved]);
        check(!file.MatchesUpload(saved with { Name = "file-wrong.txt" }) &&
            !file.MatchesUpload(saved with { MediaType = "application/octet-stream" }),
            "A server transfer name must identify this upload and preserve its media type");
        var updated = original with { Options = original.Options! with { Url = "https://example.org/approved" } };
        void Pull(ItemData master, string tag)
        {
            RemoteItem Row(int offset)
            {
                var time = day.AddDays(offset);
                var key = EventDocument.StartKey(new(time, time.AddHours(1), "UTC"));
                return new(path + "#" + key, tag, master with { When = new(time, time.AddHours(1), "UTC") },
                    false, UniqueId: uid, Recurring: true, OccurrenceKey: key, SeriesMaster: master);
            }
            var snapshot = Snapshot(Row(0), Row(1));
            owner.VerifyPendingAsync(provider, scope, snapshot, default).GetAwaiter().GetResult();
            owner.ReadCalendars(scope, snapshot, today, today.AddDays(3));
        }
        Pull(original, "v1");
        check(queue.Outstanding.Count == 1 && book.Events.Count == 2 && provider.Reads == 1,
            "A transfer name and matching size cannot replace byte verification");
        provider.Data = "Hi"u8.ToArray();
        var unverified = original with { ReminderMinutes = 10 };
        Pull(unverified, "v2");
        check(queue.Outstanding.Count == 1 && provider.Reads == 1,
            "An unrelated remote change cannot acknowledge a pending series creation");
        var other = queue.Items.Single(i => i.Id != lost.Change.ItemId);
        var source = queue.Source(input.SourceId)!;
        var attempt = queue.BeginSeries(source, new(Guid.NewGuid(), other.Id, other.Revision, updated,
            Baseline: unverified, StrictVersion: true, WholeSeries: true), day.AddMinutes(1));
        queue.FinishSeries(attempt, new(Delivery.Verified, Series: new(path, uid, "v3", updated)));
        Pull(updated, "v3");
        Pull(updated, "v3");
        var receipt = queue.Find(lost.Change.RequestId)!;
        check(queue.Outstanding.Count == 0 && queue.Items.Count == 2 && provider.Writes == 1 && provider.Reads == 2 &&
            queue.Item(lost.Change.ItemId)?.Value.Data == updated && receipt.OriginalUploadNames?[saved.Name] == file.Name &&
            receipt.Change.Data.Files.Single() == saved && book.Events.Count == 2,
            "A verified later series edit and exact file bytes recover the first slot without reverting or resending");
    }
}
