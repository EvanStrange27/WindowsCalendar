using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class LocalSeriesChecks
{
    private const string Schedule = """
        BEGIN:VCALENDAR
        VERSION:2.0
        BEGIN:VTIMEZONE
        TZID:Asia/Shanghai
        BEGIN:STANDARD
        DTSTART:19910915T020000
        TZOFFSETFROM:+0900
        TZOFFSETTO:+0800
        END:STANDARD
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:sample-rotation
        SUMMARY:温室轮值
        DTSTART;TZID=Asia/Shanghai:20301228T080000
        DTEND;TZID=Asia/Shanghai:20301228T083000
        RRULE:FREQ=DAILY;INTERVAL=10
        BEGIN:VALARM
        SUMMARY:Private alarm
        TRIGGER:-PT10M
        END:VALARM
        END:VEVENT
        END:VCALENDAR
        """;

    internal static async Task Run(Action<bool, string> check)
    {
        var from = new DateTimeOffset(2030, 11, 27, 0, 0, 0, TimeSpan.FromHours(8));
        var until = from.AddDays(211);
        var server = new FakeServer { OriginalSeries = Schedule, ExpectedStart = SimpleEvent.Utc(from) };
        using var client = new ICloudClient("sample", "fixture", false, server);
        var calendar = (await client.DiscoverAsync()).Single(c => c.Name == "生活");
        var selected = new CalendarSelection([calendar]);
        var source = new SourceBinding("source", SourceKind.ICloud, calendar.Id, calendar.Name);
        var display = await client.ReadAsync(selected, from, until);
        check(display.Events.Count == 18 && display.UnsupportedCount == 0 &&
            display.Events[1].Start == new DateTimeOffset(2031, 1, 7, 0, 0, 0, TimeSpan.Zero) &&
            display.Events[^1].Start == new DateTimeOffset(2031, 6, 16, 0, 0, 0, TimeSpan.Zero),
            "Unexpanded ten-day rule spans a year boundary, retaining local time");
        var initial = (await client.ReadForSyncAsync(selected, from, until)).ForSync(source);
        check(initial.Count == 18 && initial.Select(i => i.Id).Distinct().Count() == 18 &&
            initial.All(i => !i.Editable && i.Recurring && i.Original == null &&
                i.Data is { Title: "温室轮值", UnresolvedReminder: true, ReminderMinutes: null, When.Start.Hour: 8 }) &&
            initial.All(i => i.Data.When!.End - i.Data.When.Start == TimeSpan.FromMinutes(30)),
            "Local instances are read-only, uniquely keyed and carry no alarm");
        server.ExpansionError = HttpStatusCode.NotImplemented;
        check((await client.ReadForSyncAsync(selected, from, until)).ForSync(source).SequenceEqual(initial),
            "501 and echoed rules give identical snapshots on refresh");
        server.ExtraResources = Enumerable.Range(1, 6).Select(day => $"""
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:plain-{day}
            SUMMARY:Ordinary
            DTSTART:2031010{day}T090000Z
            DTEND:2031010{day}T093000Z
            END:VEVENT
            END:VCALENDAR
            """).ToArray();
        var combined = await client.ReadAsync(selected, from, until);
        check(combined.Events.Count == 24 && combined.Events.Count(e => e.Recurring) == 18 &&
            combined.UnsupportedCount == 0 && combined.SkipDetails.Count == 0, "Six ordinary and eighteen recurring");
        server.ExtraResources = [];
        server.QueryTag = "\"edited\"";
        server.OriginalSeries = Schedule.Replace("INTERVAL=10", """
            INTERVAL=10;COUNT=5
            EXDATE;TZID=Asia/Shanghai:20310127T080000
            RDATE:20310206T000000Z,20310207T000000Z
            """).Replace("END:VCALENDAR", """
            BEGIN:VEVENT
            UID:sample-rotation
            RECURRENCE-ID:20310107T000000Z
            DTSTART;TZID=Asia/Shanghai:20310108T090000
            END:VEVENT
            BEGIN:VEVENT
            UID:sample-rotation
            RECURRENCE-ID;TZID=Asia/Shanghai:20310117T080000
            STATUS:CANCELLED
            END:VEVENT
            END:VCALENDAR
            """);
        var changed = await client.ReadForSyncAsync(selected, from, until);
        check(changed.Events.Select(e => e.Start.UtcDateTime.ToString("MMdd-HHmm"))
            .SequenceEqual(["1228-0000", "0108-0100", "0206-0000", "0207-0000"]) &&
            changed.Events.All(e => e.Title == "温室轮值"), "COUNT, exclusions, additions, move and cancellation");
        check(changed.ForSync(source).Single(i => i.Id == initial[1].Id).Data.When!.Start.Day == 8,
            "Moving one occurrence preserves the original key");
        check(changed.Events.All(e => e.SeriesId == "sample-rotation"),
            "Local exceptions and generated dates share a series identity");
        var within = new DateTimeOffset(2031, 1, 8, 1, 15, 0, TimeSpan.Zero);
        server.ExpectedStart = SimpleEvent.Utc(within);
        check((await client.ReadAsync(selected, within, within.AddDays(1))).Events.Single().Start == within.AddMinutes(-15),
            "Moved into range and overlapping the start");
        server.ExpectedStart = SimpleEvent.Utc(from);
        check((await client.ReadAsync(selected, from, within.AddMinutes(-15))).Events.Count == 1,
            "Moved out of range, exclusive end and no ghost at the old date");

        server.ExpansionError = null;
        server.OriginalSeries = Schedule;
        server.Expanded = Schedule.Replace("RRULE:FREQ=DAILY;INTERVAL=10", "RECURRENCE-ID;TZID=Asia/Shanghai:20301228T080000");
        var expanded = (await client.ReadForSyncAsync(selected, from, until)).ForSync(source);
        check(expanded.Single().Id == initial[0].Id, "Server TZID projection takes priority and retains the key");
        server.Expanded = server.Expanded.Replace("RECURRENCE-ID;TZID=Asia/Shanghai:20301228T080000",
            "RECURRENCE-ID:20301228T000000Z");
        check((await client.ReadForSyncAsync(selected, from, until)).ForSync(source).Single().Id == initial[0].Id,
            "UTC and TZID use the same original occurrence key");
        server.Expanded = null;
        foreach (var malformed in new[] { Schedule.Replace("DAILY", "HOURLY"),
            Schedule.Replace("Asia/Shanghai", "Invalid/Zone"), Schedule.Replace("INTERVAL=10", "COUNT=0"),
            Schedule.Replace("INTERVAL=10", "INTERVAL=10\nEXDATE:bad"),
            Schedule.Replace("DTEND;TZID=Asia/Shanghai:20301228T083000", "DURATION:PT0M") })
        {
            server.OriginalSeries = malformed;
            var unsupported = await client.ReadAsync(selected, from, until);
            check(unsupported.Events.Count == 0 && unsupported.UnsupportedCount == 1 &&
                unsupported.SkipDetails is [{ Title: "温室轮值", CalendarName: "生活", Explanation.Length: > 0 }],
                "Unsupported rule or time is skipped as a whole with only the event title");
        }
        server.OriginalSeries = Schedule.Replace("DTSTART;TZID=Asia/Shanghai:20301228T080000", "DTSTART;VALUE=DATE:20301228")
            .Replace("DTEND;TZID=Asia/Shanghai:20301228T083000", "DURATION:P2D")
            .Replace("DAILY;INTERVAL=10", "MONTHLY;UNTIL=20310228");
        var allDay = await client.ReadAsync(selected, from, until);
        check(allDay.Events.Count == 3 && allDay.Events.All(e => e.AllDay && e.Start.Day == 28 && e.End.Date == e.Start.Date.AddDays(2)),
            "Two-day all-day series with inclusive UNTIL");
        server.OriginalSeries = Schedule.Replace("DTEND;TZID=Asia/Shanghai:20301228T083000", "DURATION:PT30M")
            .Replace("DAILY;INTERVAL=10", "WEEKLY;COUNT=2");
        check((await client.ReadAsync(selected, from, until)).Events is [var first, var second] &&
            second.Start - first.Start == TimeSpan.FromDays(7) && second.End - second.Start == TimeSpan.FromMinutes(30),
            "Weekly timed duration");
        server.OriginalSeries = Schedule.Replace("DAILY;INTERVAL=10", "YEARLY");
        check((await client.ReadAsync(selected, from, until)).Events.Single().Start.Day == 28, "Yearly local projection");
        const string moved = """
            BEGIN:VEVENT
            UID:sample-rotation
            RECURRENCE-ID:20310107T000000Z
            DTSTART;VALUE=DATE:20310109
            END:VEVENT
            """;
        var exception = Schedule.Replace("END:VCALENDAR", moved + "\nEND:VCALENDAR");
        server.OriginalSeries = exception.Replace("20310107T000000Z", "20310106T000000Z");
        check((await client.ReadAsync(selected, from, until)).UnsupportedCount == 1,
            "An orphaned exception must not invent an additional occurrence");
        server.OriginalSeries = exception;
        var movedToDate = (await client.ReadAsync(selected, from, until)).Events.Single(e => e.AllDay);
        check(movedToDate.End.DateTime == movedToDate.Start.DateTime.AddDays(1),
            "A timed occurrence moved to an all-day date never inherits a partial day");
        server.OriginalSeries = Schedule.Replace("BEGIN:VEVENT", """
            BEGIN:VEVENT
            UID:sample-rotation
            STATUS:CANCELLED
            RECURRENCE-ID:20310107T000000Z
            END:VEVENT
            BEGIN:VEVENT
            """);
        check((await client.ReadAsync(selected, from, until)).Events.Count == 17,
            "A cancelled exception may precede its master");
        server.OriginalSeries = Schedule.Replace("Asia/Shanghai", "Custom/Unrecognized");
        server.Expanded = Schedule.Replace("RRULE:FREQ=DAILY;INTERVAL=10", "RECURRENCE-ID:20301228T000000Z")
            .Replace(";TZID=Asia/Shanghai:20301228T080000", ":20301228T000000Z")
            .Replace(";TZID=Asia/Shanghai:20301228T083000", ":20301228T003000Z");
        check((await client.ReadAsync(selected, from, until)).Events.Count == 1,
            "A verified server expansion can resolve a timezone unknown to the client");
        server.OriginalSeries = Schedule.Replace("温室轮值", new string('a', 257));
        server.Expanded = null;
        check((await client.ReadAsync(selected, from, until)).SkipDetails is [{ Title.Length: 129 }],
            "Bounded skip label instead of amplifying a long title");
        server.OriginalSeries = Schedule;
        server.Expanded = "";
        try { await client.ReadForSyncAsync(selected, from, until); throw new Exception("Empty expansion accepted"); }
        catch (CalDavException ex) { check(ex.Message.Contains("完整"), "Incomplete response cannot replace a snapshot"); }
        server.Expanded = null;
        server.QueryTag = "W/\"sample\"";
        check((await client.ReadAsync(selected, from, until)).SkipDetails is [{ Reason: SkipReason.Recurrence }],
            "Weak version never enables fallback");
        check(server.PutCount == 0, "Local projections never cause account writes");
    }
}
