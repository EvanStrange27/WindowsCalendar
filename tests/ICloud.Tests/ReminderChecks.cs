using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class ReminderChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var calendar = new CloudCalendar("one", new Uri("https://caldav.icloud.com/fixture/one/"), "Work", null, true);
        var start = DateTimeOffset.UnixEpoch.AddDays(3650);
        var plain = EventDocument.Create("sample", new("one", "Review", When: new(start, start.AddHours(1), "UTC")), start);
        static string Alarm(string trigger, string action = "DISPLAY") =>
            "BEGIN:VALARM\r\nACTION:" + action + "\r\nDESCRIPTION:only within alarm\r\n" +
            trigger + "\r\nEND:VALARM\r\n";
        string Add(string alarm) => plain.Replace("END:VEVENT", alarm + "END:VEVENT");
        RemoteItem Read(string text) => EventDocument.Read(calendar, "one", "/fixture/one/sample.ics", "\"1\"", text);
        check(Read(plain).Data is { ReminderMinutes: null, UnresolvedReminder: false }, "No listed alarm");
        foreach (var (trigger, minutes) in new (string, int)[] {
            ("TRIGGER:-PT15M", 15), ("trigger;related=start:-pt1h30m", 90),
            ("TRIGGER;VALUE=DURATION;RELATED=START:-PT2H", 120), ("TRIGGER:PT0S", 0),
            ("TRIGGER:-PT0M", 0), ("TRIGGER:-PT120S", 2), ("TRIGGER:-PT672H", 40320),
            ("TRIGGER:-PT3\r\n 0M", 30), ("TRIGGER:-PT1H0M0S\r\nX-WR-ALARMUID:fixture", 60) })
        {
            string text = Add(Alarm(trigger));
            var remote = Read(text);
            var item = SimpleEvent.Parse(calendar, text)!;
            check(item.ReminderMinutes == minutes && !item.UnresolvedReminder && remote.Data.ReminderMinutes == minutes &&
                !remote.Data.UnresolvedReminder && remote.Data.Notes == null && remote.Data.Title == "Review" &&
                remote.Editable && remote.Original == text, "Single display alarm can be preserved on edit");
        }
        foreach (string value in new[] {
            "TRIGGER:-P1D", "TRIGGER:-P1W", "TRIGGER:-P1DT1H", "TRIGGER:-PT1H30S",
            "TRIGGER:-PT1S", "TRIGGER:-PT40321M", "TRIGGER:-PT999999999999999999999H",
            "TRIGGER:PT30M", "TRIGGER:-PT", "TRIGGER:-P", "TRIGGER:-PT1.5H", "TRIGGER:-PT10M ",
            "TRIGGER;RELATED=END:-PT5M", "TRIGGER;RELATED=START;RELATED=START:-PT5M",
            "TRIGGER;VALUE=DATE-TIME:20310401T003000Z", "TRIGGER;UNKNOWN=1:-PT2M",
            "TRIGGER:-PT5M\r\nREPEAT:2\r\nDURATION:PT5M", "TRIGGER:-PT5M\r\nACTION:DISPLAY",
            "TRIGGER:-PT5M\r\nTRIGGER:-PT5M", "TRIGGER:-PT5M\r\nACKNOWLEDGED:20310401T003000Z" })
        {
            var item = Read(Add(Alarm(value)));
            check(item.Data is { UnresolvedReminder: true, ReminderMinutes: null } && !item.Editable,
                "Do not approximate an unsupported, delayed or malformed trigger");
        }
        string valid = Alarm("TRIGGER:-PT5M");
        foreach (string alarm in new[] { valid + valid, Alarm("TRIGGER:-PT5M", "AUDIO"),
            Alarm("TRIGGER:-PT5M", "EMAIL"), valid.Replace("ACTION:DISPLAY\r\n", ""),
            valid.Replace("DESCRIPTION:only within alarm\r\n", "") })
            check(Read(Add(alarm)).Data is { UnresolvedReminder: true, ReminderMinutes: null },
                "Multiple, non-display or incomplete alarms require review");
        check(SimpleEvent.Parse(calendar, Add("BEGIN:VALARM\r\n" + valid + "END:VALARM\r\n")) == null &&
            SimpleEvent.Parse(calendar, Add("END:VALARM\r\n")) == null, "Reject misnested alarm");
        var one = Read(Add(valid));
        check(Read(EventDocument.Create("copy", one.Data, start)).Data == one.Data, "Explicit alarm survives creation");
        string twoText = Add(valid.Replace("END:VALARM", "X-WR-ALARMUID:kept\r\nEND:VALARM") +
            Alarm("TRIGGER:-PT1H")).Replace("END:VEVENT",
            "X-APPLE-STRUCTURED-LOCATION;X-ADDRESS=\"test:location\":geo:1,2\r\nLOCATION:旧地点\r\nEND:VEVENT");
        var two = Read(twoText);
        check(two.Editable && two.Data.Alarms().SequenceEqual([5, 60]) && EventDocument.CanDelete(two),
            "Known display alarms and structured location can be preserved");
        var updated = two.Data with { Notes = "event notes", Title = "changed" };
        var changed = EventDocument.Patch(two, updated, start);
        check(Read(changed).Data == updated && changed.Contains("X-WR-ALARMUID:kept") &&
            changed.Contains("geo:1,2") && changed.Contains("DESCRIPTION:only within alarm"),
            "Never accidentally edit the nested DESCRIPTION or UID");
        updated = (updated with { Location = "新地点", Options = updated.Options! with
            { Url = "https://example.invalid/page", TravelMinutes = 15 } }).WithAlarms(30, 5, 0);
        changed = EventDocument.Patch(two, updated, start);
        check(Read(changed).Data == updated && !changed.Contains("geo:1,2") && changed.Contains("X-WR-ALARMUID:kept"),
            "Changing a structured location removes only stale coordinates and retains the unchanged alarm");
        check(!EventDocument.Patch(Read(changed), updated.WithAlarms(), start).Contains("VALARM"),
            "Clear all three alerts explicitly");
        check(!Read(Add(valid + valid + valid + valid)).Editable &&
            !Read(Add(Alarm("TRIGGER:-PT5M", "EMAIL"))).Editable, "Unsupported alarm types stay protected");
        try
        {
            EventDocument.Create("copy", one.Data with { UnresolvedReminder = true, ReminderMinutes = null }, start);
            throw new Exception("Unresolved alarm was lost");
        }
        catch (ChangeRejected e) { check(e.Code == "UNSUPPORTED", "Unresolved alarms cannot be rewritten"); }
    }
}
