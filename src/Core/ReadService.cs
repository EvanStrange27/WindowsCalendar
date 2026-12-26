using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Core;

/// <summary>One instance on the desktop dispatcher. Both CLI and MCP queries pass through here.</summary>
public sealed class ReadService(CalendarBook book)
{
    private const string TaskSource = DemoWorkspace.TaskSource;
    private static readonly string Version = typeof(ReadService).Assembly.GetName().Version!.ToString(3);
    private static readonly string Zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var id)
        ? id : TimeZoneInfo.Local.Id;
    private sealed record Cursor(string Token, string Query, int Offset, long Expires);
    private readonly List<Cursor> cursors = [];
    private DateTimeOffset snapshot = book.AsOf;
    private IReadOnlyList<Todo> tasks = book.Tasks;

    public void ClearCursors() => cursors.Clear();

    public string Handle(string request, bool privacy, bool paused)
    {
        bool enabled = book.Demo && !privacy;
        if (!enabled || snapshot != book.AsOf || !ReferenceEquals(tasks, book.Tasks))
        {
            ClearCursors();
            snapshot = book.AsOf;
            tasks = book.Tasks;
        }

        try
        {
            using var doc = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var message = doc.RootElement;
            if (message.ValueKind != JsonValueKind.Object || message.GetPropertyCount() != 2 ||
                !message.TryGetProperty("name", out var tool) || tool.ValueKind != JsonValueKind.String ||
                !message.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object)
                return Invalid();
            string name = tool.GetString()!;
            if (!enabled && name != "system_status")
                return ReadTools.Error("FORBIDDEN", "当前模式未开放自动化查询。");
            var definition = ReadTools.Definitions.FirstOrDefault(t => t.GetProperty("name").ValueEquals(name));
            if (definition.ValueKind == JsonValueKind.Undefined || !Valid(args, definition.GetProperty("inputSchema")))
                return Invalid();

            string Success(object data) => JsonSerializer.Serialize(new
            {
                apiVersion = "1", ok = true, asOf = enabled ? book.AsOf : DateTimeOffset.UtcNow, stale = paused, data
            });
            if (name == "system_status")
            {
                var providers = enabled ? new[] { "icloud", "outlook" } : [];
                return Success(new
                {
                    kind = "status", appVersion = Version, timeZone = Zone, paused, access = enabled ? "read" : "disabled",
                    sources = providers.Select(provider => new { provider, state = "ready", pending = 0, uncertain = 0, lastRead = book.AsOf })
                });
            }
            if (name == "event_get")
                return book.Events.FirstOrDefault(e => e.Id == Text(args, "id")) is { } item ?
                    Success(EventData(item, NotesRequested(args))) : Missing();
            if (name == "task_get")
                return book.Tasks.FirstOrDefault(t => t.Id == Text(args, "id")) is { } task ?
                    Success(TaskData(task, NotesRequested(args))) : Missing();

            var source = Text(args, "sourceId");
            var query = Text(args, "query") ?? "";
            IEnumerable<object> rows;
            switch (name)
            {
                case "source_list":
                    rows = Sources(Text(args, "kind"));
                    break;
                case "agenda_list":
                    var first = args.GetProperty("from").Deserialize<DateOnly>();
                    var after = args.GetProperty("toExclusive").Deserialize<DateOnly>();
                    var zone = Text(args, "timeZone")!;
                    if (after.DayNumber - first.DayNumber is < 1 or > 90 ||
                        !TimeZoneInfo.TryConvertIanaIdToWindowsId(zone, out _) ||
                        !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone)) return Invalid();
                    // All-day entries keep their calendar dates when querying in another zone.
                    var allDay = book.Events.Where(e => e.AllDay && DateOnly.FromDateTime(e.Start.Date) < after
                        && DateOnly.FromDateTime(e.End.Date) > first).OrderBy(e => e.Start);
                    var timed = book.Between(Midnight(first, timeZone), Midnight(after, timeZone)).Where(e => !e.AllDay);
                    rows = allDay.Concat(timed).Select(EventData).Concat(Tasks(args, first, after));
                    break;
                case "event_list":
                    var start = args.GetProperty("from").GetDateTimeOffset();
                    var end = args.GetProperty("toExclusive").GetDateTimeOffset();
                    if (start >= end || end - start > TimeSpan.FromDays(90)) return Invalid();
                    if (source is not (null or DemoWorkspace.Work or DemoWorkspace.Life)) return Missing();
                    rows = book.Between(start, end)
                        .Where(e => (source == null || e.SourceId == source) && e.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .Select(EventData);
                    break;
                case "task_list":
                    DateOnly? from = args.TryGetProperty("dueFrom", out var lower) ? lower.Deserialize<DateOnly>() : null;
                    DateOnly? until = args.TryGetProperty("dueBefore", out var upper) ? upper.Deserialize<DateOnly>() : null;
                    if (from >= until) return Invalid();
                    if (source != null && source != TaskSource) return Missing();
                    rows = Tasks(args, from, until);
                    break;
                default:
                    return Invalid();
            }
            var page = Page(name, args, rows);
            return page == null ? ReadTools.Error("INVALID_INPUT", "游标已失效或查询已改变，请从第一页重新查询。") : Success(page);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return Invalid();
        }
    }

    private IEnumerable<object> Sources(string? kind)
    {
        static object Source(string id, string name, string sourceType) =>
            new { id, name, sourceType, isDefault = false, capabilities = new[] { "read" } };
        if (kind != "taskList")
            foreach (var id in new[] { DemoWorkspace.Work, DemoWorkspace.Life })
                yield return Source(id, DemoWorkspace.SourceName(id), "calendar");
        if (kind != "calendar") yield return Source(TaskSource, DemoWorkspace.SourceName(TaskSource), "taskList");
    }

    private IEnumerable<object> Tasks(JsonElement args, DateOnly? first, DateOnly? after)
    {
        var state = Text(args, "state") ?? "open";
        var query = Text(args, "query") ?? "";
        var undated = args.TryGetProperty("includeUndated", out var include)
            ? include.GetBoolean() : first == null && after == null;
        return book.Tasks
            .Where(t => state == "all" || t.Completed == (state == "completed"))
            .Where(t => t.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(t => t.DueDate is { } d ? (first == null || d >= first) && (after == null || d < after) : undated)
            .OrderBy(t => t.DueDate ?? DateOnly.MaxValue).Select(TaskData);
    }

    private static bool NotesRequested(JsonElement args) =>
        args.TryGetProperty("includeNotes", out var value) && value.ValueKind == JsonValueKind.True;

    private static object TaskData(Todo task) => TaskData(task, false);
    private static object TaskData(Todo task, bool includeNotes)
    {
        var data = new Dictionary<string, object?>
        {
            ["kind"] = "task", ["id"] = task.Id, ["version"] = $"v{task.Revision}", ["sourceId"] = TaskSource,
            ["title"] = task.Title, ["completed"] = task.Completed, ["dueDate"] = task.DueDate,
            ["writable"] = false, ["remindAt"] = task.RemindAt
        };
        if (includeNotes) data["notes"] = task.Notes;
        return data;
    }

    private static object EventData(Appointment entry) => EventData(entry, false);
    private static object EventData(Appointment entry, bool includeNotes)
    {
        object when = entry.AllDay
            ? new { startDate = DateOnly.FromDateTime(entry.Start.Date), endDateExclusive = DateOnly.FromDateTime(entry.End.Date) }
            : new { start = entry.Start, end = entry.End, timeZone = entry.Zone ?? Zone };
        var data = new Dictionary<string, object?>
        {
            ["kind"] = "event", ["id"] = entry.Id, ["version"] = $"v{entry.Revision}", ["sourceId"] = entry.SourceId,
            ["title"] = entry.Title, ["writable"] = false, ["when"] = when, ["location"] = entry.Location,
            ["reminderMinutes"] = entry.ReminderMinutes
        };
        if (includeNotes) data["notes"] = entry.Notes;
        return data;
    }

    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        var time = day.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(time)) throw new FormatException();
        var offset = zone.IsAmbiguousTime(time) ? zone.GetAmbiguousTimeOffsets(time).Max() : zone.GetUtcOffset(time);
        return new DateTimeOffset(time, offset);
    }

    // Opaque, short-lived tokens never carry titles, IDs or filters to the caller.
    private object? Page(string name, JsonElement args, IEnumerable<object> rows)
    {
        int limit = args.TryGetProperty("limit", out var size) ? size.GetInt32() : 30;
        var query = name + JsonSerializer.Serialize(args.EnumerateObject().Where(p => p.Name != "cursor")
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value));
        long now = Environment.TickCount64;
        cursors.RemoveAll(c => c.Expires <= now);
        int offset = 0;
        if (Text(args, "cursor") is { } token)
        {
            var cursor = cursors.Find(c => c.Token == token && c.Query == query);
            if (cursor == null) return null;
            offset = cursor.Offset;
        }
        var items = rows.Skip(offset).Take(limit + 1).ToList();
        string? nextCursor = null;
        if (items.Count > limit)
        {
            items.RemoveAt(limit);
            int next = offset + limit;
            var cursor = cursors.Find(c => c.Query == query && c.Offset == next);
            if (cursor == null)
            {
                cursor = new(Guid.NewGuid().ToString("N"), query, next, now + 300_000);
                if (cursors.Count >= 128) cursors.RemoveAt(0);
                cursors.Add(cursor);
            }
            nextCursor = cursor.Token;
        }
        return new { kind = "page", items, nextCursor };
    }

    private static string Invalid() => ReadTools.Error("INVALID_INPUT", "请检查只读工具名、字段和查询范围。");
    private static string Missing() => ReadTools.Error("NOT_FOUND", "在可读范围内未找到该条目或来源。");
    private static string? Text(JsonElement args, string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;

    // v1's seven read schemas only use flat primitive fields. Reject unknown types and fields.
    private static bool Valid(JsonElement args, JsonElement schema)
    {
        if (schema.TryGetProperty("required", out var required) &&
            required.EnumerateArray().Any(key => !args.TryGetProperty(key.GetString()!, out _))) return false;
        var properties = schema.GetProperty("properties");
        foreach (var field in args.EnumerateObject())
        {
            if (!properties.TryGetProperty(field.Name, out var rule)) return false;
            var value = field.Value;
            if (rule.TryGetProperty("enum", out var choices))
            {
                if (!choices.EnumerateArray().Any(v => JsonElement.DeepEquals(v, value))) return false;
                continue;
            }
            switch (Text(rule, "type"))
            {
                case "boolean":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    break;
                case "integer":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) ||
                        n < rule.GetProperty("minimum").GetInt32() || n > rule.GetProperty("maximum").GetInt32()) return false;
                    break;
                case "string":
                    if (value.ValueKind != JsonValueKind.String) return false;
                    var text = value.GetString()!;
                    int length = text.EnumerateRunes().Count();
                    if (length < rule.GetProperty("minLength").GetInt32() || length > rule.GetProperty("maxLength").GetInt32()) return false;
                    if (Text(rule, "pattern") is { } pattern && !Regex.IsMatch(text, pattern + @"\z", RegexOptions.CultureInvariant)) return false;
                    if (Text(rule, "format") == "date" &&
                        !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return false;
                    if (Text(rule, "format") == "date-time" &&
                        (text.Length < 20 || text[16] != ':' || !value.TryGetDateTimeOffset(out _))) return false;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }
}
