using System.Net;
using System.Xml.Linq;

namespace WindowsCalendar.ICloud;

// RFC 4791 §9.6.5. Prefer server expansion. No occurrence is a writable resource.
internal static partial class EventDocument
{
    private static List<List<Line>>? Components(string text, bool subscription = false,
        Dictionary<List<Line>, List<DisplayAlarm>>? alarms = null)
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
                    if (events.Count == (subscription ? 8192 : 512)) return null;
                    events.Add([]);
                }
                else if (!IgnoredComponent(parent, type, subscription)) return null;
                if (alarms != null && parent == "VEVENT" && type == "VALARM")
                {
                    if (!alarms.TryGetValue(events[^1], out var list)) alarms[events[^1]] = list = [];
                    if (list.Count < 4) list.Add(new DisplayAlarm());
                }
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
            else if (parent == "VALARM" && alarms != null && stack.Skip(1).FirstOrDefault() == "VEVENT")
                alarms[events[^1]][^1].Add(line.Head.Split(';'), line.Value);
            else if (subscription && parent == "VCALENDAR" && line.Name == "METHOD" &&
                line.Value.Equals("CANCEL", StringComparison.OrdinalIgnoreCase)) return null;
        }
        return stack.Count == 0 && started ? events : null;
    }

    // Feeds can mix events with tasks and journal entries. Skip their contents
    // without allowing extra components in CalDAV resources.
    private static bool IgnoredComponent(string parent, string type, bool subscription) => (parent, type) switch
    {
        ("VEVENT", "VALARM") or ("VCALENDAR", "VTIMEZONE") or ("VTIMEZONE", "STANDARD" or "DAYLIGHT") => true,
        ("VCALENDAR", "VTODO" or "VJOURNAL" or "VFREEBUSY") or ("VTODO", "VALARM") => subscription,
        _ => false
    };

    private static string? One(List<Line> lines, string name)
        => lines.Where(l => l.Name == name).Take(2).ToArray() is [var entry] ? entry.Value : null;

    internal static string? SkipTitle(string text)
    {
        // Never take a SUMMARY out of an alarm or another nested component.
        if (text.Length > 128 * 1024 || Components(text) is not { Count: > 0 } events) return null;
        var master = events.FirstOrDefault(e => e.All(l => l.Name != "RECURRENCE-ID")) ?? events[0];
        return SkipTitle(master);
    }

    private static string? SkipTitle(List<Line> fields)
    {
        var title = Decode(One(fields, "SUMMARY"))?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(title) || title.Any(char.IsControl)) return null;
        if (title.Length <= 128) return title;
        return title[..(char.IsHighSurrogate(title[127]) ? 127 : 128)] + "…";
    }

    internal static string? SeriesUid(string text)
    {
        if (Components(text) is not { Count: > 0 } events ||
            !events.SelectMany(e => e).Any(l => l.Name is "RRULE" or "RDATE" or "RECURRENCE-ID")) return null;
        var uid = One(events[0], "UID");
        return !string.IsNullOrWhiteSpace(uid) && uid.Length <= 512 && events.All(e => One(e, "UID") == uid)
            ? uid : null;
    }

    internal static List<(string Key, CloudEvent Item)>? Occurrences(CloudCalendar calendar, string original,
        string? expanded, string uid, DateTimeOffset from, DateTimeOffset until, out string? issue)
    {
        issue = "服务器展开结果的系列标识、日期或结构无法核对。";
        try
        {
            List<List<Line>>? source = null;
            if (expanded != null && expanded != original)
            {
                if (Components(expanded) is not { Count: > 0 } events ||
                    events.Any(e => One(e, "UID") != uid)) return null;
                if (!events.SelectMany(e => e).Any(IsRule))
                    return ServerInstances(calendar, events, from, until);
                // Some servers ignore expand and echo the resource. Never blend an
                // ambiguous set of expanded exceptions with newly generated dates.
                source = Components(original);
                if (source == null || !SameSchedule(source, events)) return null;
            }
            source ??= Components(original);
            return source == null ? null : LocalInstances(calendar, source, from, until, out issue);
        }
        catch (ArgumentOutOfRangeException)
        {
            issue = "重复日程的时间超出可计算范围。";
            return null;
        }
    }

    private static bool IsRule(Line l) => l.Name is "RRULE" or "EXDATE" or "RDATE" or "EXRULE";

    private static bool SameSchedule(List<List<Line>> source, List<List<Line>> echo)
    {
        static IEnumerable<string> Timing(List<Line> fields) =>
            fields.Where(l => IsRule(l) || l.Name is "DTSTART" or "DTEND" or "DURATION" or "RECURRENCE-ID" or "STATUS")
                .Select(l => l.Head + ":" + l.Value).Order(StringComparer.Ordinal);
        return source.Count == echo.Count && source.Zip(echo).All(e => Timing(e.First).SequenceEqual(Timing(e.Second)));
    }

    private static List<(string Key, CloudEvent Item)>? ServerInstances(CloudCalendar calendar,
        List<List<Line>> events, DateTimeOffset from, DateTimeOffset until)
    {
        var results = new List<(string, CloudEvent)>();
        bool initial = false;
        var seen = new HashSet<string>();
        foreach (var fields in events)
        {
            if (fields.Count(l => l.Name == "STATUS") > 1) return null;
            var keyField = fields.Any(l => l.Name == "RECURRENCE-ID") ? "RECURRENCE-ID" : "DTSTART";
            if (keyField == "DTSTART")
            {
                if (initial) return null;
                initial = true;
            }
            if (DateField(fields, keyField) is not { } id || !seen.Add(id.Key)) return null;
            if (Cancelled(fields)) continue;
            if (ReadInstance(calendar, fields) is not { } item) return null;
            if (Core.EventSpan.Intersects(item.Start, item.End, from, until)) results.Add((id.Key, item));
        }
        return results;
    }
}

public sealed partial class ICloudClient
{
    private sealed record SeriesResource(string Tag, string Uid, string Original);

    private async Task<Dictionary<Uri, string?>> ExpandAsync(CloudCalendar calendar,
        Dictionary<Uri, SeriesResource> pending, DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var expanded = new Dictionary<Uri, string?>();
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
                or HttpStatusCode.UnsupportedMediaType)
            {
                // Only an explicitly unsupported request permits a local calculation.
                // Missing data on a successful multistatus response is never equivalent.
                foreach (var address in batch) expanded.Add(address, null);
                continue;
            }
            var expected = batch.ToHashSet();
            foreach (var row in rows)
            {
                var address = DavTransport.Child(calendar.Address, row.Element(Dav + "href")?.Value);
                var props = Properties(row).ToDictionary(p => p.Name);
                if (!expected.Remove(address) || props.GetValueOrDefault(Dav + "getetag")?.Value != pending[address].Tag)
                    throw new CalDavException("重复日程在读取期间变动，请重新读取。");
                if (!props.TryGetValue(Cal + "calendar-data", out var data) || string.IsNullOrWhiteSpace(data.Value))
                    throw new CalDavException("服务器未返回完整的重复日程内容，请重新读取。");
                expanded.Add(address, data.Value);
            }
            if (expected.Count != 0) throw new CalDavException("服务器仅返回部分重复日程，请重新读取。");
        }
        return expanded;
    }
}
