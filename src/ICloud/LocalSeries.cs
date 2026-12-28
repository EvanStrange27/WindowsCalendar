using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

internal static partial class EventDocument
{
    private static List<(string Key, CloudEvent Item)>? LocalInstances(CloudCalendar calendar,
        List<List<Line>> events, DateTimeOffset from, DateTimeOffset until, out string? issue,
        AppleHolidayCalendar? holidays = null)
    {
        issue = "重复系列的主日程、时区或时长无法确认。";
        if (events.Where(e => e.All(l => l.Name != "RECURRENCE-ID")).ToArray() is not [var master] ||
            events.Any(e => e.Count(l => l.Name == "STATUS") > 1 || e.Count(l => l.Name == "SUMMARY") > 1) ||
            DateField(master, "DTSTART") is not { } first || EventLength(master, first, null) is not { } length)
            return null;
        if (Cancelled(master)) return [];

        issue = "服务器未展开，本地无法完整计算这条重复规则或次数超限。";
        if (master.Any(l => l.Name == "EXRULE" || l.Name == "RRULE" && l.Head.Contains(';')) ||
            master.Count(l => l.Name == "RRULE") > 1) return null;
        var starts = new Dictionary<string, SeriesDate> { [first.Key] = first };
        var rule = One(master, "RRULE");
        if (rule != null)
        {
            // Include occurrences that start before the window and run into it.
            // Exact clipping below also accounts for a zone offset change near the edge.
            var lower = TimeZoneInfo.ConvertTime(from, first.Zone).DateTime.Subtract(length.Elapsed)
                .AddDays(-length.Days - 1);
            var upper = TimeZoneInfo.ConvertTime(until, first.Zone).DateTime.AddDays(1);
            var dates = RecurrenceRule.Generate(rule, first.Value.DateTime, lower, upper, first.AllDay, first.Zone, 514);
            if (dates == null) return null;
            foreach (var wall in dates)
            {
                if (InZone(wall, first.Zone, first.AllDay) is not { } date) return null;
                starts[date.Key] = date;
            }
        }
        var excluded = new HashSet<string>();
        int dateCount = 0;
        foreach (var field in master.Where(l => l.Name is "RDATE" or "EXDATE"))
        {
            foreach (string value in field.Value.Split(','))
            {
                if (++dateCount > 1024 || ParseDate(field, value) is not { } date || date.AllDay != first.AllDay)
                    return null;
                if (field.Name == "RDATE") starts[date.Key] = date;
                else excluded.Add(date.Key);
            }
        }

        issue = "无法核对单次改期、排除日期或取消记录。";
        var title = Decode(One(master, "SUMMARY"));
        var uid = One(master, "UID");
        if (title?.Length > 256)
        {
            issue = "重复日程标题超过 256 个字符。";
            return null;
        }
        var results = new List<(string Key, CloudEvent Item)>();
        var overrides = new HashSet<string>();
        int outsideChecks = 0;
        foreach (var fields in events.Where(e => e != master))
        {
            if (fields.Any(IsRule) || DateField(fields, "RECURRENCE-ID") is not { } id ||
                id.AllDay != first.AllDay || !overrides.Add(id.Key)) return null;
            // Always suppress the original slot, even if the replacement moved out of range.
            bool known = starts.Remove(id.Key);
            if (Cancelled(fields)) continue;
            if (ReadInstance(calendar, fields, title, length, first.AllDay) is not { } moved) return null;
            if (!Core.EventSpan.Intersects(moved.Start, moved.End, from, until)) continue;
            if (!known)
            {
                // An exception can move into the window from a much older date. Verify
                // that exact original slot without expanding every intervening date.
                var wall = TimeZoneInfo.ConvertTime(id.Value, first.Zone).DateTime;
                if (rule == null || ++outsideChecks > 16 ||
                    RecurrenceRule.Generate(rule, first.Value.DateTime, wall, wall.AddTicks(1),
                        first.AllDay, first.Zone, 1) is not [_]) return null;
            }
            results.Add((id.Key, TagHoliday(moved, holidays, fields)));
        }
        foreach (var (key, date) in starts)
        {
            if (excluded.Contains(key)) continue;
            if (Instance(calendar, date, length, title, uid) is not { } item) return null;
            if (Core.EventSpan.Intersects(item.Start, item.End, from, until)) results.Add((key, TagHoliday(item, holidays, master)));
        }
        issue = "重复系列超过 512 次显示上限。";
        return results.Count <= 512 ? results : null;
    }
}
