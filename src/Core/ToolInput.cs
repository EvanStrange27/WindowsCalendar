using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Core;

// Validate the subset used by the embedded v1 schemas. Unknown shapes fail closed.
internal static class ToolInput
{
    internal static string? Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) ? value.GetString() : null;

    internal static bool Valid(JsonElement value, JsonElement rule)
    {
        if (rule.TryGetProperty("anyOf", out var any))
            return any.EnumerateArray().Any(r => Valid(value, r));
        if (rule.TryGetProperty("oneOf", out var one))
            return one.EnumerateArray().Count(r => Valid(value, r)) == 1;
        if (rule.TryGetProperty("enum", out var choices))
            return choices.EnumerateArray().Any(v => JsonElement.DeepEquals(v, value));
        switch (Text(rule, "type"))
        {
            case "object":
                if (value.ValueKind != JsonValueKind.Object ||
                    rule.TryGetProperty("minProperties", out var min) && value.GetPropertyCount() < min.GetInt32() ||
                    rule.TryGetProperty("required", out var required) &&
                    required.EnumerateArray().Any(key => !value.TryGetProperty(key.GetString()!, out _))) return false;
                var children = rule.GetProperty("properties");
                return value.EnumerateObject().All(field => children.TryGetProperty(field.Name, out var child)
                    && Valid(field.Value, child));
            case "array":
                return value.ValueKind == JsonValueKind.Array &&
                    (!rule.TryGetProperty("minItems", out var fewest) || value.GetArrayLength() >= fewest.GetInt32()) &&
                    value.GetArrayLength() <= rule.GetProperty("maxItems").GetInt32() &&
                    value.EnumerateArray().All(v => Valid(v, rule.GetProperty("items")));
            case "null": return value.ValueKind == JsonValueKind.Null;
            case "boolean": return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
            case "number":
                return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
                    double.IsFinite(number) && number >= rule.GetProperty("minimum").GetDouble() &&
                    number <= rule.GetProperty("maximum").GetDouble();
            case "integer":
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) &&
                    n >= rule.GetProperty("minimum").GetInt32() && n <= rule.GetProperty("maximum").GetInt32();
            case "string":
                if (value.ValueKind != JsonValueKind.String) return false;
                var text = value.GetString()!;
                int length = text.EnumerateRunes().Count();
                if (rule.TryGetProperty("minLength", out var lower) && length < lower.GetInt32() ||
                    rule.TryGetProperty("maxLength", out var upper) && length > upper.GetInt32()) return false;
                if (Text(rule, "pattern") is { } pattern && !Regex.IsMatch(text,
                    pattern.EndsWith('$') ? pattern[..^1] + @"\z" : pattern, RegexOptions.CultureInvariant)) return false;
                return Text(rule, "format") switch
                {
                    null => true,
                    "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    "date-time" => text.Length >= 20 && text[16] == ':' && value.TryGetDateTimeOffset(out _),
                    "uuid" => Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty,
                    _ => false
                };
            default: return false;
        }
    }

    internal static ItemData Patch(ItemData original, JsonElement fields, AutomationFiles? files = null)
    {
        var data = original;
        foreach (var field in fields.EnumerateObject())
        {
            var value = field.Value;
            data = field.Name switch
            {
                "sourceId" => data,
                "attachments" when files != null => files.Patch(data, value),
                "title" => data with { Title = value.GetString()! },
                "notes" => data with { Notes = value.GetString() },
                "location" when value.ValueKind is JsonValueKind.String or JsonValueKind.Null => data with { Location = value.GetString() },
                "dueDate" => data with { DueDate = value.Deserialize<DateOnly?>() },
                "remindAt" => data with { RemindAt = value.Deserialize<DateTimeOffset?>() },
                "reminderMinutes" => data with { ReminderMinutes = value.Deserialize<int?>() },
                "when" => data with { When = Schedule(value) },
                _ => throw new ChangeRejected("INVALID_INPUT")
            };
        }
        return data;
    }

    private static EventSpan Schedule(JsonElement value)
    {
        if (value.TryGetProperty("startDate", out var first))
        {
            DateTimeOffset Midnight(JsonElement field)
            {
                var date = field.Deserialize<DateOnly>().ToDateTime(TimeOnly.MinValue);
                return new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date));
            }
            return new(Midnight(first), Midnight(value.GetProperty("endDateExclusive")), DemoWorkspace.Zone, true);
        }
        var zone = Text(value, "timeZone")!;
        if (!TimeZoneInfo.TryConvertIanaIdToWindowsId(zone, out _)) throw new ChangeRejected("INVALID_INPUT");
        var start = value.GetProperty("start").GetDateTimeOffset();
        if (!value.TryGetProperty("end", out var field)) return new(start, start, zone);
        var end = field.GetDateTimeOffset();
        if (end <= start) throw new ChangeRejected("INVALID_INPUT");
        return new(start, end, zone);
    }
}
