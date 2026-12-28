using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static WindowsCalendar.ICloud.EventDocument;

namespace WindowsCalendar.ICloud.Reminders;

// Only patch unambiguous, private VTODOs. Unchanged lines retain their parameters,
// folding, extensions and nested components. A display projection is never sent as a PUT.
internal sealed class LegacyTodo
{
    private static readonly string[] Unique = ["UID", "SUMMARY", "DESCRIPTION", "URL", "PRIORITY", "STATUS",
        "COMPLETED", "PERCENT-COMPLETE", "DUE", "DTSTART", "LAST-MODIFIED", "DTSTAMP", "CREATED", "SEQUENCE"];
    private static readonly string[] Recurrence = ["RRULE", "RECURRENCE-ID", "EXRULE", "EXDATE", "RDATE"];
    private readonly Line[] lines;
    private readonly Dictionary<string, Line> fields = [];
    private readonly int start, end, alarmStart = -1, alarmEnd = -1;
    internal string Uid { get; }
    internal ReminderItem Item { get; }
    internal string Path { get; }
    internal string Tag { get; }

    // Matches wc_read.opaque for the UUIDs used by the legacy service.
    internal static string Key(string account, string uid) =>
        Digest(JsonSerializer.Serialize(new[] { "legacy", account, uid }));

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    private static DateTimeOffset? Instant(Line? line)
    {
        if (line == null) return null;
        var head = line.Head.Split(';');
        if (!line.Value.EndsWith('Z') && !head.Any(h => h.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase)))
            head = [.. head, "TZID=" + TimeZoneInfo.Local.Id];
        return SimpleEvent.ParseTime(line.Value, head, false)?.ToLocalTime();
    }

    internal LegacyTodo(string account, ReminderList list, string path, string tag, string source)
    {
        Path = path;
        Tag = tag;
        lines = Lines(source).ToArray();
        bool safe = list.Writable && Strong(tag);
        var stack = new Stack<string>();
        int todos = 0, calendars = 0, alarms = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var name = line.Name;
            if (name == "BEGIN")
            {
                string component = line.Value.ToUpperInvariant();
                if (component == "VCALENDAR" && stack.Count == 0) calendars++;
                else if (component == "VTODO" && stack.Count == 1 && stack.Peek() == "VCALENDAR")
                {
                    if (++todos == 1) start = i;
                    else safe = false;
                }
                else if (component == "VALARM" && stack.Count == 2 && stack.Peek() == "VTODO")
                {
                    alarms++;
                    alarmStart = i;
                }
                else if (!(component == "VTIMEZONE" && stack.Count == 1 ||
                           component is "STANDARD" or "DAYLIGHT" && stack.Count == 2 && stack.Peek() == "VTIMEZONE"))
                    safe = false;
                stack.Push(component);
                continue;
            }
            if (name == "END")
            {
                if (!stack.TryPop(out var component) || !component.Equals(line.Value, StringComparison.OrdinalIgnoreCase))
                    throw new ReminderException("incomplete");
                if (component == "VTODO" && todos == 1) end = i;
                if (component == "VALARM") alarmEnd = i;
                continue;
            }
            if (line.Raw.Length == 0) continue;
            if (stack.Count == 0 || name is "" or "METHOD" or "ATTACH" or "RELATED-TO" or "PARTICIPANT" or
                "REQUEST-STATUS" or "DURATION" || name.Contains("ATTENDEE") || name.Contains("ORGANIZER") ||
                name.Contains("INVIT") || name.Contains("SCHEDULE-") || name.Contains("EMAIL"))
                safe = false;
            if (todos != 1 || stack.Count != 2 || stack.Peek() != "VTODO") continue;
            if (!fields.TryAdd(name, line) && Unique.Contains(name)) safe = false;
        }
        if (calendars != 1 || todos == 0 || stack.Count != 0 || end <= start) throw new ReminderException("incomplete");
        string? Field(string key) => fields.GetValueOrDefault(key)?.Value;
        Uid = Field("UID") ?? throw new ReminderException("incomplete");
        bool recurring = fields.Keys.Any(Recurrence.Contains) || todos > 1;
        if (!Guid.TryParseExact(Uid, "D", out _) || recurring ||
            Field("STATUS")?.ToUpperInvariant() is not (null or "NEEDS-ACTION" or "IN-PROCESS" or "COMPLETED") ||
            fields.Values.Any(l => Unique.Contains(l.Name) && l.Head.Contains("ENCODING=", StringComparison.OrdinalIgnoreCase)) ||
            !int.TryParse(Field("SEQUENCE") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ||
            seq == int.MaxValue) safe = false;
        if (!int.TryParse(Field("PRIORITY") ?? "0", out int priority) || priority is < 0 or > 9) safe = false;
        var due = fields.GetValueOrDefault("DUE");
        DateTimeOffset? time = null;
        DateOnly? day = null;
        if (due != null)
        {
            if (DateOnly.TryParseExact(due.Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                day = date;
            else if (Instant(due) is { } when)
            {
                time = when;
                day = DateOnly.FromDateTime(when.LocalDateTime);
            }
        }
        bool sameStart = !fields.TryGetValue("DTSTART", out var begin) || due != null &&
            begin.Value == due.Value && begin.Head[7..].Equals(due.Head[3..], StringComparison.OrdinalIgnoreCase);
        bool knownAlarm = alarms == 0;
        if (alarms == 1 && alarmEnd > alarmStart)
        {
            var alarm = lines[(alarmStart + 1)..alarmEnd];
            var triggers = alarm.Where(l => l.Name == "TRIGGER").ToArray();
            bool display = alarm.Count(l => l.Name == "ACTION") == 1 &&
                alarm.Any(l => l.Name == "ACTION" && l.Value == "DISPLAY");
            safe &= display;
            knownAlarm = time != null && display && triggers is [var trigger] &&
                (trigger.Head.Equals("TRIGGER;RELATED=END", StringComparison.OrdinalIgnoreCase) && trigger.Value == "PT0S" ||
                 trigger.Head.Equals("TRIGGER;VALUE=DATE-TIME", StringComparison.OrdinalIgnoreCase) && Instant(trigger) == time) &&
                alarm.All(l => l.Name is "ACTION" or "TRIGGER" or "DESCRIPTION" or "UID" or "X-WR-ALARMUID");
        }
        else if (alarms != 0) safe = false;

        Item = new ReminderItem
        {
            Id = Key(account, Uid), SourceId = list.Id, Version = Digest(list.Id + "\n" + path + "\n" + tag),
            Title = Decode(Field("SUMMARY")) is { Length: > 0 } title ? title : "无标题",
            Notes = Decode(Field("DESCRIPTION")) ?? "", Url = Field("URL") ?? "",
            CreatedAt = Instant(fields.GetValueOrDefault("CREATED")), DueDate = day, Time = time, Priority = priority,
            Completed = Field("COMPLETED") != null || string.Equals(Field("STATUS"), "COMPLETED", StringComparison.OrdinalIgnoreCase),
            CompletedAt = Instant(fields.GetValueOrDefault("COMPLETED")),
            Editable = safe, Recurring = recurring, CanUrl = safe,
            CanSchedule = safe && sameStart && (due == null || day != null) && knownAlarm
        };
    }

    internal static string Render(string uid, LegacyTodo? original, IReadOnlyDictionary<string, object?>? patch,
        DateTimeOffset now)
    {
        if (patch == null || patch.Count == 0 || !Guid.TryParseExact(uid, "D", out _) ||
            original == null && !patch.ContainsKey("title")) throw new ReminderException("input");
        if (original != null && (!original.Item.Editable || original.Uid != uid)) throw new ReminderException("readonly");
        string stamp = SimpleEvent.Utc(now);
        Dictionary<string, string?> set = new() { ["DTSTAMP"] = "DTSTAMP:" + stamp, ["LAST-MODIFIED"] = "LAST-MODIFIED:" + stamp };
        string? alarm = null;
        bool schedule = patch.ContainsKey("dueDate");
        foreach (var (name, value) in patch)
        {
            switch (name)
            {
                case "title" when value is string s && !string.IsNullOrWhiteSpace(s) && s.Length <= 256 && !s.Any(char.IsControl):
                    set["SUMMARY"] = "SUMMARY:" + Encode(s);
                    break;
                case "notes" when value is string notes && notes.Length <= 4096 &&
                    !notes.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')):
                    set["DESCRIPTION"] = notes.Length == 0 ? null : "DESCRIPTION:" + Encode(notes);
                    break;
                case "url" when value is string url && (url.Length == 0 || url.Length <= 4096 &&
                    Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
                    uri.UserInfo.Length == 0 && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))):
                    set["URL"] = url.Length == 0 ? null : "URL:" + url;
                    break;
                case "priority" when value is int p and >= 0 and <= 9:
                    set["PRIORITY"] = "PRIORITY:" + p;
                    break;
                case "completed" when value is bool done:
                    set["COMPLETED"] = done ? "COMPLETED:" + stamp : null;
                    set["STATUS"] = done ? "STATUS:COMPLETED" : "STATUS:NEEDS-ACTION";
                    set["PERCENT-COMPLETE"] = done ? "PERCENT-COMPLETE:100" : "PERCENT-COMPLETE:0";
                    break;
                case "dueDate" or "time" when schedule && patch.ContainsKey("time"):
                    break;
                default: throw new ReminderException("input");
            }
        }
        if (schedule)
        {
            if (original?.Item.CanSchedule == false) throw new ReminderException("complex");
            string? dateValue = null;
            if (patch["dueDate"] != null)
            {
                if (!DateOnly.TryParseExact(patch["dueDate"] as string, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day)) throw new ReminderException("date");
                dateValue = ";VALUE=DATE:" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (patch["time"] != null)
                {
                    if (!TimeOnly.TryParseExact(patch["time"] as string, "HH:mm", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var time)) throw new ReminderException("date");
                    var local = day.ToDateTime(time);
                    if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
                        throw new ReminderException("date");
                    var instant = SimpleEvent.Utc(new DateTimeOffset(local));
                    dateValue = ":" + instant;
                    alarm = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Reminder\r\nTRIGGER;VALUE=DATE-TIME:" +
                        instant + "\r\nEND:VALARM";
                }
            }
            else if (patch["time"] != null) throw new ReminderException("date");
            set["DUE"] = dateValue == null ? null : "DUE" + dateValue;
            if (original?.fields.ContainsKey("DTSTART") == true)
                set["DTSTART"] = dateValue == null ? null : "DTSTART" + dateValue;
        }
        if (original != null && original.fields.TryGetValue("SEQUENCE", out var sequence))
            set["SEQUENCE"] = "SEQUENCE:" + (int.Parse(sequence.Value, CultureInfo.InvariantCulture) + 1);
        var output = new List<string>();
        if (original == null)
        {
            output.AddRange(["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//WindowsCalendar//Reminders//EN",
                "BEGIN:VTODO", "UID:" + uid, "CREATED:" + stamp]);
            if (!set.ContainsKey("STATUS")) set["STATUS"] = "STATUS:NEEDS-ACTION";
        }
        else output.AddRange(original.lines[..(original.start + 1)].Select(l => l.Raw));
        output.AddRange(set.Values.OfType<string>().Select(Fold));
        if (original != null)
        {
            for (int i = original.start + 1; i < original.end; i++)
            {
                if (schedule && i >= original.alarmStart && i <= original.alarmEnd) continue;
                var line = original.lines[i];
                if (!set.ContainsKey(line.Name) ||
                    !ReferenceEquals(original.fields.GetValueOrDefault(line.Name), line)) output.Add(line.Raw);
            }
        }
        if (alarm != null) output.Add(alarm);
        if (original == null) output.AddRange(["END:VTODO", "END:VCALENDAR", ""]);
        else output.AddRange(original.lines[original.end..].Select(l => l.Raw));
        return string.Join("\r\n", output);
    }
}
