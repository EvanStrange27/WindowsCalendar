using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class OccurrenceEditChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var server = new FakeServer { OnlyStored = true };
        using var client = new ICloudClient("example", "test", false, server);
        var calendar = CalendarSelection.SuggestDefault(await client.DiscoverAsync())!;
        var selection = new CalendarSelection([calendar]);
        var source = new SourceBinding("local", SourceKind.ICloud, calendar.Id, calendar.Name);
        var start = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var data = new ItemData(source.Id, "定期检查", "例行", When: new(start, start.AddMinutes(5), "UTC"),
            Options: new(Repeat: "FREQ=DAILY;INTERVAL=10")).WithAlarms(5, 30);
        DeliveryAttempt Make(ItemData desired, RemoteItem? prior = null, bool delete = false) =>
            new(source, new Operation(Guid.NewGuid(), new ItemChange(Guid.NewGuid(), Guid.NewGuid(), prior == null ? 0 : 1,
                desired, Delete: delete, Baseline: prior?.Data, StrictVersion: true), DispatchState.Sending, start, 1), prior);
        var creation = Make(data);
        var receipt = await client.SaveAsync(selection, creation);
        check(receipt.Result == Delivery.Verified && receipt.Item != null &&
            ICloudClient.MatchesCreation(creation.Operation, receipt.Item, calendar) && server.PutCount == 1,
            "Series creation returns a verified first occurrence");
        EventDocument.OccurrenceSet Read() => EventDocument.OccurrenceSet.TryRead(calendar, source.Id,
            server.Address!.AbsolutePath, server.Tag, receipt.Item!.UniqueId!, server.Stored!)!;
        var first = Read().Get("20310102T000000Z")!;
        var second = Read().Get("20310112T000000Z")!;
        var third = Read().Get("20310122T000000Z")!;
        check(first == receipt.Item && second.CanEditHere && !second.Editable && second.Recurring &&
            second.Data.When!.Start == start.AddDays(10) && Read().Get("20310113T000000Z") == null,
            "Only real slots are editable, never expose a series as a simple writable member");
        var next = second.Data with { Title = "只改这次", Notes = "单次", When =
            new(start.AddDays(11), start.AddDays(11).AddMinutes(5), "UTC") };
        var changed = await client.SaveAsync(selection, Make(next, second));
        check(changed.Result == Delivery.Verified && changed.Item?.Id == second.Id && changed.Item.Data == next &&
            first.Data == Read().Get(first.OccurrenceKey!)?.Data && third.Data == Read().Get(third.OccurrenceKey!)?.Data &&
            server.Stored!.Contains("RECURRENCE-ID:20310112T000000Z") && server.PutCount == 2,
            "Preserve original slot, master, alarms and adjacent occurrences");
        check((await client.SaveAsync(selection, Make(next, second))).Result == Delivery.Conflict && server.PutCount == 2,
            "Reject stale exception without a PUT");
        server.LoseResponse = true;
        var revised = await client.SaveAsync(selection, Make(next with { Notes = "再改" }, changed.Item));
        check(revised.Result == Delivery.Verified && server.Stored!.Split("RECURRENCE-ID").Length == 2 &&
            server.PutCount == 3, "Lost reply resolved by GET, no duplicate exception");
        server.LoseResponse = false;
        var gone = await client.SaveAsync(selection, Make(revised.Item!.Data, revised.Item, true));
        check(gone.Result == Delivery.Verified && gone.Item == null && server.DeleteCount == 0 &&
            server.Stored!.Contains("EXDATE:20310112T000000Z") && !server.Stored.Contains("RECURRENCE-ID") &&
            Read().Get(second.OccurrenceKey!) == null && server.PutCount == 4, "Cancel only the moved occurrence");
        var previous = server.Stored!;
        server.Stored = previous.Replace("END:VEVENT", "ATTENDEE:sample\r\nEND:VEVENT");
        check(Read() == null, "Invitation blocks editing the series");
        server.Stored = previous.Replace("END:VEVENT", "EXRULE:FREQ=DAILY\r\nEND:VEVENT");
        check(Read() == null, "Do not edit unverifiable series");
        server.Stored = previous;
        var fresh = Read().Get(first.OccurrenceKey!)!;
        server.Override = r => r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.PreconditionFailed) : null;
        check((await client.SaveAsync(selection, Make(fresh.Data with { Location = "测试" }, fresh))).Result ==
            Delivery.Conflict && server.Stored == previous, "Concurrent change at PUT keeps the original");
        server.Override = null;
        var zoned = previous.Replace("DTSTART:20310102T000000Z", "DTSTART;TZID=Asia/Shanghai:20310102T080000")
            .Replace("DTEND:20310102T000500Z", "DTEND;TZID=Asia/Shanghai:20310102T080500")
            .Replace("END:VCALENDAR", "BEGIN:VTIMEZONE\r\nTZID:Asia/Shanghai\r\nBEGIN:STANDARD\r\n" +
                "RRULE:FREQ=YEARLY\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\nEND:VCALENDAR");
        server.Stored = zoned;
        var last = Read().Get(third.OccurrenceKey!)!;
        var shifted = await client.SaveAsync(selection, Make(last.Data with { Title = "例外" }, last));
        check(shifted.Result == Delivery.Verified && server.Stored!.Contains("RECURRENCE-ID;TZID=Asia/Shanghai:20310122T080000") &&
            server.Stored.Contains("RRULE:FREQ=YEARLY") && server.Stored.Contains("RRULE:FREQ=DAILY;INTERVAL=10"),
            "Stable UTC key, named wall time, intact time zone rules");
        DeliveryAttempt Entire(RemoteItem prior, ItemData desired)
        {
            var attempt = Make(desired, prior);
            var change = attempt.Operation.Change with { WholeSeries = true, Baseline = prior.SeriesMaster ?? prior.Data };
            return attempt with { Operation = attempt.Operation with { Change = change } };
        }
        var exception = shifted.Item!;
        check(exception.SeriesMaster!.Title == data.Title && exception.HasExceptions,
            "Individual override retains a separate editable master");
        int before = server.PutCount;
        var original = exception.SeriesMaster;
        var incompatible = original with { Options = original.Options! with { Repeat = "FREQ=WEEKLY" } };
        check((await client.SaveAsync(selection, Entire(exception, incompatible))).Result == Delivery.Conflict &&
            server.PutCount == before, "Reject orphaning an exception before PUT");
        var revisedMaster = original with { Title = "系列新标题", Options = original.Options! with { Repeat = "FREQ=DAILY;INTERVAL=5;COUNT=12" } };
        var whole = await client.SaveAsync(selection, Entire(exception, revisedMaster));
        check(whole.Result == Delivery.Verified && whole.Series?.Master == revisedMaster &&
            Read().Get("20310107T000000Z")?.Data.Title == revisedMaster.Title &&
            Read().Get("20310112T000000Z") == null && Read().Get("20310122T000000Z")?.Data.Title == "例外" &&
            server.Stored!.Contains("RRULE:FREQ=YEARLY"), "Master changes retain exceptions, exclusions and unrelated time zone rules");
        check((await client.SaveAsync(selection, Entire(exception, revisedMaster))).Result == Delivery.Conflict &&
            server.PutCount == before + 1, "A stale master cannot overwrite a fresh version");
        server.Stored = previous.Replace("DTEND:20310102T000500Z", "DURATION:PT5M")
            .Replace("END:VEVENT", "RDATE:20310106T000000Z\r\nEND:VEVENT")
            .Replace("END:VCALENDAR", "BEGIN:VEVENT\r\nUID:" + first.UniqueId +
                "\r\nRECURRENCE-ID:20310122T000000Z\r\nSTATUS:CANCELLED\r\nEND:VEVENT\r\nEND:VCALENDAR");
        var extra = Read().Get("20310106T000000Z")!;
        check(extra.Data.When!.End == start.AddDays(4).AddMinutes(5) && Read().Get(third.OccurrenceKey!) == null,
            "Duration, added date and cancelled sibling");
        var extraSave = await client.SaveAsync(selection, Make(extra.Data with { Title = "加开一次" }, extra));
        check(extraSave.Result == Delivery.Verified && server.Stored!.Contains("STATUS:CANCELLED") &&
            server.Stored.Contains("RDATE:20310106T000000Z") && server.Stored.Contains("DURATION:PT5M"),
            "Edit only a verified additional date without removing cancellations");
        server.Stored = previous.Replace("RRULE:FREQ=DAILY;INTERVAL=10\r\n", "")
            .Replace("EXDATE:20310112T000000Z\r\n", "").Replace("DTEND:20310102T000500Z", "DURATION:PT5M");
        var single = EventDocument.Read(calendar, source.Id, server.Address!.AbsolutePath, server.Tag, server.Stored);
        check(single.Editable && single.Data.When!.End == start.AddMinutes(5), "Recognise ordinary DURATION");
        var promote = single.Data with { Options = single.Data.Options! with { Repeat = "FREQ=MONTHLY;COUNT=3" } };
        server.LoseResponse = true;
        var promoted = await client.SaveAsync(selection, Entire(single, promote));
        check(promoted.Result == Delivery.Verified && promoted.Series?.Master == promote &&
            Read().Get("20310202T000000Z")!.Data.When!.End == start.AddMonths(1).AddMinutes(5) &&
            server.Stored!.Contains("DURATION:PT5M"), "Promote a simple event in place and recover a missing reply");
    }
}
