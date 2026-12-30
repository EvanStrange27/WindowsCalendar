using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.ICloud;

internal static partial class EventDocument
{
    // Instance IDs must survive a change between server UTC and local TZID expansion.
    private sealed record SeriesDate(DateTimeOffset Value, TimeZoneInfo Zone, bool AllDay)
    {
        internal string Key => AllDay ? Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : SimpleEvent.Utc(Value);
    }

    private static SeriesDate? DateField(List<Line> fields, string name) =>
        fields.Where(l => l.Name == name).Take(2).ToArray() is [var line] ? ParseDate(line, line.Value) : null;

    private static SeriesDate? ParseDate(Line line, string value)
    {
        string? type = null, tzid = null;
        foreach (var arg in line.Head.Split(';').Skip(1))
        {
            if (arg.StartsWith("VALUE=", StringComparison.OrdinalIgnoreCase) && type == null)
                type = arg[6..].ToUpperInvariant();
            else if (arg.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase) && tzid == null)
                tzid = arg[5..].Trim('"');
            else return null; // Includes RANGE=THISANDFUTURE.
        }

        bool date = type == "DATE" || type == null && value.Length == 8;
        bool utc = value.EndsWith('Z');
        if (type is not (null or "DATE" or "DATE-TIME") || (date || utc) && tzid != null) return null;
        var format = date ? "yyyyMMdd" : utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss";
        if (!DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            return null;
        var zone = date ? TimeZoneInfo.Local : TimeZoneInfo.Utc;
        if (!date && !utc && (tzid is not { Length: > 0 and <= 128 } ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(tzid, out zone))) return null;
        return InZone(wall, zone, date);
    }

    private static SeriesDate? InZone(DateTime wall, TimeZoneInfo zone, bool date)
    {
        if (zone.IsInvalidTime(wall) || zone.IsAmbiguousTime(wall)) return null;
        return new(new DateTimeOffset(wall, zone.GetUtcOffset(wall)), zone, date);
    }

    // DTEND fixes elapsed time for timed series. DURATION adds calendar days before elapsed hours.
    private readonly record struct Length(int Days, TimeSpan Elapsed)
    {
        internal DateTimeOffset? End(SeriesDate start)
        {
            var day = Days == 0 ? start : InZone(start.Value.DateTime.AddDays(Days), start.Zone, start.AllDay);
            return day == null ? null : TimeZoneInfo.ConvertTime(day.Value.Add(Elapsed), start.Zone);
        }
    }

    private static readonly Regex PeriodLength = new(
        @"\A\+?P(?:(?<w>[0-9]{1,5})W|(?:(?<d>[0-9]{1,5})D)?(?:T(?:(?<h>[0-9]{1,6})H)?(?:(?<m>[0-9]{1,7})M)?(?:(?<s>[0-9]{1,8})S)?)?)\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static Length? EventLength(List<Line> fields, SeriesDate start, Length? inherited)
    {
        if (fields.Any(l => l.Name == "DTEND"))
        {
            if (fields.Any(l => l.Name == "DURATION") || DateField(fields, "DTEND") is not { } end ||
                end.AllDay != start.AllDay || end.Value <= start.Value) return null;
            return start.AllDay ? new((end.Value.Date - start.Value.Date).Days, TimeSpan.Zero)
                : new(0, end.Value - start.Value);
        }
        if (!fields.Any(l => l.Name == "DURATION"))
            return inherited ?? (start.AllDay ? new Length(1, TimeSpan.Zero) : new Length(0, TimeSpan.Zero));
        if (One(fields, "DURATION") is not { } text || text.EndsWith('T') || text.EndsWith('t')) return null;
        var match = PeriodLength.Match(text);
        if (!match.Success) return null;
        int Part(string key) => match.Groups[key].Success
            ? int.Parse(match.Groups[key].Value, CultureInfo.InvariantCulture) : 0;
        int days = Part("d") + 7 * Part("w");
        long seconds = Part("h") * 3600L + Part("m") * 60L + Part("s");
        if (days == 0 && seconds == 0 || start.AllDay && text.Contains('T', StringComparison.OrdinalIgnoreCase))
            return null;
        return new(days, TimeSpan.FromSeconds(seconds));
    }

    internal static DateTimeOffset? DurationEnd(string text)
    {
        try
        {
            if (Components(text) is not [var fields] || DateField(fields, "DTSTART") is not { } start ||
                fields.Any(l => l.Name == "DURATION" && l.Head.Contains(';'))) return null;
            // An ordinary timed event can spell out its zero duration without
            // supplying a DTEND. Keep series, all-day and explicit end checks strict.
            if (!start.AllDay && !fields.Any(l => l.Name == "DTEND") && One(fields, "DURATION") == "PT0S")
                return start.Value;
            return EventLength(fields, start, null)?.End(start);
        }
        catch (Exception e) when (e is OverflowException or ArgumentException) { return null; }
    }

    private static bool Cancelled(List<Line> fields) =>
        One(fields, "STATUS")?.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) == true;

    private static CloudEvent? ReadInstance(CloudCalendar calendar, List<Line> fields,
        string? inheritedTitle = null, Length? inheritedLength = null, bool? inheritedAllDay = null)
    {
        if (DateField(fields, "DTSTART") is not { } start ||
            EventLength(fields, start, start.AllDay == inheritedAllDay ? inheritedLength : null) is not { } length)
            return null;
        var title = Decode(One(fields, "SUMMARY")) ?? inheritedTitle;
        return Instance(calendar, start, length, title, One(fields, "UID"));
    }

    private static CloudEvent? Instance(CloudCalendar calendar, SeriesDate start, Length length, string? title,
        string? uid)
    {
        if (title?.Length > 256 || length.End(start) is not { } end || end < start.Value) return null;
        // An expanded instance cannot prove that the original has no alarms.
        return new CloudEvent(calendar, string.IsNullOrWhiteSpace(title) ? "无标题" : title,
            start.Value, end, start.AllDay, UnresolvedReminder: true, Recurring: true)
            { SeriesZone = start.Zone.Id, SeriesId = uid };
    }
}
