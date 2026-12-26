using System.Text;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class EventDocumentChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var calendar = new CloudCalendar("calendar", new Uri("https://caldav.icloud.com/fixture/work/"), "Work", null, true);
        DateTimeOffset start = new(2031, 4, 1, 23, 45, 0, TimeSpan.Zero);
        var span = new EventSpan(start, start.AddMinutes(45), "UTC");
        var sample = new ItemData("source", string.Concat(Enumerable.Repeat("设计🍎", 30)) + @", \ ;",
            "line 1\nline 2\nATTENDEE:fixture", When: span, Location: @"上海, A;B\C");
        var text = EventDocument.Create("fixture-1", sample, start);
        check(text.Split("\r\n").All(line => Encoding.UTF8.GetByteCount(line) <= 75),
            "Fold long content by UTF-8 octets without splitting code points");
        RemoteItem Read(string input, string version = "\"1\"") =>
            EventDocument.Read(calendar, "source", "/fixture/work/one.ics", version, input);
        var first = Read(text);
        check(first.Editable && first.UniqueId == "fixture-1" && first.Data == sample,
            "Escaped Unicode content, multiline notes and cross-midnight");
        check(!text.Contains("\r\nATTENDEE:") && !text.Contains("VALARM"), "No property injection or implicit alarm");
        var complex = text.Replace("BEGIN:VEVENT", "BEGIN:VTIMEZONE\r\nTZID:Asia/Shanghai\r\nBEGIN:STANDARD\r\n" +
            "DTSTART:19920101T000000\r\nRRULE:FREQ=YEARLY\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\nBEGIN:VEVENT")
            .Replace("SEQUENCE:0", "SEQUENCE:7")
            .Replace("END:VEVENT", "X-FIXTURE;KEEP=TRUE:original\r\n value\r\nEND:VEVENT");
        var input = Read(complex);
        var proposal = input.Data with { Title = "changed", Notes = null };
        var updated = EventDocument.Patch(input, proposal, start.AddHours(1));
        check(updated.Contains("X-FIXTURE;KEEP=TRUE:original\r\n value\r\n") && updated.Contains("RRULE:FREQ=YEARLY") &&
            updated.Contains("SEQUENCE:8") && updated.Contains("UID:fixture-1"), "Preserve VTIMEZONE, folding and extensions");
        check(Read(updated).Data == proposal && !updated.Contains("DESCRIPTION:"), "Only change requested fields");
        var zoned = text.Replace("DTSTART:20310401T234500Z", "DTSTART;TZID=Asia/Shanghai:20310402T074500")
            .Replace("DTEND:20310402T003000Z", "DTEND;TZID=Asia/Shanghai:20310402T083000");
        var timed = Read(zoned);
        check(timed.Editable && timed.Data.When is { Zone: "Asia/Shanghai" } local && local.Start == start,
            "Keep named time zone");
        var later = timed.Data with { When = timed.Data.When! with
            { Start = timed.Data.When!.Start.AddMinutes(15), End = timed.Data.When.End.AddMinutes(15) } };
        var moved = EventDocument.Patch(timed, later, start);
        check(moved.Contains("DTSTART;TZID=Asia/Shanghai:20310402T080000") && Read(moved).Data == later,
            "Wall time in the original named zone");
        var midnight = new DateTimeOffset(new DateTime(2031, 4, 2));
        var full = sample with { When = new(midnight, midnight.AddDays(2), DemoWorkspace.Zone, true) };
        var days = EventDocument.Create("fixture-days", full, start);
        check(days.Contains("DTEND;VALUE=DATE:20310404") && Read(days).Data == full, "Exclusive all-day dates");
        foreach (var field in new[] { "ATTENDEE:fixture", "ORGANIZER:fixture", "ATTACH:fixture", "UID:duplicate",
            "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT5M\r\nEND:VALARM", "X-APPLE-STRUCTURED-LOCATION:fixture",
            "SUMMARY:duplicate", "SEQUENCE:-1", "BEGIN:OTHER\r\nEND:OTHER" })
            check(!Read(text.Replace("END:VEVENT", field + "\r\nEND:VEVENT")).Editable, "Complex fields remain read-only");
        check(!Read(text.Replace("VERSION:2.0", "METHOD:REQUEST\r\nVERSION:2.0")).Editable, "Reject scheduling methods");
        check(!Read(text, "W/\"1\"").Editable && !Read(text, "*").Editable, "Strong versions required");
        check(!Read(text.Replace("UID:fixture-1\r\n", "")).Editable, "Identity required");
        check(!Read(text.Replace("SUMMARY:", "SUMMARY;ALTREP=fixture:")).Editable, "No lossy property rewriting");
        try { EventDocument.Patch(Read(text, "W/\"1\""), proposal, start); throw new Exception("Weak ETag"); }
        catch (ChangeRejected) { check(true, "Refuse unsupported patch"); }
    }
}
