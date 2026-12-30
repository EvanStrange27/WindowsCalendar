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
    private static readonly string[] Blocked = ["METHOD", "ATTENDEE", "ORGANIZER",
        "RECURRENCE-ID", "EXDATE", "EXRULE", "RDATE", "RRULE", "CONFERENCE", "RELATED-TO", "X-ALT-DESC"];
    private static readonly string[] Single = ["DTSTART", "DTEND", "UID", "DTSTAMP", "LAST-MODIFIED",
        "SUMMARY", "DESCRIPTION", "LOCATION", "SEQUENCE", "STATUS", "URL", "X-APPLE-TRAVEL-DURATION", "X-APPLE-STRUCTURED-LOCATION"];

    internal static bool Strong(string value) =>
        EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag.Tag != "*" &&
        tag.ToString() == value;

    // Destructive operations cannot preserve unrecognized scheduling extensions through a patch.
    internal static bool CanDelete(RemoteItem item) =>
        item is { Editable: true, Recurring: false, Original: { } text } &&
        (!item.Data.UnresolvedReminder || item.Data.Options?.First != null) &&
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
            int colon = 0;
            bool quoted = false;
            for (; colon < unfolded.Length; colon++)
            {
                if (unfolded[colon] == '"') quoted = !quoted;
                if (!quoted && unfolded[colon] == ':') break;
            }
            if (colon == unfolded.Length) colon = -1;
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
        var editable = calendar.CanWrite && Strong(tag) && Encoding.UTF8.GetByteCount(text) <= 128 * 1024;
        var stack = new Stack<string>();
        var values = new Dictionary<string, Line>();
        int calendars = 0, events = 0;
        var alarms = new List<DisplayAlarm>();
        var attachments = new List<Line>();
        foreach (var line in Lines(text))
        {
            if (BadControls(line)) editable = false;
            string parent = stack.Count == 0 ? "" : stack.Peek();
            if (line.Name == "BEGIN")
            {
                var component = line.Value.ToUpperInvariant();
                if (component == "VALARM") alarms.Add(new DisplayAlarm());
                editable &= (parent, component) switch
                {
                    ("", "VCALENDAR") => ++calendars == 1,
                    ("VCALENDAR", "VEVENT") => ++events == 1,
                    ("VEVENT", "VALARM") => alarms.Count <= 3,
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
            else if (parent == "VALARM")
                alarms[^1].Add(line.Head.Split(';'), line.Value);
            else if (parent == "VEVENT")
            {
                if (line.Name == "ATTACH") attachments.Add(line);
                if (Blocked.Contains(line.Name)) editable = false;
                if (Single.Contains(line.Name))
                {
                    if (!values.TryAdd(line.Name, line)) editable = false;
                    if (line.Name is not ("DTSTART" or "DTEND" or "X-APPLE-STRUCTURED-LOCATION") &&
                        line.Head.Contains(';') && !(line.Name == "URL" &&
                        line.Head.Equals("URL;VALUE=URI", StringComparison.OrdinalIgnoreCase))) editable = false;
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
        var location = values.GetValueOrDefault("X-APPLE-STRUCTURED-LOCATION")?.Value;
        if (location != null) editable &= location.StartsWith("geo:", StringComparison.OrdinalIgnoreCase) &&
            values.ContainsKey("LOCATION");
        var url = values.GetValueOrDefault("URL")?.Value;
        int? travel = null;
        if (values.TryGetValue("X-APPLE-TRAVEL-DURATION", out var duration))
        {
            try
            {
                var time = System.Xml.XmlConvert.ToTimeSpan(duration.Value);
                if (time.Ticks % TimeSpan.TicksPerMinute == 0 && time.TotalMinutes is >= 1 and <= 10080)
                    travel = (int)time.TotalMinutes;
                else editable = false;
            }
            catch (Exception ex) when (ex is FormatException or OverflowException) { editable = false; }
        }
        var files = ReadFiles(attachments, out bool validFiles);
        editable &= validFiles;
        var data = new ItemData(source, item.Title, Decode(values.GetValueOrDefault("DESCRIPTION")?.Value),
            When: new(item.Start, item.End, zone, item.AllDay), Location: Decode(values.GetValueOrDefault("LOCATION")?.Value),
            ReminderMinutes: item.ReminderMinutes, UnresolvedReminder: item.UnresolvedReminder,
            Options: new CalendarOptions(url, travel, Attachments: files).Compact());
        if (alarms.Count is > 0 and <= 3 && alarms.All(a => a.Minutes != null))
            data = data.WithAlarms(alarms.Select(a => a.Minutes!.Value).ToArray());
        else if (alarms.Count != 0) editable = false;
        if (Lines(text).Any(l => l.Name is "PARTICIPANT" or "REQUEST-STATUS" || l.Name.Contains("INVIT") ||
            l.Name.Contains("ATTENDEE") || l.Name.Contains("ORGANIZER") || l.Name.Contains("SCHEDULE-"))) editable = false;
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
        if (data.When == null || data.UnresolvedReminder && data.Options?.First == null ||
            data.When.AllDay && data.ReminderMinutes != null || data.Options?.Repeat != null ||
            data.Notes?.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) == true)
            throw new ChangeRejected("UNSUPPORTED");
    }

    private static IEnumerable<string> RenderAlarm(int minutes)
    {
        yield return "BEGIN:VALARM";
        yield return "ACTION:DISPLAY";
        yield return "DESCRIPTION:提醒";
        yield return minutes == 0 ? "TRIGGER:PT0S" : $"TRIGGER:-PT{minutes.ToString(CultureInfo.InvariantCulture)}M";
        yield return "END:VALARM";
    }

    private static string Travel(int minutes) =>
        "X-APPLE-TRAVEL-DURATION:PT" + minutes.ToString(CultureInfo.InvariantCulture) + "M";

    internal static string Create(string uid, ItemData data, DateTimeOffset now, bool series = false)
    {
        Validate(data);
        if (data.Files.Any(f => f.Kind != EventFileKind.Link)) throw new ChangeRejected("UNSUPPORTED");
        if (!Regex.IsMatch(uid, @"\A[A-Za-z0-9-]{1,64}\z") || !series && data.When is { AllDay: false, Zone: not "UTC" })
            throw new ChangeRejected("INVALID_INPUT");
        var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//WindowsCalendar//Calendar//EN",
            "BEGIN:VEVENT", "UID:" + uid, "DTSTAMP:" + SimpleEvent.Utc(now), "SEQUENCE:0",
            RenderTime(data.When!, true) };
        if (!data.When!.IsPoint) lines.Add(RenderTime(data.When, false));
        else if (!series) lines.Add("DURATION:PT0S");
        lines.Add("SUMMARY:" + Encode(data.Title));
        if (data.Notes != null) lines.Add("DESCRIPTION:" + Encode(data.Notes));
        if (data.Location != null) lines.Add("LOCATION:" + Encode(data.Location));
        if (data.Options?.Url is { } url) lines.Add("URL:" + url);
        if (data.Options?.TravelMinutes is { } travel) lines.Add(Travel(travel));
        foreach (var file in data.Files) lines.Add(LinkLine(file));
        foreach (int minutes in data.Alarms()) lines.AddRange(RenderAlarm(minutes));
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines.Select(Fold)) + "\r\n";
    }

    internal static string Patch(RemoteItem latest, ItemData desired, DateTimeOffset now)
    {
        Validate(desired);
        var old = latest.Data;
        if (desired.Files.Except(old.Files).Any() ||
            old.Files.Except(desired.Files).Any(f => f.Kind == EventFileKind.Managed))
            throw new ChangeRejected("UNSUPPORTED");
        if (!latest.Editable || old.SourceId != desired.SourceId || latest.Original == null ||
            latest.UniqueId == null || !Strong(latest.Version)) throw new ChangeRejected("UNSUPPORTED");
        var replacements = new Dictionary<string, string?> { ["DTSTAMP"] = "DTSTAMP:" + SimpleEvent.Utc(now) };
        if (old.Title != desired.Title) replacements["SUMMARY"] = "SUMMARY:" + Encode(desired.Title);
        if (old.Notes != desired.Notes) replacements["DESCRIPTION"] =
            desired.Notes == null ? null : "DESCRIPTION:" + Encode(desired.Notes);
        if (old.Location != desired.Location) replacements["LOCATION"] =
            desired.Location == null ? null : "LOCATION:" + Encode(desired.Location);
        if (old.Location != desired.Location) replacements["X-APPLE-STRUCTURED-LOCATION"] = null;
        if (old.Options?.Url != desired.Options?.Url)
            replacements["URL"] = desired.Options?.Url == null ? null : "URL:" + desired.Options.Url;
        if (old.Options?.TravelMinutes != desired.Options?.TravelMinutes)
            replacements["X-APPLE-TRAVEL-DURATION"] = desired.Options?.TravelMinutes is { } travel ? Travel(travel) : null;
        if (old.When != desired.When)
        {
            replacements["DURATION"] = null;
            replacements["DTSTART"] = RenderTime(desired.When!, true);
            replacements["DTEND"] = desired.When!.IsPoint ? null : RenderTime(desired.When, false);
        }
        var result = new List<string>();
        bool inside = false, alarm = false;
        var originalAlarms = new List<(int Offset, List<string> Lines)>();
        var previous = new Queue<int>(old.Alarms());
        foreach (var line in Lines(latest.Original))
        {
            if (line.Name == "BEGIN" && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) inside = true;
            if (inside && line.Name == "BEGIN" && line.Value.Equals("VALARM", StringComparison.OrdinalIgnoreCase))
            {
                alarm = true;
                if (!previous.TryDequeue(out int offset)) throw new ChangeRejected("UNSUPPORTED");
                originalAlarms.Add((offset, []));
            }
            if (alarm)
            {
                originalAlarms[^1].Lines.Add(line.Raw);
                if (line.Name == "END" && line.Value.Equals("VALARM", StringComparison.OrdinalIgnoreCase)) alarm = false;
                continue;
            }
            if (line.Name == "END" && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var addition in replacements.Values)
                    if (addition != null) result.Add(Fold(addition));
                if (previous.Count > 0) throw new ChangeRejected("UNSUPPORTED");
                foreach (int minutes in desired.Alarms())
                {
                    int index = originalAlarms.FindIndex(a => a.Offset == minutes);
                    if (index < 0) result.AddRange(RenderAlarm(minutes));
                    else
                    {
                        result.AddRange(originalAlarms[index].Lines);
                        originalAlarms.RemoveAt(index);
                    }
                }
                inside = false;
            }
            if (inside && line.Name == "ATTACH" && ParseAttachment(line) is { } attachment &&
                !desired.Files.Contains(attachment.File)) continue;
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
