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
    }
}
