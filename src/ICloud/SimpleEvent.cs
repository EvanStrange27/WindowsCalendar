using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.ICloud;

// Read-only projection for P0. Never serialize this projection back into a calendar object.
internal static class SimpleEvent
{
    internal static string Utc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    internal static CloudEvent? Parse(CloudCalendar calendar, string text)
    {
        var lines = Regex.Replace(text, @"\r?\n[ \t]", "").ReplaceLineEndings("\n").Split('\n');
        string? title = null;
        DateTimeOffset? start = null, end = null;
        bool? allDay = null;
        bool seen = false, inside = false, inAlarm = false;
        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (seen) return null;
                seen = inside = true;
            }
            if (!inside) continue;
            int colon = line.IndexOf(':');
            if (colon < 1) return null;
            var fields = line[..colon].Split(';');
            var value = line[(colon + 1)..];
            if (line.Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase)) inAlarm = true;
            if (line.Equals("END:VALARM", StringComparison.OrdinalIgnoreCase)) inAlarm = false;
            if (inAlarm) continue;
            switch (fields[0].ToUpperInvariant())
            {
                case "END" when value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase):
                    inside = false;
                    break;
                case "RRULE" or "EXRULE" or "RDATE" or "EXDATE" or "RECURRENCE-ID":
                case "STATUS" when value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase):
                    return null;
                case "SUMMARY":
                    title = Regex.Replace(value, @"\\([nN,;\\])", match =>
                        match.Value[1] is 'n' or 'N' ? "\n" : match.Value[1..]);
                    break;
                case "DTSTART" or "DTEND":
                    var isDate = fields.Contains("VALUE=DATE", StringComparer.OrdinalIgnoreCase);
                    if (allDay.HasValue && allDay != isDate) return null;
                    allDay = isDate;
                    var instant = ParseTime(value, fields, isDate);
                    if (instant is null) return null;
                    if (fields[0].Equals("DTSTART", StringComparison.OrdinalIgnoreCase))
                    {
                        if (start.HasValue) return null;
                        start = instant;
                    }
                    else
                    {
                        if (end.HasValue) return null;
                        end = instant;
                    }
                    break;
            }
        }
        if (inside || start is null || end is null || start >= end)
            return null;
        return new CloudEvent(calendar, string.IsNullOrWhiteSpace(title) ? "无标题" : title,
            start.Value, end.Value, allDay == true);
    }

    private static DateTimeOffset? ParseTime(string value, string[] fields, bool isDate)
    {
        var utc = !isDate && value.EndsWith('Z');
        var format = isDate ? "yyyyMMdd" : utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss";
        if (!DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
            return null;
        var zoneName = fields.FirstOrDefault(
            f => f.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
        if (utc) return zoneName is null ? new DateTimeOffset(wall, TimeSpan.Zero) : null;
        var zone = TimeZoneInfo.Local;
        if (!isDate && (zoneName is null || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out zone)))
            return null;
        if (zone.IsAmbiguousTime(wall) || zone.IsInvalidTime(wall))
            return null;
        try { return new DateTimeOffset(wall, zone.GetUtcOffset(wall)); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
