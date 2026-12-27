using System.Globalization;
using System.Text.RegularExpressions;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed record ReminderImage(string Data, int Width, int Height)
{
    public override string ToString() => nameof(ReminderImage);
}

internal sealed record ReminderFields(string Title, string Notes, string Url, DateOnly? Date, TimeOnly? Time,
    bool Urgent, bool Flagged, int Priority, string Source, string[] Tags, ReminderLocation? Location,
    ReminderImage? Image)
{
    public override string ToString() => nameof(ReminderFields);

    internal static string[] SplitTags(string input) => Regex.Split(input, @"[\s,，#＃]+")
        .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static DateTime NextHour(DateTime now, DateOnly? date)
    {
        var next = now.Date.AddHours(now.Hour + 1);
        if (date is { } day && day > DateOnly.FromDateTime(next))
            return day.ToDateTime(TimeOnly.FromDateTime(next));
        return next;
    }

    internal static Dictionary<string, object?> Schedule(DateOnly? day, TimeOnly? time)
    {
        if (time != null && day == null) throw new ReminderException("date");
        return new()
        {
            ["dueDate"] = day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["time"] = time?.ToString("HH:mm", CultureInfo.InvariantCulture)
        };
    }

    internal static TimeOnly? Clock(ReminderItem? item) => item?.Time?.LocalDateTime is { } local
        ? new TimeOnly(local.Hour, local.Minute) : null;

    internal static Dictionary<string, object?> ToggleUrgent(ReminderItem item, DateTime now)
    {
        var fields = new Dictionary<string, object?> { ["urgent"] = item.Urgent != true };
        if (item.Urgent == true || item.Time != null) return fields;
        var next = NextHour(now, item.DueDate);
        foreach (var pair in Schedule(DateOnly.FromDateTime(next), TimeOnly.FromDateTime(next)))
            fields.Add(pair.Key, pair.Value);
        return fields;
    }

    internal static Dictionary<string, object?> TextChanges(ReminderItem? prior, string title, string notes)
    {
        var values = new Dictionary<string, object?>();
        if (title != prior?.Title)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || title.Any(char.IsControl))
                throw new ReminderException("input");
            values["title"] = title.Trim();
        }
        if (notes.ReplaceLineEndings("\n") != (prior?.Notes ?? "").ReplaceLineEndings("\n"))
        {
            if (notes.Length > 4096) throw new ReminderException("input");
            values["notes"] = notes;
        }
        return values;
    }

    // Send only edits. In particular an unknown alert status is never sent back as "off".
    internal Dictionary<string, object?> Changes(ReminderItem? prior)
    {
        var values = TextChanges(prior, Title, Notes);
        if (Url != (prior?.Url ?? ""))
        {
            if (Url.Length != 0 && (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || Url.Any(char.IsWhiteSpace)))
                throw new ReminderException("url");
            values["url"] = Url;
        }
        if (prior != null && Source != prior.SourceId) values["destination"] = Source;
        if ((prior?.CanSchedule ?? true) && (Date != prior?.DueDate || Time != Clock(prior)))
            foreach (var pair in Schedule(Date, Time)) values.Add(pair.Key, pair.Value);
        if (Urgent && Time == null && (prior?.Urgent != true || values.ContainsKey("time"))) throw new ReminderException("date");
        if (Urgent != (prior?.Urgent ?? false)) values["urgent"] = Urgent;
        if (Flagged != (prior?.Flagged ?? false)) values["flagged"] = Flagged;
        if (Priority != (prior?.Priority ?? 0)) values["priority"] = Priority;
        if ((prior?.CanTags ?? true) && !Tags.SequenceEqual(prior?.Tags ?? []))
        {
            if (Tags.Length > 32 || Tags.Any(t => !Regex.IsMatch(t, @"^[\w-]{1,64}$")))
                throw new ReminderException("tags");
            values["tags"] = Tags;
        }
        if (Location != prior?.Location)
        {
            if (Location is { } l && (string.IsNullOrWhiteSpace(l.Name) || !double.IsFinite(l.Lat) ||
                !double.IsFinite(l.Lon) || !double.IsFinite(l.Radius) || Math.Abs(l.Lat) > 90 ||
                Math.Abs(l.Lon) > 180 || l.Radius is < 50 or > 10000)) throw new ReminderException("location");
            values["location"] = Location;
        }
        if (Image != null) values["image"] = Image;
        return values;
    }
}
