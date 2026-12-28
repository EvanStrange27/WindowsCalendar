namespace WindowsCalendar.ICloud.Reminders;

// Local settings can show the verified login name. The desktop never needs
// a CloudKit URL, record name, DSID, cookie, asset token or PyiCloud client object.
public sealed record ReminderSection(string Id, string Name, string Version)
{
    public override string ToString() => Name;
}

public sealed record ReminderList(string Id, string Name, string? Color, bool Writable)
{
    public bool IsDefault { get; init; }
    public string? Version { get; init; }
    public ReminderSection[] Sections { get; init; } = [];
    public bool SectionsLoaded { get; init; }
    public override string ToString() => Name;
}

public sealed record ReminderLocation(string Name, double Lat, double Lon, double Radius, bool Leaving)
{
    public override string ToString() => nameof(ReminderLocation);
}

public sealed record ReminderItem
{
    public override string ToString() => nameof(ReminderItem);
    public required string Id { get; init; }
    public required string SourceId { get; init; }
    public required string Version { get; init; }
    public required string Title { get; init; }
    public string Notes { get; init; } = "";
    public string Url { get; init; } = "";
    public DateTimeOffset? CreatedAt { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateTimeOffset? Time { get; init; }
    public bool Completed { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateOnly? CompletedDate { get; init; }
    public bool? Flagged { get; init; }
    public bool? Urgent { get; init; }
    public int Priority { get; init; }
    public string[] Tags { get; init; } = [];
    public ReminderLocation? Location { get; init; }
    public string? SectionId { get; init; }
    public bool CanSection { get; init; }
    public int ImageCount { get; init; }
    public bool Messaging { get; init; }
    public bool HasChildren { get; init; }
    public string? ParentId { get; init; }
    public bool Recurring { get; init; }
    public string? Repeat { get; init; }
    public bool Editable { get; init; }
    public bool CanSchedule { get; init; }
    public bool CanUrgent { get; init; }
    public bool CanLocation { get; init; }
    public bool CanTags { get; init; }
    public bool CanUrl { get; init; }
}

public sealed class ReminderBatch
{
    public required string Account { get; init; }
    public string? LoginName { get; init; }
    public required string Backend { get; init; }
    public required string Session { get; init; }
    public required ReminderList[] Lists { get; init; }
    public required ReminderItem[] Tasks { get; init; }
    public string? ChangedId { get; init; }
    public bool CanUrgent { get; init; }

    internal void Validate(ReminderRequest request)
    {
        static bool Id(string? value) => Guid.TryParseExact(value, "N", out _);
        if (!Id(Account) || request.Account != null && Account != request.Account ||
            LoginName != null && (string.IsNullOrWhiteSpace(LoginName) || LoginName.Length > 320 || LoginName.Any(char.IsControl)) ||
            Session is not { Length: > 0 and < 800000 } || Backend is not ("cloudkit" or "legacy") ||
            Lists == null || Tasks == null || Tasks.Length > 50000 ||
            Lists.Any(l => l == null || !Id(l.Id) || string.IsNullOrWhiteSpace(l.Name) ||
                l.Version != null && !Id(l.Version) || l.Sections == null || l.Sections.Any(s => s == null || !Id(s.Id) || !Id(s.Version) ||
                    string.IsNullOrWhiteSpace(s.Name)) || l.Sections.DistinctBy(s => s.Id).Count() != l.Sections.Length ||
                l.Writable && Backend == "legacy"))
            throw new ReminderException("incomplete");
        var sources = Lists.Select(l => l.Id).ToHashSet();
        var sections = Lists.SelectMany(l => l.Sections.Select(s => (l.Id, s.Id))).ToHashSet();
        if (Lists.Length != sources.Count ||
            Tasks.Any(t => t == null || !Id(t.Id) || !sources.Contains(t.SourceId) || !Id(t.Version) ||
                t.Title == null || t.Notes == null || t.Url == null || t.Tags == null ||
                t.Tags.Any(tag => tag == null) || t.Editable && Backend == "legacy" ||
                t.SectionId != null && !sections.Contains((t.SourceId, t.SectionId)) ||
                t.ParentId != null && !Id(t.ParentId)) ||
            Tasks.DistinctBy(t => t.Id).Count() != Tasks.Length)
            throw new ReminderException("incomplete");
        if (request.Change is not { } change) return;
        var name = change.Patch?.GetValueOrDefault("name") as string;
        bool named = Lists.Any(l => l.Id == ChangedId && l.Name == name);
        bool confirmed = change.Action switch
        {
            "createList" => change.SourceId == Account && named,
            "renameList" => change.SourceId == ChangedId && named,
            "deleteList" => change.SourceId == ChangedId && !sources.Contains(change.SourceId),
            "createSection" => Lists.Any(l => l.Id == change.SourceId && l.Sections.Any(s => s.Id == ChangedId && s.Name == name)),
            _ => (change.Id == null || change.Id == ChangedId) &&
                Tasks.Any(t => t.Id == ChangedId) == (change.Action != "delete")
        };
        if (!Id(ChangedId) || !confirmed) throw new ReminderException("uncertain");
    }
}

public sealed record ReminderChange(string Action, string SourceId, string? Id = null,
    string? Version = null, IReadOnlyDictionary<string, object?>? Patch = null, string? RequestId = null,
    string? ParentId = null, string? ParentVersion = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCatalog => Action is "createList" or "renameList" or "deleteList" or "createSection";

    private static Dictionary<string, object?> Name(string name) => new() { ["name"] = name.Trim() };

    public static ReminderChange CreateList(string account, string name) =>
        new("createList", account, Patch: Name(name), RequestId: Guid.NewGuid().ToString());

    public static ReminderChange RenameList(ReminderList list, string name) =>
        new("renameList", list.Id, Version: list.Version, Patch: Name(name));

    public static ReminderChange DeleteList(ReminderList list) => new("deleteList", list.Id, Version: list.Version);

    public static ReminderChange CreateSection(ReminderList list, string name) =>
        new("createSection", list.Id, Version: list.Version, Patch: Name(name), RequestId: Guid.NewGuid().ToString());

    public static ReminderChange Create(string list, IReadOnlyDictionary<string, object?> patch, ReminderItem? parent = null) =>
        new("create", list, Patch: patch, RequestId: Guid.NewGuid().ToString(), ParentId: parent?.Id,
            ParentVersion: parent?.Version);

    public static ReminderChange Edit(ReminderItem item, IReadOnlyDictionary<string, object?> patch) =>
        new("edit", item.SourceId, item.Id, item.Version, patch);

    public static ReminderChange SetSection(ReminderItem item, ReminderSection? section, string? newName = null) =>
        Edit(item, new Dictionary<string, object?>
        {
            ["section"] = section != null ? new { id = section.Id, version = section.Version } :
                string.IsNullOrWhiteSpace(newName) ? null : new { name = newName.Trim() }
        });

    public static ReminderChange Delete(ReminderItem item) => new("delete", item.SourceId, item.Id, item.Version);

    public override string ToString() => nameof(ReminderChange);
}

public sealed record ReminderLogin(string User, string Password)
{
    public override string ToString() => nameof(ReminderLogin);
}

public sealed record ReminderRequest(string Mode, string Region, string? Account = null,
    string? Session = null, ReminderLogin? Login = null, ReminderChange? Change = null)
{
    public override string ToString() => nameof(ReminderRequest);
}

public sealed class ReminderException(string code) : Exception("Reminder operation failed")
{
    public string Code { get; } = code;
}

public interface IRemindersClient
{
    bool Installed { get; }
    Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token);
}
