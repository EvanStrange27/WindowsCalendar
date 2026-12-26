using System.Globalization;

namespace WindowsCalendar.ICloud;

// RFC 5545 §3.3.10. Generate start times in the original calendar zone. Reject an
// unsupported rule as a whole rather than silently dropping individual constraints.
internal static class RecurrenceRule
{
    private static readonly string[] Weekdays = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    internal static IReadOnlyList<DateTime>? Generate(string rule, DateTime start, DateTime from, DateTime until,
        bool allDay, TimeZoneInfo zone, int limit)
    {
        if (from >= until || limit < 0 || allDay && start.TimeOfDay != TimeSpan.Zero ||
            rule.Length > 4096 || rule.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('=' or ',' or ';' or '+' or '-')))
            return null;
        var fields = new Dictionary<string, string>();
        foreach (var part in rule.ToUpperInvariant().Split(';'))
        {
            var pair = part.Split('=');
            if (pair.Length != 2 || pair[1].Length == 0 || !fields.TryAdd(pair[0], pair[1])) return null;
        }
        if (!fields.Remove("FREQ", out var frequency) || frequency is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
            return null;
        int interval = 1, count = int.MaxValue;
        bool counted = fields.Remove("COUNT", out var times);
        if (fields.Remove("INTERVAL", out var step) && !Positive(step, out interval) ||
            counted && (!Positive(times, out count) || fields.ContainsKey("UNTIL")))
            return null;
        DateTime last = DateTime.MaxValue;
        if (fields.Remove("UNTIL", out var end) && !DateTime.TryParseExact(end,
            allDay ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out last))
            return null;

        int weekStart = fields.Remove("WKST", out var week) ? Array.IndexOf(Weekdays, week) : 1;
        var pattern = new Pattern(frequency, weekStart);
        if (weekStart < 0 || !pattern.Read(fields)) return null;

        var startDay = DateOnly.FromDateTime(start);
        var clock = TimeOnly.FromDateTime(start);
        int first = pattern.Period(startDay);
        int final = pattern.Period(DateOnly.FromDateTime(until));
        // Always validate DTSTART. Without COUNT we can then jump directly to the query
        // period. With COUNT, prior occurrences (including later exclusions) consume it.
        int distance = Math.Max(0, pattern.Period(DateOnly.FromDateTime(from)) - first);
        int resume = counted ? first : first + distance / interval * interval;
        var results = new List<DateTime>();
        var candidates = new List<DateTime>();
        int budget = 146097; // At most one Gregorian 400-year cycle of candidate days.
        for (long period = first; period <= final; period = Math.Max(period + interval, resume))
        {
            candidates.Clear();
            var (begin, length) = pattern.Bounds((int)period);
            budget -= length;
            if (budget < 0) return null;
            for (int i = Math.Max(begin, 0); i < begin + length && i <= DateOnly.MaxValue.DayNumber; i++)
            {
                var date = DateOnly.FromDayNumber(i);
                if (!pattern.Matches(date, startDay)) continue;
                var wall = date.ToDateTime(clock);
                if (!allDay && zone.IsInvalidTime(wall)) continue;
                candidates.Add(wall);
            }
            // Position is relative to the entire interval, before clipping to DTSTART
            // or the query range. A rule inconsistent with DTSTART is undefined.
            if (period == first && !pattern.Included(candidates.IndexOf(start), candidates.Count)) return null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var wall = candidates[i];
                if (wall < start || !pattern.Included(i, candidates.Count)) continue;
                if (wall >= until) return results;
                if (wall == start || wall >= from)
                {
                    if (!allDay && zone.IsAmbiguousTime(wall)) return null;
                    if (last != DateTime.MaxValue && (allDay ? wall : TimeZoneInfo.ConvertTimeToUtc(wall, zone)) > last)
                        return wall == start ? null : results;
                }
                if (wall >= from)
                {
                    if (results.Count == limit) return null;
                    results.Add(wall);
                }
                if (--count == 0) return results;
            }
        }
        return results;
    }

    private static bool Positive(string? value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

    private static bool Numbers(string text, int max, HashSet<int> target, bool signed = true)
    {
        foreach (var part in text.Split(','))
        {
            if (!int.TryParse(part, signed ? NumberStyles.AllowLeadingSign : NumberStyles.None,
                CultureInfo.InvariantCulture, out int n) || n == 0 || n < -max || n > max || !target.Add(n))
                return false;
        }
        return true;
    }

    private sealed class Pattern(string frequency, int weekStart)
    {
        // Day number 0 is Monday. Move each week boundary to a multiple of seven.
        private readonly int shift = (8 - weekStart) % 7;
        private readonly HashSet<int> months = [], monthDays = [], positions = [];
        private readonly HashSet<(DayOfWeek Day, int Ordinal)> weekdays = [];

        internal bool Read(Dictionary<string, string> fields)
        {
            if (fields.Remove("BYMONTH", out var month) && !Numbers(month, 12, months, signed: false) ||
                fields.Remove("BYMONTHDAY", out var day) && (frequency == "WEEKLY" || !Numbers(day, 31, monthDays)) ||
                fields.Remove("BYSETPOS", out var position) && !Numbers(position, 366, positions))
                return false;
            if (fields.Remove("BYDAY", out var names))
            {
                foreach (var name in names.Split(','))
                {
                    if (name.Length is < 2 or > 5) return false;
                    int index = Array.IndexOf(Weekdays, name[^2..]);
                    int ordinal = 0;
                    if (name.Length > 2 && (frequency is "DAILY" or "WEEKLY" ||
                        !int.TryParse(name.AsSpan(0, name.Length - 2), NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture, out ordinal) || ordinal is 0 or < -53 or > 53))
                        return false;
                    if (index < 0 || !weekdays.Add(((DayOfWeek)index, ordinal))) return false;
                }
            }
            return fields.Count == 0 && (positions.Count == 0 || months.Count + monthDays.Count + weekdays.Count != 0);
        }

        internal int Period(DateOnly date) => frequency switch
        {
            "DAILY" => date.DayNumber,
            "WEEKLY" => (date.DayNumber + shift) / 7,
            "MONTHLY" => (date.Year - 1) * 12 + date.Month - 1,
            _ => date.Year - 1
        };

        internal (int StartDay, int Length) Bounds(int period) => frequency switch
        {
            "DAILY" => (period, 1),
            "WEEKLY" => (period * 7 - shift, 7),
            "MONTHLY" => (new DateOnly(period / 12 + 1, period % 12 + 1, 1).DayNumber,
                DateTime.DaysInMonth(period / 12 + 1, period % 12 + 1)),
            _ => (new DateOnly(period + 1, 1, 1).DayNumber, DateTime.IsLeapYear(period + 1) ? 366 : 365)
        };

        internal bool Included(int index, int size) => index >= 0 &&
            (positions.Count == 0 || positions.Contains(index + 1) || positions.Contains(index - size));

        internal bool Matches(DateOnly date, DateOnly start)
        {
            if (months.Count > 0 && !months.Contains(date.Month)) return false;
            int length = DateTime.DaysInMonth(date.Year, date.Month);
            if (monthDays.Count > 0 && !monthDays.Contains(date.Day) && !monthDays.Contains(date.Day - length - 1))
                return false;
            if (weekdays.Count == 0)
            {
                if (frequency == "WEEKLY") return date.DayOfWeek == start.DayOfWeek;
                if (frequency == "DAILY" || monthDays.Count > 0) return true;
                return date.Day == start.Day && (frequency != "YEARLY" || months.Count > 0 || date.Month == start.Month);
            }
            int number = date.Day;
            if (frequency == "YEARLY" && months.Count == 0)
            {
                number = date.DayOfYear;
                length = DateTime.IsLeapYear(date.Year) ? 366 : 365;
            }
            return weekdays.Contains((date.DayOfWeek, 0)) || weekdays.Contains((date.DayOfWeek, (number - 1) / 7 + 1))
                || weekdays.Contains((date.DayOfWeek, -((length - number) / 7 + 1)));
        }
    }
}
