using System.Globalization;
using System.Net;
using System.Xml.Linq;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

// RFC 4791 §9.6.5. Only the server expands the rules. No occurrence is a writable resource.
internal static partial class EventDocument
{
    private static List<List<Line>>? Components(string text, bool expanded)
    {
        var events = new List<List<Line>>();
        var stack = new Stack<string>();
        bool started = false;
        foreach (var line in Lines(text))
        {
            string? parent = stack.Count > 0 ? stack.Peek() : null;
            if (line.Name == "BEGIN")
            {
                string type = line.Value.ToUpperInvariant();
                if (parent == null)
                {
                    if (started || type != "VCALENDAR") return null;
                    started = true;
                }
                else if (type == "VEVENT" && parent == "VCALENDAR")
                {
                    if (events.Count == 512) return null;
                    events.Add([]);
                }
                else if (!(type == "VALARM" && parent == "VEVENT") && (expanded ||
                    !(type == "VTIMEZONE" && parent == "VCALENDAR" ||
                    parent == "VTIMEZONE" && type is "STANDARD" or "DAYLIGHT"))) return null;
                stack.Push(type);
            }
            else if (line.Name == "END")
            {
                if (!stack.TryPop(out var open) || open != line.Value.ToUpperInvariant()) return null;
            }
            else if (line.Name == "" || parent == null)
            {
                if (line.Raw.Length != 0) return null;
            }
            else if (parent == "VEVENT") events[^1].Add(line);
        }
        return stack.Count == 0 && started ? events : null;
    }

    private static string? One(List<Line> lines, string name)
        => lines.Where(l => l.Name == name).Take(2).ToArray() is [var entry] ? entry.Value : null;

    internal static string? SeriesUid(string text)
    {
        if (Components(text, false) is not { Count: > 0 } events ||
            !events.SelectMany(e => e).Any(l => l.Name is "RRULE" or "RDATE" or "RECURRENCE-ID")) return null;
        var uid = One(events[0], "UID");
        return !string.IsNullOrWhiteSpace(uid) && uid.Length <= 512 && events.All(e => One(e, "UID") == uid)
            ? uid : null;
    }

    internal static List<(string Key, CloudEvent Item)>? Occurrences(CloudCalendar calendar, string text,
        string uid, DateTimeOffset from, DateTimeOffset until)
    {
        if (Components(text, true) is not { Count: > 0 } events) return null;
        var results = new List<(string, CloudEvent)>();
        bool initial = false;
        var seen = new HashSet<string>();
        foreach (var fields in events)
        {
            if (One(fields, "UID") != uid || fields.Any(l => l.Name is "EXDATE" or "EXRULE" or "RDATE" or "RRULE")
                || fields.Count(l => l.Name == "STATUS") > 1) return null;
            string? key;
            var ids = fields.Where(l => l.Name == "RECURRENCE-ID").ToArray();
            if (ids.Length == 0)
            {
                if (initial) return null;
                initial = true;
                key = One(fields, "DTSTART");
            }
            else if (ids is [var id] && id.Head.ToUpperInvariant() is
                "RECURRENCE-ID" or "RECURRENCE-ID;VALUE=DATE" or "RECURRENCE-ID;VALUE=DATE-TIME")
                key = id.Value;
            else return null;
            if (key == null || !DateTime.TryParseExact(key, ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || !seen.Add(key)) return null;
            if (One(fields, "STATUS")?.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) == true) continue;
            var body = string.Join("\r\n", fields.Where(l => l.Name != "RECURRENCE-ID").Select(l => l.Raw));
            var item = SimpleEvent.Parse(calendar, $"BEGIN:VEVENT\r\n{body}\r\nEND:VEVENT");
            if (item == null || !item.AllDay && (item.Start.Offset != TimeSpan.Zero ||
                item.End.Offset != TimeSpan.Zero || fields.Any(l => l.Head.Contains(";TZID=", StringComparison.OrdinalIgnoreCase))))
                return null;
            // Server expansion may omit the master's alarms. An instance cannot establish their absence.
            if (item.Start < until && item.End > from) results.Add((key, item with { UnresolvedReminder = true }));
        }
        return results;
    }
}

public sealed partial class ICloudClient
{
    private async Task<Dictionary<Uri, string>> ExpandAsync(CloudCalendar calendar,
        Dictionary<Uri, (string Tag, string Uid)> pending, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var expanded = new Dictionary<Uri, string>();
        foreach (var batch in pending.Keys.Chunk(8))
        {
            var expand = new XElement(Cal + "expand", new XAttribute("start", SimpleEvent.Utc(from)),
                new XAttribute("end", SimpleEvent.Utc(until)));
            var request = new XElement(Cal + "calendar-multiget",
                new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(Cal + "calendar-data", expand)),
                batch.Select(uri => new XElement(Dav + "href", uri.AbsolutePath)));
            XElement[] rows;
            try { (_, rows) = await transport.ReportAsync(calendar.Address, request, null, ct); }
            catch (CalDavException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented
                or HttpStatusCode.UnsupportedMediaType) { break; }
            var expected = batch.ToHashSet();
            foreach (var row in rows)
            {
                var address = DavTransport.Child(calendar.Address, row.Element(Dav + "href")?.Value);
                var props = Properties(row).ToDictionary(p => p.Name);
                if (!expected.Remove(address) || props.GetValueOrDefault(Dav + "getetag")?.Value != pending[address].Tag)
                    throw new CalDavException("重复日程在读取期间变动，请重新读取。");
                if (props.TryGetValue(Cal + "calendar-data", out var data)) expanded.Add(address, data.Value);
            }
            if (expected.Count != 0) throw new CalDavException("服务器仅返回部分重复日程，请重新读取。");
        }
        return expanded;
    }
}
