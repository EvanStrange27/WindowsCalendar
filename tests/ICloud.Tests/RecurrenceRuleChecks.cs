using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class RecurrenceRuleChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var start = new DateTime(2030, 1, 1, 9, 15, 0); // Tuesday
        IReadOnlyList<DateTime>? Read(string rule, DateTime? anchor = null, DateTime? from = null,
            DateTime? until = null, bool allDay = false, TimeZoneInfo? zone = null, int limit = 512)
        {
            var first = anchor ?? start;
            return RecurrenceRule.Generate(rule, first, from ?? first, until ?? first.AddYears(1),
                allDay, zone ?? TimeZoneInfo.Utc, limit);
        }

        check(Read("interval=10;freq=daily", from: start.AddDays(20), until: start.AddDays(40))!
            .SequenceEqual([start.AddDays(20), start.AddDays(30)]), "Interval anchored before a half-open window");
        check(Read("FREQ=DAILY;INTERVAL=10;COUNT=3", from: start.AddDays(20))!.SequenceEqual([start.AddDays(20)]) &&
            Read("FREQ=DAILY;COUNT=2", from: start.AddDays(2))!.Count == 0, "Earlier starts consume COUNT");
        check(Read("FREQ=DAILY;UNTIL=20300103", start.Date, allDay: true)!.Count == 3, "Inclusive DATE boundary");
        var east = TimeZoneInfo.CreateCustomTimeZone("Fixture", TimeSpan.FromHours(8), "Fixture", "Fixture");
        check(Read("FREQ=DAILY;UNTIL=20300103T011500Z", zone: east)!.Count == 3 &&
            Read("FREQ=DAILY;UNTIL=20300103T011459Z", zone: east)!.Count == 2, "UTC UNTIL respects local zone");
        check(Read("FREQ=DAILY;BYDAY=TU,TH;COUNT=3")!.SequenceEqual([start, start.AddDays(2), start.AddDays(7)]),
            "Daily filter by weekday");
        const string twoWeeks = "FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=SU,TU";
        check(Read(twoWeeks)!.SequenceEqual([start, start.AddDays(5), start.AddDays(14), start.AddDays(19)]) &&
            Read(twoWeeks + ";WKST=SU")!.SequenceEqual([start, start.AddDays(12), start.AddDays(14), start.AddDays(26)]),
            "Week boundaries and multiple weekdays");
        check(Read("FREQ=WEEKLY;INTERVAL=3;COUNT=2")!.SequenceEqual([start, start.AddDays(21)]),
            "Weekly default weekday");

        var last = start.AddDays(30);
        check(Read("FREQ=MONTHLY;COUNT=3", last)!.SequenceEqual([last, last.AddMonths(2), last.AddMonths(4)]),
            "No clamping into shorter months");
        check(Read("FREQ=MONTHLY;BYMONTHDAY=-1,15;COUNT=3", last)!
            .SequenceEqual([last, start.AddMonths(1).AddDays(14), last.AddMonths(1)]), "Month days from both ends");
        check(Read("FREQ=MONTHLY;INTERVAL=2;BYDAY=+1TU;COUNT=3")!
            .SequenceEqual([start, start.AddMonths(2).AddDays(4), start.AddMonths(4).AddDays(6)]),
            "First Tuesday in every second month");
        check(Read("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1;COUNT=3", last)!
            .SequenceEqual([last, last.AddMonths(1), last.AddMonths(2).AddDays(-2)]),
            "Last working day uses the full month even if DTSTART falls midweek");
        var leap = new DateTime(2032, 2, 29);
        check(Read("FREQ=YEARLY;COUNT=2", leap, until: leap.AddYears(8), allDay: true)!
            .SequenceEqual([leap, leap.AddYears(4)]), "Leap birthdays skip common years");
        check(Read("FREQ=YEARLY;INTERVAL=2;BYMONTH=1,6;BYDAY=1TU;COUNT=3", until: start.AddYears(3))!
            .SequenceEqual([start, start.AddMonths(5).AddDays(3), start.AddYears(2).AddDays(5)]),
            "Yearly ordinal constrained to selected months");
        var december = new DateTime(2030, 12, 31);
        check(Read("FREQ=YEARLY;BYDAY=-1TU;COUNT=2", december, until: december.AddYears(2), allDay: true)!
            .SequenceEqual([december, new DateTime(2031, 12, 30)]), "Last Tuesday of each year");

        static TimeZoneInfo.TransitionTime AtTwo(int month, int day) =>
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), month, day);
        var change = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2030, 1, 1),
            new DateTime(2030, 12, 31), TimeSpan.FromHours(1), AtTwo(3, 10), AtTwo(11, 3));
        var pacific = TimeZoneInfo.CreateCustomTimeZone("Fixture DST", TimeSpan.FromHours(-8),
            "Fixture DST", "Standard", "Daylight", [change]);
        var spring = new DateTime(2030, 3, 9, 2, 30, 0);
        check(Read("FREQ=DAILY;COUNT=2", spring, zone: pacific)!.SequenceEqual([spring, spring.AddDays(2)]),
            "DST gap does not consume COUNT");
        var noon = new DateTime(2030, 3, 9, 12, 0, 0);
        check(Read("FREQ=DAILY;UNTIL=20300310T190000Z", noon, zone: pacific)!
            .SequenceEqual([noon, noon.AddDays(1)]), "Wall clock preserved across DST");
        check(Read("FREQ=DAILY;COUNT=2", new DateTime(2030, 11, 2, 1, 30, 0), zone: pacific) == null,
            "Ambiguous offset is never inferred");

        check(Read("FREQ=DAILY", DateTime.MinValue, start.Date, start.Date.AddDays(3))!.Count == 3,
            "Seek to current window for an ancient unbounded series");
        check(Read("FREQ=DAILY;COUNT=5", limit: 4) == null && Read("FREQ=DAILY;COUNT=4", limit: 4)!.Count == 4,
            "Never truncate to the caller limit");
        check(Read("FREQ=YEARLY;INTERVAL=2147483647", new DateTime(9999, 12, 31), until: DateTime.MaxValue)!
            .Count == 1, "Large interval cannot overflow into a new period");
        var firstMonday = new DateTime(2024, 1, 1);
        check(Read("FREQ=YEARLY;BYWEEKNO=1;BYDAY=MO;COUNT=3", firstMonday, until: new DateTime(2026, 2, 1), allDay: true)!
            .SequenceEqual([firstMonday, new DateTime(2024, 12, 30), new DateTime(2025, 12, 29)]),
            "Numbered weeks extend into the preceding calendar year");
        check(Read("FREQ=YEARLY;BYYEARDAY=1,-1;COUNT=3", firstMonday, until: new DateTime(2026, 1, 1), allDay: true)!
            .SequenceEqual([firstMonday, new DateTime(2024, 12, 31), new DateTime(2025, 1, 1)]),
            "Forward and reverse day of year cross a leap day");
        check(Read("FREQ=DAILY;BYHOUR=17,9;BYMINUTE=0,15;COUNT=4")!.SequenceEqual(
            [start, start.AddHours(7).AddMinutes(45), start.AddHours(8), start.AddDays(1).AddMinutes(-15)]),
            "Time selectors are sorted, combined and clipped at DTSTART");
        check(Read("FREQ=DAILY;BYHOUR=6,9;BYSETPOS=-1;COUNT=2")!.SequenceEqual([start, start.AddDays(1)]),
            "BYSETPOS is applied after time expansion");
        check(Read("FREQ=DAILY;BYSECOND=0", start.Date, allDay: true) == null &&
            Read("FREQ=DAILY;BYMINUTE=15,60") == null, "No time selectors for dates or out of range times");
        foreach (var bad in new[] { "FREQ=YEARLY;BYWEEKNO=1;BYDAY=1MO", "FREQ=MONTHLY;BYYEARDAY=1",
            "FREQ=WEEKLY;BYWEEKNO=1", "", "FREQ=HOURLY", "FREQ=DAILY;COUNT=-1", "FREQ=DAILY;COUNT=0",
            "FREQ=DAILY;INTERVAL=0", "FREQ=DAILY;INTERVAL=999999999999", "FREQ=DAILY;FREQ=WEEKLY",
            "FREQ=DAILY;UNTIL=20300103T000000Z;COUNT=2", "FREQ=DAILY;UNTIL=20300103", "FREQ=WEEKLY;BYDAY=2TU",
            "FREQ=DAILY;UNTIL=20300229T000000Z", "FREQ=WEEKLY;BYMONTHDAY=1", "FREQ=WEEKLY;BYDAY=FR",
            "FREQ=MONTHLY;BYDAY=0TU", "FREQ=MONTHLY;BYDAY=TU,TU", "FREQ=MONTHLY;BYSETPOS=1",
            "FREQ=MONTHLY;BYMONTHDAY=0", "FREQ=YEARLY;BYMONTH=0", "FREQ=DAILY;WKST=XX",
            "FREQ=DAILY;BYHOUR=1", "FREQ=DAILY;X-UNKNOWN=1", "FREQ=DAILY;" + new string('X', 4096) })
            check(Read(bad) == null, "Invalid, mismatched or unsupported rule");
    }
}
