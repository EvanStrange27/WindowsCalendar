using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderManager
{
    private static TaskPriority? Level(int value) => value switch
    {
        1 => TaskPriority.High, 5 => TaskPriority.Normal, 9 => TaskPriority.Low, _ => null
    };

    private ItemData ApplyReminderFields(JsonElement input, ReminderItem? prior, ItemData data,
        ReminderBatch batch, Dictionary<string, object?> patch, AutomationFiles? files, List<string> details)
    {
        var allowed = EditableFields(prior, batch).ToHashSet();
        foreach (var key in input.EnumerateObject().Select(p => p.Name))
        {
            if (key is "sourceId" or "parentId" or "parentVersion" || allowed.Contains(key)) continue;
            if (key == "notes" && !permissions.Scope.Notes || key == "imageUploadId" && !permissions.Scope.Attachments ||
                key is "location" or "url" or "tags" && !permissions.Scope.ReminderDetails)
                throw new ChangeRejected("FORBIDDEN");
            throw new ChangeRejected("READ_ONLY");
        }
        bool cloud = batch.Backend == "cloudkit";
        data = ApplyBasicFields(input, prior, data, cloud, patch);
        var priority = ReadField(input, "priority") switch
        {
            null => prior?.Priority ?? 0, "none" => 0, "high" => 1, "normal" => 5, "low" => 9,
            _ => throw new ChangeRejected("INVALID_INPUT")
        };
        string url = input.TryGetProperty("url", out var link) ? link.GetString()?.Trim() ?? "" : prior?.Url ?? "";
        bool flagged = input.TryGetProperty("flagged", out var flag) ? flag.GetBoolean() : prior?.Flagged ?? false;
        bool urgent = input.TryGetProperty("urgent", out var alarm) ? alarm.GetBoolean() : prior?.Urgent ?? false;
        if (urgent && data.RemindAt == null && prior?.Urgent != true)
        {
            if (!allowed.Contains("remindAt")) throw new ChangeRejected("READ_ONLY");
            var next = ReminderFields.NextHour(DateTime.Now, data.DueDate);
            if (TimeZoneInfo.Local.IsInvalidTime(next) || TimeZoneInfo.Local.IsAmbiguousTime(next))
                throw new ChangeRejected("INVALID_INPUT");
            data = data with { DueDate = DateOnly.FromDateTime(next), RemindAt = new DateTimeOffset(next) };
        }
        var tags = input.TryGetProperty("tags", out var array)
            ? array.EnumerateArray().Select(t => t.GetString()!).ToArray() : prior?.Tags ?? [];
        if (input.TryGetProperty("tags", out _) && tags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tags.Length)
            throw new ChangeRejected("INVALID_INPUT");
        var location = prior?.Location;
        if (input.TryGetProperty("location", out var place))
        {
            location = place.ValueKind == JsonValueKind.Null ? null : new ReminderLocation(
                ReadField(place, "name")!.Trim(), place.GetProperty("lat").GetDouble(), place.GetProperty("lon").GetDouble(),
                place.GetProperty("radius").GetDouble(), place.GetProperty("leaving").GetBoolean());
            if (location?.Name.Any(char.IsControl) == true) throw new ChangeRejected("INVALID_INPUT");
        }
        ReminderImage? image = null;
        if (ReadField(input, "imageUploadId") is { } uploadId)
        {
            var file = files?.Read(data.SourceId, uploadId) ?? throw new ChangeRejected("FORBIDDEN");
            try
            {
                using var stream = new MemoryStream(file.Bytes, writable: false);
                image = ReminderEditor.EncodeImage(stream).Data;
            }
            catch (Exception error) when (App.IsStorageError(error) || error is ReminderException or NotSupportedException
                or FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                throw new ChangeRejected("INVALID_INPUT");
            }
        }
        // The editor validates the full combination and emits a sparse provider patch.
        var values = new ReminderFields(data.Title, data.Notes ?? prior?.Notes ?? "", url, data.DueDate,
            data.RemindAt is { } at ? TimeOnly.FromDateTime(at.LocalDateTime) : null, urgent, flagged, priority,
            data.SourceId, tags, location, image);
        try
        {
            foreach (var field in values.Changes(prior)) patch[field.Key] = field.Value;
        }
        catch (ReminderException) { throw new ChangeRejected("INVALID_INPUT"); }
        if (input.TryGetProperty("repeat", out var rule) && rule.GetString() != prior?.Repeat)
        {
            var next = rule.GetString();
            if (next != null && !ValidReminderRepeat(next)) throw new ChangeRejected("INVALID_INPUT");
            patch["repeat"] = next;
        }
        if ((patch.ContainsKey("repeat") || patch.ContainsKey("dueDate")) &&
            patch.GetValueOrDefault("repeat", prior?.Repeat) is string recurrence &&
            (data.DueDate == null || recurrence.StartsWith("FREQ=HOURLY", StringComparison.Ordinal) && data.RemindAt == null))
            throw new ChangeRejected("INVALID_INPUT");
        if (patch.ContainsKey("priority")) details.Add(priority == 0 ? "清除优先级" : "优先级" + ReminderInfo.Priority(priority));
        if (patch.ContainsKey("urgent")) details.Add(urgent ? "紧急闹钟" : "取消紧急闹钟");
        if (patch.ContainsKey("flagged")) details.Add(flagged ? "添加旗标" : "移除旗标");
        if (patch.ContainsKey("tags")) details.Add(tags.Length == 0 ? "移除所有标签" : "标签 " + string.Join("、", tags));
        if (patch.ContainsKey("url")) details.Add(url.Length == 0 ? "移除网址" : url);
        if (patch.ContainsKey("location")) details.Add(location == null ? "移除位置" :
            $"{(location.Leaving ? "离开" : "到达")}「{location.Name}」({location.Lat}, {location.Lon})，半径 {location.Radius} 米");
        if (patch.TryGetValue("repeat", out var nextRule)) details.Add(nextRule == null ? "取消重复" : $"重复 {nextRule}");
        if (image != null) details.Add($"添加图像 {image.Width} × {image.Height}");
        return data with { Priority = Level(priority) };
    }

    // Keep the CloudKit subset in sync with wc_rules.parts. Unsupported rules stay untouched.
    internal static bool ValidReminderRepeat(string rule)
    {
        if (rule.Length is < 1 or > 2048) return false;
        var fields = new Dictionary<string, string>();
        foreach (var pair in rule.Split(';'))
        {
            var parts = pair.Split('=');
            if (parts.Length != 2 || !fields.TryAdd(parts[0], parts[1])) return false;
        }
        var frequency = fields.GetValueOrDefault("FREQ");
        if (!rule.StartsWith("FREQ=", StringComparison.Ordinal) ||
            frequency is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY" or "HOURLY") ||
            frequency == "WEEKLY" && fields.ContainsKey("BYMONTHDAY") ||
            frequency != "YEARLY" && (fields.ContainsKey("BYWEEKNO") || fields.ContainsKey("BYYEARDAY")) ||
            fields.ContainsKey("BYSETPOS") && !fields.Keys.Any(k => k is "BYDAY" or "BYMONTHDAY" or "BYMONTH" or "BYWEEKNO" or "BYYEARDAY"))
            return false;
        foreach (var (key, value) in fields)
        {
            if (key == "FREQ") continue;
            if (key is "INTERVAL" or "COUNT")
            {
                if (!Regex.IsMatch(value, @"\A[1-9][0-9]{0,8}\z")) return false;
                continue;
            }
            var values = value.Split(',');
            if (values.Distinct().Count() != values.Length) return false;
            if (key == "BYDAY")
            {
                foreach (var day in values)
                {
                    if (day.Length < 2 || day[^2..] is not ("SU" or "MO" or "TU" or "WE" or "TH" or "FR" or "SA")) return false;
                    if (day.Length > 2 && (frequency is not ("MONTHLY" or "YEARLY") || fields.ContainsKey("BYWEEKNO") ||
                        !Regex.IsMatch(day[..^2], @"\A[1-9][0-9]?\z") || int.Parse(day[..^2]) > 53)) return false;
                }
                continue;
            }
            int max = key switch { "BYMONTH" => 12, "BYMONTHDAY" => 31, "BYWEEKNO" => 53, "BYYEARDAY" or "BYSETPOS" => 366, _ => 0 };
            if (max == 0 || values.Any(v => !Regex.IsMatch(v, @"\A-?[1-9][0-9]{0,2}\z") ||
                Math.Abs(int.Parse(v)) > max || key == "BYMONTH" && v[0] == '-')) return false;
        }
        return true;
    }

    private static bool MatchesPatch(ReminderBatch batch, ReminderChange command, ReminderItem row,
        ReminderItem? prior, string? sectionId, string? sectionName)
    {
        if (row.ParentId != (command.ParentId ?? prior?.ParentId)) return false;
        if (command.Patch == null) return true;
        foreach (var (key, value) in command.Patch)
        {
            bool match = key switch
            {
                "priority" => Equals(row.Priority, value),
                "flagged" => Equals(row.Flagged, value),
                "urgent" => Equals(row.Urgent, value),
                "location" => Equals(row.Location, value),
                "url" => Equals(row.Url, value),
                "tags" => row.Tags.Order(StringComparer.Ordinal).SequenceEqual(((string[])value!).Order(StringComparer.Ordinal)),
                "image" => row.ImageCount == (prior?.ImageCount ?? 0) + 1,
                "section" => sectionName == null ? row.SectionId == sectionId :
                    batch.Lists.Any(l => l.Id == row.SourceId &&
                        l.Sections.Any(s => s.Id == row.SectionId && s.Name == sectionName)),
                "repeat" => value == null ? !row.Recurring && row.Repeat == null :
                    row.Recurring && row.Repeat != null && ((string)value).Split(';').Order().SequenceEqual(row.Repeat.Split(';').Order()),
                "destination" => row.SectionId == null,
                _ => true
            };
            if (!match) return false;
        }
        return true;
    }
}
