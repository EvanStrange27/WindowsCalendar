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
                !remote.Editable && remote.Original == text, "Single display alarm retained read-only");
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
        try
        {
            EventDocument.Create("copy", Read(Add(valid)).Data, start);
            throw new Exception("Alarm was silently rewritten");
        }
        catch (ChangeRejected e) { check(e.Code == "UNSUPPORTED", "Alarm cannot be copied as an ordinary event"); }
        try
        {
            EventDocument.Create("copy", Read(Add(valid + valid)).Data, start);
            throw new Exception("Multiple alarms were lost");
        }
        catch (ChangeRejected e) { check(e.Code == "UNSUPPORTED", "Unresolved alarms cannot be rewritten"); }
    }
}
