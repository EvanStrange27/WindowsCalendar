using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class SeriesChecks
{
    private const string Series = """
        BEGIN:VCALENDAR
        VERSION:2.0
        BEGIN:VEVENT
        UID:meeting
        SUMMARY:First
        DTSTART:20310102T080000Z
        DTEND:20310102T093000Z
        END:VEVENT
        BEGIN:VEVENT
        UID:meeting
        RECURRENCE-ID:20310103T080000Z
        SUMMARY:Moved
        DTSTART:20310103T100000Z
        DTEND:20310103T113000Z
        ORGANIZER:fixture
        BEGIN:VALARM
        DESCRIPTION:do not display
        END:VALARM
        BEGIN:VALARM
        SUMMARY:do not display
        END:VALARM
        END:VEVENT
        BEGIN:VEVENT
        UID:meeting
        RECURRENCE-ID:20310104T080000Z
        STATUS:CANCELLED
        END:VEVENT
        BEGIN:VEVENT
        UID:meeting
        RECURRENCE-ID:20310105T080000Z
        DTSTART:20310111T000000Z
        DTEND:20310111T010000Z
        END:VEVENT
        END:VCALENDAR
        """;

    internal static async Task Run(Action<bool, string> check)
    {
        var server = new FakeServer { Expanded = Series };
        using var client = new ICloudClient("sample", "fixture", false, server);
        var catalog = await client.DiscoverAsync();
        var calendar = catalog.Single(c => c.Name == "生活");
        var selected = new CalendarSelection([calendar]);
        var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var until = from.AddDays(10);
        var source = new SourceBinding("source", SourceKind.ICloud, calendar.Id, calendar.Name);
        Task<CalendarSnapshot> Read() => client.ReadForSyncAsync(selected, from, until);
        var display = await client.ReadAsync(selected, from, until);
        check(server.ExpansionRange == "20310101T000000Z/20310111T000000Z", "Bounded server expansion");
        check(display.Events.Select(e => e.Title).SequenceEqual(["First", "Moved"]) &&
            display.Events[1].Start == from.AddDays(2).AddHours(10) && display.UnsupportedCount == 0,
            "Initial, moved, cancelled, exclusive end and alarm isolation");
        check(display.Events.All(e => e.SeriesId == "meeting"),
            "Server instances retain one series identity across title and time changes");
        var tracked = (await Read()).ForSync(source);
        check(tracked.Count == 2 && tracked.Select(e => e.Id).Distinct().Count() == 2 &&
            tracked.All(e => !e.Editable && e.Data.Notes == null && e.Original == null &&
                e.Data.UnresolvedReminder), "No editable expansion or guessed series reminder");
        server.Expanded = Series.Replace("T100000Z", "T101500Z");
        server.QueryTag = "\"next\"";
        var moved = (await Read()).ForSync(source).Single(e => e.Data.Title == "Moved");
        check(moved.Id == tracked.Single(e => e.Data.Title == "Moved").Id &&
            moved.Data.When!.Start.Minute == 15, "Identity survives a move");
        server.Expanded = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:meeting
            RECURRENCE-ID;VALUE=DATE:20310103
            DTSTART;VALUE=DATE:20310103
            DTEND;VALUE=DATE:20310105
            SUMMARY:Two days
            END:VEVENT
            END:VCALENDAR
            """;
        var allDay = (await Read()).Events.Single();
        check(allDay.AllDay && allDay.Start.Day == 3 && allDay.End.Day == 5, "All-day exclusive end retained");
        foreach (var broken in new[] { Series.Replace("UID:meeting", "UID:other"),
            Series.Replace("20310103T080000Z", "20310102T080000Z"),
            Series.Replace("SUMMARY:First", "RRULE:FREQ=DAILY"),
            Series.Replace("END:VCALENDAR", ""), Series.Replace("RECURRENCE-ID:", "X-ID:"),
            Series.Replace("20310103T080000Z", "invalid") })
        {
            server.Expanded = broken;
            var invalid = await Read();
            check(invalid.Events.Count == 0 && invalid.SkipCounts[SkipReason.Recurrence] == 1,
                "Malformed or ambiguous series skipped as a whole");
        }
        server.Expanded = Series;
        server.ExpandedTag = "\"stale\"";
        try { await Read(); throw new Exception("Stale expansion accepted"); }
        catch (CalDavException) { check(true, "Recheck the ETag of every series"); }
        server.ExpandedTag = null;
        server.ExpansionError = HttpStatusCode.NotImplemented;
        var partial = await client.ReadAsync(new CalendarSelection([calendar, CalendarSelection.SuggestDefault(catalog)!]),
            from, until);
        check(partial.Events.Count == 10 && partial.Events.Count(e => e.Recurring) == 9 &&
            partial.UnsupportedCount == 0, "501 expands locally alongside ordinary events");
        check(partial.Events.All(e => e.SeriesId == (e.Recurring ? "meeting" : null)),
            "Only recurring events carry a list grouping key after local expansion");
        server.ExpansionError = HttpStatusCode.TooManyRequests;
        try { await Read(); throw new Exception("Ignored rate limit"); }
        catch (CalDavException error) { check(error.Retryable, "Respect throttling"); }
        check(server.PutCount == 0, "Series display never sends a write");
    }
}
