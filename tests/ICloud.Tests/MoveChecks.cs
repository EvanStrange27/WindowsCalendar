using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class MoveChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        await CrossAccount(check);
        await Series(check);
        foreach (var fault in new[] { "ok", "unsupported", "not implemented", "bad copy", "stale",
            "denied", "conflict", "missing reply", "retained name", "hidden destination", "different account" })
        {
            var server = new FakeServer { OnlyStored = true };
            using var client = new ICloudClient("fixture", "fixture-only", false, server);
            var calendars = await client.DiscoverAsync();
            var work = CalendarSelection.SuggestDefault(calendars)!;
            var life = calendars.Single(c => c.Name == "生活");
            var source = new SourceBinding("from", SourceKind.ICloud, work.Id, work.Name);
            var dest = new SourceBinding("to", SourceKind.ICloud, life.Id, life.Name);
            var scope = new CalendarSelection([work, life]);
            var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
            var data = new ItemData(source.Id, "Move fixture", "Notes", When: new(start, start.AddHours(1), "UTC"));
            var text = EventDocument.Create("move-fixture", data, start).Replace("END:VEVENT", "X-KEEP:ok\r\nEND:VEVENT");
            var old = server.Address = new Uri(work.Address, "original.ics");
            server.Stored = text;
            var prior = EventDocument.Read(work, source.Id, old.AbsolutePath, server.Tag, text);
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 1, data, Baseline: data,
                StrictVersion: true, MoveTo: dest.Id);
            var op = new Operation(Guid.NewGuid(), change, DispatchState.Sending, start, 1);
            switch (fault)
            {
                case "bad copy": server.AlterCopy = true; goto case "unsupported";
                case "unsupported": server.RefuseMove = HttpStatusCode.MethodNotAllowed; break;
                case "not implemented": server.RefuseMove = HttpStatusCode.NotImplemented; break;
                case "stale": server.Tag = "\"changed\""; break;
                case "denied": server.RefuseMove = HttpStatusCode.Forbidden; break;
                case "conflict": server.RefuseMove = HttpStatusCode.PreconditionFailed; break;
                case "missing reply": server.LoseResponse = true; break;
                case "retained name": server.RetainMoveName = server.LoseResponse = true; break;
                case "hidden destination": scope = new CalendarSelection([work]); break;
                case "different account": dest = dest with { Identity = "other" }; break;
            }
            var result = await client.SaveAsync(scope, new(source, op, prior, dest));
            if (fault is "ok" or "missing reply" or "unsupported" or "not implemented" or "retained name")
            {
                bool fallback = server.RefuseMove != null;
                check(result.Result == Delivery.Verified && result.Item is not null && result.Item.UniqueId == prior.UniqueId &&
                    (!server.RetainMoveName || result.Item.Id == life.Address.AbsolutePath + "original.ics") &&
                    result.Item.Data == (data with { SourceId = "to" }) && result.Item.Original == prior.Original &&
                    server.MoveCount == 1 && server.DeleteCount == (fallback ? 1 : 0) && server.PutCount == server.DeleteCount,
                    "Verified single move: " + fault);
            }
            else check(server.Address == old && server.DeleteCount == 0 && server.PutCount == (server.AlterCopy ? 1 : 0) &&
                result.Result == (server.AlterCopy ? Delivery.Uncertain : Delivery.Conflict), "Protect original: " + fault);
        }
    }

    private static async Task Series(Action<bool, string> check)
    {
        foreach (var fault in new[] { "ok", "same account", "fallback", "unconfirmed", "lost response", "lost delete",
            "lost exclusion", "lost override", "source changed", "stale", "no proof", "edit and move", "conflict" })
        {
            bool same = fault is "same account" or "fallback";
            var origin = new FakeServer { OnlyStored = true, RegionHost = "caldav.icloud.com" };
            var target = new FakeServer { OnlyStored = true, RegionHost = "caldav.icloud.com.cn",
                ExpectedWritePath = FakeServer.Home + "private/" };
            using var accounts = new ICloudAccounts();
            await accounts.AddAsync("one", new ICloudClient("one", "fixture", false, origin), default);
            if (!same) await accounts.AddAsync("two", new ICloudClient("two", "fixture", true, target), default);
            var work = accounts.Calendars.Single(c => accounts.Owns("one", c.Id) && c.Name == "工作");
            var home = accounts.Calendars.Single(c => accounts.Owns(same ? "one" : "two", c.Id) && c.Name == "生活");
            var from = new SourceBinding("from", SourceKind.ICloud, work.Id, work.Name);
            var to = new SourceBinding("to", SourceKind.ICloud, home.Id, home.Name);
            var start = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
            var data = new ItemData(from.Id, "轮班", "不变", When: new(start, start.AddHours(1), "UTC"),
                Options: new(Repeat: "FREQ=DAILY;INTERVAL=10")).WithAlarms(30, 60);
            var address = origin.Address = new Uri(work.Address, "series.ics");
            origin.Stored = EventDocument.CreateSeries("fixture", data, start);
            EventDocument.OccurrenceSet Original() => EventDocument.OccurrenceSet.TryRead(work, from.Id,
                address.AbsolutePath, origin.Tag, "fixture", origin.Stored!)!;
            const string key = "20310112T000000Z";
            origin.Stored = Original().Change(key, data with { Title = "改期", When =
                new(start.AddDays(11), start.AddDays(11).AddHours(2), "UTC") }, start);
            string raw = origin.Stored = Original().Change("20310122T000000Z", null, start);
            var prior = Original().Get(key)!;
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 1, data, Baseline: data,
                StrictVersion: true, MoveTo: to.Id, WholeSeries: fault != "unconfirmed");
            if (fault == "edit and move") change = change with { Data = data with { Title = "another" } };
            if (fault == "no proof") prior = prior with { SeriesContentTag = null };
            if (fault == "stale") origin.Tag = "\"v2\"";
            if (fault == "fallback") origin.RefuseMove = HttpStatusCode.MethodNotAllowed;
            if (fault == "lost response") target.LoseResponse = true;
            if (fault == "lost delete") origin.LoseResponse = true;
            if (fault == "conflict") origin.Conflict = true;
            int reads = 0;
            target.Override = r =>
            {
                if (r.Method != HttpMethod.Get) return null;
                if (fault == "source changed") origin.Tag = "\"new\"";
                if (fault == "lost exclusion") target.Stored = raw.Replace("EXDATE:20310122T000000Z\r\n", "");
                if (fault == "lost override" && ++reads == 2) target.Stored = raw.Replace("改期", "已覆盖");
                return null;
            };
            var op = new Operation(Guid.NewGuid(), change, DispatchState.Sending, start, 1);
            var receipt = await accounts.SaveAsync(new CalendarSelection([work, home]), new(from, op, prior, to));
            if (fault is "ok" or "same account" or "fallback" or "lost delete")
            {
                check(receipt.Result == Delivery.Verified && receipt.Item is { Original: null } moved &&
                    ICloudClient.MatchesMove(home, op, prior, moved) && moved.Data.Title == "改期" &&
                    moved.HasExceptions && moved.SeriesMaster == (data with { SourceId = to.Id }) &&
                    (same ? origin.MoveCount == 1 : origin.Address == null && target.Stored == raw),
                    "Move the full series from an exception without rewriting it: " + fault);
            }
            else
            {
                check(origin.Address == address && origin.Stored == raw && origin.DeleteCount == (fault == "conflict" ? 1 : 0) &&
                    target.PutCount <= 1 && receipt.Result == (target.PutCount == 0 ? Delivery.Conflict : Delivery.Uncertain),
                    "Do not remove the old series on " + fault);
            }
        }
    }

    private static async Task CrossAccount(Action<bool, string> check)
    {
        foreach (var fault in new[] { "ok", "stale", "lost create", "copy changed", "source changed",
            "denied", "hidden", "read only", "lost delete", "delete conflict", "wrong target", "same region" })
        {
            var origin = new FakeServer { RegionHost = "caldav.icloud.com", OnlyStored = true };
            var target = new FakeServer { RegionHost = fault == "same region" ? "caldav.icloud.com" : "caldav.icloud.com.cn",
                OnlyStored = true, ExpectedWritePath = FakeServer.Home + "private/" };
            using var accounts = new ICloudAccounts();
            await accounts.AddAsync("one", new ICloudClient("one", "fixture", false, origin), default);
            await accounts.AddAsync("two", new ICloudClient("two", "fixture", fault != "same region", target), default);
            var work = accounts.Calendars.Single(c => accounts.Owns("one", c.Id) && c.Name == "工作");
            var home = accounts.Calendars.Single(c => accounts.Owns("two", c.Id) && c.Name == (fault == "read only" ? "共享" : "生活"));
            var from = new SourceBinding("from", SourceKind.ICloud, work.Id, work.Name);
            var to = new SourceBinding("to", SourceKind.ICloud, home.Id, home.Name);
            var scope = new CalendarSelection(fault == "hidden" ? [work] : [work, home]);
            var start = DateTimeOffset.UnixEpoch;
            var data = new ItemData(from.Id, "跨账户", "保留", When: new(start, start.AddHours(1), "UTC"));
            var text = origin.Stored = EventDocument.Create("fixture", data, start).Replace("END:VEVENT", "X-KEEP:ok\r\nEND:VEVENT");
            var path = origin.Address = new Uri(work.Address, "prior.ics");
            var prior = EventDocument.Read(work, from.Id, path.AbsolutePath, origin.Tag, text);
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 1, data, Baseline: data, StrictVersion: true, MoveTo: to.Id);
            var op = new Operation(Guid.NewGuid(), change, DispatchState.Sending, start, 1);
            int reads = 0;
            if (fault == "stale") origin.Tag = "\"stale\"";
            if (fault == "lost create") target.LoseResponse = true;
            if (fault == "lost delete") origin.LoseResponse = true;
            if (fault == "delete conflict") origin.Conflict = true;
            if (fault == "wrong target") to = to with { Identity = "unknown" };
            target.Override = request =>
            {
                if (request.Method == HttpMethod.Put && fault == "denied") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                if (request.Method == HttpMethod.Get)
                {
                    reads++;
                    if (fault == "source changed") origin.Tag = "\"changed\"";
                    if (fault == "copy changed" && reads == 2) target.Tag = "\"changed\"";
                }
                return null;
            };
            var result = await accounts.SaveAsync(scope, new(from, op, prior, to));
            check(origin.MoveCount + target.MoveCount + target.DeleteCount + origin.PutCount == 0 &&
                target.PutCount <= 1 && origin.DeleteCount <= 1, "Independent owners and no retry " + fault);
            if (fault is "ok" or "lost delete" or "same region")
                check(result.Result == Delivery.Verified && result.Item?.Data == (data with { SourceId = to.Id }) &&
                    target.Stored == text && origin.Address == null && reads == 3, "Cross-account verified " + fault);
            else check(origin.Address == path && origin.Stored == text && origin.DeleteCount == (fault == "delete conflict" ? 1 : 0) &&
                    result.Result == (target.PutCount > 0 ? Delivery.Uncertain : Delivery.Conflict),
                "Protected origin and truthful status " + fault);
        }
    }
}
