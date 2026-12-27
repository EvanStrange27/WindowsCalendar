using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

// Keep the original physical content lines. The lossy display projection is never serialized back.
internal static partial class EventDocument
{
    internal sealed record Line(string Raw, string Head, string Name, string Value);
    private static readonly string[] Blocked = ["METHOD", "ATTENDEE", "ORGANIZER", "ATTACH", "DURATION",
        "RECURRENCE-ID", "EXDATE", "EXRULE", "RDATE", "RRULE", "X-APPLE-STRUCTURED-LOCATION",
        "X-APPLE-TRAVEL-DURATION", "CONFERENCE", "RELATED-TO", "X-ALT-DESC"];
    private static readonly string[] Single = ["DTSTART", "DTEND", "UID", "DTSTAMP", "LAST-MODIFIED",
        "SUMMARY", "DESCRIPTION", "LOCATION", "SEQUENCE", "STATUS"];

    internal static bool Strong(string value) =>
        EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag.Tag != "*" &&
        tag.ToString() == value;

    // Destructive operations cannot preserve unrecognized scheduling extensions through a patch.
    internal static bool CanDelete(RemoteItem item) =>
        item is { Editable: true, Recurring: false, Original: { } text } &&
        !item.Data.ReminderMinutes.HasValue && !item.Data.UnresolvedReminder &&
        !Lines(text).Any(line => line.Name is "METHOD" or "REQUEST-STATUS" or "PARTICIPANT" ||
            line.Name.Contains("ATTENDEE") || line.Name.Contains("ORGANIZER") ||
            line.Name.Contains("INVIT") || line.Name.Contains("SCHEDULE-"));

    internal static IEnumerable<Line> Lines(string text)
    {
        var parts = text.ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < parts.Length; i++)
        {
            int first = i;
            var line = new StringBuilder(parts[i]);
            while (i + 1 < parts.Length && parts[i + 1] is [' ' or '\t', ..])
                line.Append(parts[++i].AsSpan(1));
            var unfolded = line.ToString();
            int colon = unfolded.IndexOf(':');
            string head = colon > 0 ? unfolded[..colon] : "";
            var name = head.Split(';', 2)[0].ToUpperInvariant();
            yield return new Line(string.Join("\r\n", parts, first, i - first + 1), head, name, unfolded[(colon + 1)..]);
        }
    }

    internal static string? Decode(string? value) => value == null ? null :
        Regex.Replace(value, @"\\([nN,;\\])", m => m.Value[1] is 'n' or 'N' ? "\n" : m.Value[1..]);

    internal static string Encode(string value) => value.Replace("\\", "\\\\").ReplaceLineEndings("\\n")
        .Replace(",", "\\,").Replace(";", "\\;");

    internal static string Fold(string value)
    {
        var result = new StringBuilder();
        int width = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (width + rune.Utf8SequenceLength > 75)
            {
                result.Append("\r\n ");
                width = 1;
            }
            result.Append(rune.ToString());
            width += rune.Utf8SequenceLength;
        }
        return result.ToString();
    }

    internal static RemoteItem Read(CloudCalendar calendar, string source, string path, string tag, string text)
    {
        var item = SimpleEvent.Parse(calendar, text) ?? throw new ChangeRejected("UNSUPPORTED");
        var editable = calendar.CanWrite && Strong(tag) && Encoding.UTF8.GetByteCount(text) <= 128 * 1024 &&
            !text.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'));
        var stack = new Stack<string>();
        var values = new Dictionary<string, Line>();
        int calendars = 0, events = 0;
        foreach (var line in Lines(text))
        {
            string parent = stack.Count == 0 ? "" : stack.Peek();
            if (line.Name == "BEGIN")
            {
                var component = line.Value.ToUpperInvariant();
                editable &= (parent, component) switch
                {
                    ("", "VCALENDAR") => ++calendars == 1,
                    ("VCALENDAR", "VEVENT") => ++events == 1,
                    ("VCALENDAR", "VTIMEZONE") or ("VTIMEZONE", "STANDARD" or "DAYLIGHT") => true,
                    _ => false
                };
                stack.Push(component);
            }
            else if (line.Name == "END")
            {
                if (!stack.TryPop(out var open) || open != line.Value.ToUpperInvariant()) editable = false;
            }
            else if (line.Name.Length == 0)
            {
                if (line.Raw.Length != 0 || stack.Count != 0) editable = false;
            }
            else if (parent == "VEVENT")
            {
                if (Blocked.Contains(line.Name)) editable = false;
                if (Single.Contains(line.Name))
                {
                    if (!values.TryAdd(line.Name, line)) editable = false;
                    if (line.Name is not ("DTSTART" or "DTEND") && line.Head.Contains(';')) editable = false;
                }
            }
            else if (parent == "" || line.Name is "METHOD" or "ATTENDEE" or "ORGANIZER") editable = false;
        }
        var uid = values.GetValueOrDefault("UID")?.Value;
        editable &= calendars == 1 && events == 1 && stack.Count == 0 &&
            !string.IsNullOrWhiteSpace(uid) && uid.Length <= 512 &&
            values.ContainsKey("DTSTAMP") && !string.IsNullOrWhiteSpace(values.GetValueOrDefault("SUMMARY")?.Value);
        if (values.TryGetValue("SEQUENCE", out var sequence))
            editable &= int.TryParse(sequence.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                number is >= 0 and < int.MaxValue;
        var zone = item.AllDay ? DemoWorkspace.Zone : "UTC";
        if (values.TryGetValue("DTSTART", out var start))
        {
            var suffix = start.Head["DTSTART".Length..];
            if (values.TryGetValue("DTEND", out var end)) editable &= suffix == end.Head["DTEND".Length..];
            if (item.AllDay) editable &= suffix.Equals(";VALUE=DATE", StringComparison.OrdinalIgnoreCase);
            else if (suffix.StartsWith(";TZID=", StringComparison.OrdinalIgnoreCase))
            {
                zone = suffix[6..].Trim('"');
                editable &= Regex.IsMatch(zone, @"\A[A-Za-z0-9_+./ -]{1,128}\z");
            }
            else editable &= suffix.Length == 0;
        }
        else editable = false;
        var data = new ItemData(source, item.Title, Decode(values.GetValueOrDefault("DESCRIPTION")?.Value),
            When: new(item.Start, item.End, zone, item.AllDay), Location: Decode(values.GetValueOrDefault("LOCATION")?.Value),
            ReminderMinutes: item.ReminderMinutes, UnresolvedReminder: item.UnresolvedReminder);
        try { data.Validate(); }
        catch (ChangeRejected) { editable = false; }
        return new RemoteItem(path, tag, data, editable, text.ReplaceLineEndings("\r\n"), uid);
    }

    private static string RenderTime(EventSpan span, bool start)
    {
        string key = start ? "DTSTART" : "DTEND";
        var value = start ? span.Start : span.End;
        if (span.AllDay) return key + ";VALUE=DATE:" + value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (span.Zone == "UTC") return key + ":" + SimpleEvent.Utc(value);
        if (!Regex.IsMatch(span.Zone, @"\A[A-Za-z0-9_+./ -]{1,128}\z"))
            throw new ChangeRejected("INVALID_INPUT");
        return key + ";TZID=" + span.Zone + ":" + value.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
    }

    private static void Validate(ItemData data)
    {
        data.Validate();
        if (data.When == null || data.ReminderMinutes.HasValue || data.UnresolvedReminder ||
            data.Notes?.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) == true)
            throw new ChangeRejected("UNSUPPORTED");
    }

    internal static string Create(string uid, ItemData data, DateTimeOffset now)
    {
        Validate(data);
        if (!Regex.IsMatch(uid, @"\A[A-Za-z0-9-]{1,64}\z") || data.When is { AllDay: false, Zone: not "UTC" })
            throw new ChangeRejected("INVALID_INPUT");
        var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//WindowsCalendar//Calendar//EN",
            "BEGIN:VEVENT", "UID:" + uid, "DTSTAMP:" + SimpleEvent.Utc(now), "SEQUENCE:0",
            RenderTime(data.When!, true) };
        if (!data.When!.IsPoint) lines.Add(RenderTime(data.When, false));
        lines.Add("SUMMARY:" + Encode(data.Title));
        if (data.Notes != null) lines.Add("DESCRIPTION:" + Encode(data.Notes));
        if (data.Location != null) lines.Add("LOCATION:" + Encode(data.Location));
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines.Select(Fold)) + "\r\n";
    }

    internal static string Patch(RemoteItem latest, ItemData desired, DateTimeOffset now)
    {
        Validate(desired);
        var old = latest.Data;
        if (!latest.Editable || old.SourceId != desired.SourceId || latest.Original == null ||
            latest.UniqueId == null || !Strong(latest.Version)) throw new ChangeRejected("UNSUPPORTED");
        var replacements = new Dictionary<string, string?> { ["DTSTAMP"] = "DTSTAMP:" + SimpleEvent.Utc(now) };
        if (old.Title != desired.Title) replacements["SUMMARY"] = "SUMMARY:" + Encode(desired.Title);
        if (old.Notes != desired.Notes) replacements["DESCRIPTION"] =
            desired.Notes == null ? null : "DESCRIPTION:" + Encode(desired.Notes);
        if (old.Location != desired.Location) replacements["LOCATION"] =
            desired.Location == null ? null : "LOCATION:" + Encode(desired.Location);
        if (old.When != desired.When)
        {
            replacements["DTSTART"] = RenderTime(desired.When!, true);
            replacements["DTEND"] = desired.When!.IsPoint ? null : RenderTime(desired.When, false);
        }
        var result = new List<string>();
        bool inside = false;
        foreach (var line in Lines(latest.Original))
        {
            if (line.Name == "BEGIN" && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) inside = true;
            if (line.Name == "END" && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var addition in replacements.Values)
                    if (addition != null) result.Add(Fold(addition));
                inside = false;
            }
            if (inside && replacements.Remove(line.Name, out var replacement))
            {
                if (replacement != null) result.Add(Fold(replacement));
            }
            else if (inside && line.Name == "SEQUENCE")
                result.Add("SEQUENCE:" + (int.Parse(line.Value, CultureInfo.InvariantCulture) + 1)
                    .ToString(CultureInfo.InvariantCulture));
            else if (inside && line.Name == "LAST-MODIFIED") result.Add("LAST-MODIFIED:" + SimpleEvent.Utc(now));
            else result.Add(line.Raw);
        }
        return string.Join("\r\n", result).TrimEnd('\r', '\n') + "\r\n";
    }
}
