using System.Globalization;
using System.IO;
using System.Text.Json;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// Only an explicit desktop change is stored here. Provider sessions, credentials
// and automation requests never enter this queue. Key also acts as a local
// revision for an edit made while the preceding request is in flight.
internal sealed record PendingReminder(string Key, string Region, string Account, string Backend,
    ReminderChange Change, DateTimeOffset Created, ReminderItem? Before = null, bool Sent = false, string? Problem = null)
{
    internal string ItemId => Change.Id ?? Key;
    internal bool Removing => Change.Action is "delete" or "deleteList";
    internal bool Valid
    {
        get
        {
            static bool Id(string? s) => Guid.TryParseExact(s, "N", out _);
            return Id(Key) && Id(Account) && Region is "US" or "CN" && Backend is "cloudkit" or "caldav" &&
                Change != null && Id(Change.SourceId) && (Before == null || Before.Id == Change.Id) &&
                (Change.ParentId == null || Id(Change.ParentId) && Id(Change.ParentVersion)) &&
                (Change.Action switch
                {
                    "create" or "createList" or "createSection" => Change.Id == null &&
                        Guid.TryParseExact(Change.RequestId, "D", out _) && Change.Patch != null,
                    "edit" or "delete" => Id(Change.Id) && Id(Change.Version),
                    "renameList" or "deleteList" => Id(Change.Version),
                    _ => false
                });
        }
    }

    public override string ToString() => nameof(PendingReminder);

    // JsonElement values must be converted back to the exact field types used
    // by both the CloudKit worker and the CalDAV renderer.
    internal PendingReminder Restored()
    {
        if (Change.Patch == null) return this;
        static object? Restore(string name, object? value)
        {
            if (value is not JsonElement e) return value;
            return (name, e.ValueKind) switch
            {
                (_, JsonValueKind.String) => e.GetString(),
                (_, JsonValueKind.True or JsonValueKind.False) => e.GetBoolean(),
                ("priority", JsonValueKind.Number) => e.GetInt32(),
                ("tags", JsonValueKind.Array) => e.Deserialize<string[]>(),
                ("image", JsonValueKind.Object) => e.Deserialize<ReminderImage>(),
                ("location", JsonValueKind.Object) => e.Deserialize<ReminderLocation>(),
                ("section", JsonValueKind.Object) => e,
                (_, JsonValueKind.Null) => null,
                _ => throw new InvalidDataException()
            };
        }
        var patch = Change.Patch.ToDictionary(p => p.Key, p => Restore(p.Key, p.Value));
        return this with { Change = Change with { Patch = patch } };
    }

    private object? Value(string name) => Change.Patch?.GetValueOrDefault(name);
    private bool Has(string name) => Change.Patch?.ContainsKey(name) == true;
    private string? Text(string name) => Value(name) as string;
    private string? Section(string name)
    {
        if (Value("section") is not { } section) return null;
        var element = section is JsonElement json ? json : JsonSerializer.SerializeToElement(section);
        return element.TryGetProperty(name, out var field) ? field.GetString() : null;
    }

    private ReminderItem Apply(ReminderItem? item, bool urgent)
    {
        var cloud = Backend == "cloudkit";
        item ??= new()
        {
            Id = Key, SourceId = Change.SourceId, Version = Key, Title = "", CreatedAt = Created,
            Flagged = cloud ? false : null, Urgent = urgent ? false : null,
            ParentId = Change.ParentId, Editable = true, CanSchedule = true, CanUrgent = urgent,
            CanLocation = cloud, CanUrl = cloud, CanSection = cloud, CanTags = cloud
        };
        var day = item.DueDate;
        var at = item.Time;
        if (Has("dueDate"))
        {
            day = DateOnly.TryParseExact(Text("dueDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ? date : null;
            at = day != null && TimeOnly.TryParseExact(Text("time"), "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var clock) ? new DateTimeOffset(day.Value.ToDateTime(clock)) : null;
        }
        var repeat = Has("repeat") ? Text("repeat") : item.Repeat;
        bool completed = Value("completed") as bool? ?? item.Completed;
        return item with
        {
            Version = Key, Title = Text("title") ?? item.Title, Notes = Text("notes") ?? item.Notes,
            Url = Text("url") ?? item.Url, DueDate = day, Time = at,
            Flagged = Value("flagged") as bool? ?? item.Flagged, Urgent = Value("urgent") as bool? ?? item.Urgent,
            Completed = completed, CompletedAt = !completed ? null : item.Completed ? item.CompletedAt : Created,
            CompletedDate = completed && item.Completed ? item.CompletedDate : null,
            Priority = Value("priority") as int? ?? item.Priority,
            Tags = Value("tags") as string[] ?? item.Tags, SourceId = Text("destination") ?? item.SourceId,
            Location = Has("location") ? Value("location") as ReminderLocation : item.Location,
            ImageCount = item.ImageCount + (Has("image") ? 1 : 0),
            Repeat = repeat, Recurring = Has("repeat") ? repeat != null : item.Recurring,
            SectionId = Has("section") ? Section("id") ?? (Section("name") == null ? null : Key) :
                Has("destination") ? null : item.SectionId
        };
    }

    internal void Apply(Dictionary<string, ReminderList> lists, Dictionary<string, ReminderItem> tasks, bool urgent)
    {
        var source = Change.SourceId;
        if (Change.Action == "createList")
        {
            lists[Key] = new(Key, Text("name")!, null, true) { Version = Key, SectionsLoaded = true };
            return;
        }
        if (!lists.TryGetValue(source, out var list)) return;
        switch (Change.Action)
        {
            case "renameList":
                lists[source] = list with { Name = Text("name")!, Version = Key };
                return;
            case "deleteList":
                lists.Remove(source);
                foreach (var t in tasks.Values.Where(t => t.SourceId == source).ToArray()) tasks.Remove(t.Id);
                return;
            case "createSection":
                lists[source] = list with { Sections = [.. list.Sections, new(Key, Text("name")!, Key)] };
                return;
            case "delete":
                tasks.Remove(ItemId);
                return;
        }
        if (Section("name") is { } section)
            lists[source] = list with { Sections = [.. list.Sections, new(Key, section, Key)] };
        if (Change.ParentId is { } parent && tasks.TryGetValue(parent, out var original))
            tasks[parent] = original with { HasChildren = true };
        if (Change.Action == "create" || tasks.ContainsKey(ItemId))
            tasks[ItemId] = Apply(tasks.GetValueOrDefault(ItemId), urgent);
    }

    internal PendingReminder Rebase(PendingReminder prior, ReminderBatch result)
    {
        // Only advance revisions derived from our own acknowledged projection.
        // A sibling device's newly read version must never become our baseline.
        var command = Change;
        if (result.ChangedId is not { } id) return this;
        if (prior.Change.IsCatalog)
        {
            if (prior.Change.Action == "createSection")
            {
                if (Section("id") == prior.Key && result.Lists.SelectMany(l => l.Sections).SingleOrDefault(s => s.Id == id) is { } section)
                    command = command with { Patch = new Dictionary<string, object?>(command.Patch!)
                        { ["section"] = new { id, version = section.Version } } };
            }
            else if (result.Lists.SingleOrDefault(l => l.Id == id) is { } list)
            {
                if (command.SourceId == prior.Key) command = command with { SourceId = id };
                if (command.IsCatalog && command.SourceId == id && command.Version == prior.Key)
                    command = command with { Version = list.Version };
                if (Text("destination") == prior.Key)
                    command = command with { Patch = new Dictionary<string, object?>(command.Patch!) { ["destination"] = id } };
            }
        }
        else if (result.Tasks.SingleOrDefault(t => t.Id == id) is { } saved)
        {
            if (command.ParentId == prior.ItemId && command.ParentVersion == prior.Key)
                command = command with { ParentId = saved.Id, ParentVersion = saved.Version };
            if (command.Id == prior.ItemId && command.Version == prior.Key)
                return this with { Change = command with { Id = saved.Id, Version = saved.Version, SourceId = saved.SourceId }, Before = saved };
            if (command.Id == prior.Key && prior.Change.Action == "create") command = command with { Id = saved.Id };
            if (command.ParentId == prior.Key && prior.Change.Action == "create") command = command with { ParentId = saved.Id };
        }
        return this with { Change = command, Before = Before?.Id == prior.Key ? Before with { Id = id } : Before };
    }

    internal bool DependsOn(PendingReminder earlier) =>
        Change.Version == earlier.Key || Change.ParentVersion == earlier.Key || Change.SourceId == earlier.Key ||
        Change.ParentId == earlier.Key || Text("destination") == earlier.Key || Section("id") == earlier.Key;

    internal bool ProvenBy(ReminderBatch snapshot)
    {
        if (snapshot.Account != Account || snapshot.Backend != Backend) return false;
        var list = snapshot.Lists.SingleOrDefault(l => l.Id == Change.SourceId);
        if (Change.Action == "deleteList") return list == null;
        if (list == null) return false;
        if (Change.Action == "renameList") return list.Version != Change.Version && list.Name == Text("name");
        if (Change.Id == null) return false; // no matching creations by name
        var item = snapshot.Tasks.SingleOrDefault(t => t.Id == Change.Id);
        if (Change.Action == "delete") return item == null;
        if (Before == null || item == null || item.Version == Change.Version || Has("image") || Section("name") != null)
            return false;
        var expected = Apply(Before, snapshot.CanUrgent);
        return item.Title == expected.Title && item.Notes == expected.Notes && item.Url == expected.Url &&
            item.SourceId == expected.SourceId && item.Completed == expected.Completed && item.Flagged == expected.Flagged &&
            item.Priority == expected.Priority && item.Urgent == expected.Urgent && item.DueDate == expected.DueDate &&
            item.Time == expected.Time && item.Repeat == expected.Repeat && item.SectionId == expected.SectionId &&
            item.Location == expected.Location && item.Tags.SequenceEqual(expected.Tags);
    }
}
