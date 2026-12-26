using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed class CalDavException(string message, bool retryable = false, TimeSpan? retryAfter = null)
    : Exception(message)
{
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    internal System.Net.HttpStatusCode? Status { get; init; }
    public bool AuthenticationRequired => Status == System.Net.HttpStatusCode.Unauthorized;
}

public sealed class CloudCalendar
{
    internal CloudCalendar(string id, Uri address, string name, string? color, bool canWrite)
        => (Id, Address, Name, Color, CanWrite) = (id, address, name, color, canWrite);

    internal Uri Address { get; }
    internal string? AccountKey { get; init; }
    public string Id { get; }
    public string Name { get; }
    public string? Color { get; }
    // Apple may append alpha to RGB. Only pass validated six-digit colors to WPF.
    public string DisplayColor => Color?.Length is 7 or 9 && Color[0] == '#' && Color[1..].All(Uri.IsHexDigit)
        ? Color[..7] : "#007AFF";
    public bool CanWrite { get; }
    public bool HasDuplicateName { get; internal set; }
    public string? AccountLabel { get; internal set; }
    public string DisplayName => AccountLabel == null ? Name : $"{Name} · {AccountLabel}";
    public override string ToString() => CanWrite ? DisplayName : DisplayName + "（只读）";
}

public sealed class CalendarSelection
{
    public IReadOnlyList<CloudCalendar> Visible { get; }
    public CloudCalendar? ConfirmedDefault { get; }
    public bool IsDefaultHidden => ConfirmedDefault != null && Visible.All(c => c.Id != ConfirmedDefault.Id);

    public CalendarSelection(IEnumerable<CloudCalendar> visible, CloudCalendar? confirmedDefault = null)
    {
        Visible = Array.AsReadOnly(visible.DistinctBy(c => c.Id).ToArray());
        ConfirmedDefault = confirmedDefault;
    }

    public static CloudCalendar? SuggestDefault(IEnumerable<CloudCalendar> calendars)
    {
        var matches = calendars.Where(c => c.Name == "工作").Take(2).ToArray();
        return matches is [{ CanWrite: true } target] ? target : null;
    }

    // Rebind by the account-scoped identifier on every refresh. Never fall back to a name or position.
    public CalendarSelection Rebind(IEnumerable<CloudCalendar> calendars) =>
        Rebind(calendars.ToDictionary(c => c.Id));

    internal CalendarSelection Rebind(IReadOnlyDictionary<string, CloudCalendar> current)
    {
        CloudCalendar? target = null;
        if (ConfirmedDefault is { } bound && (!current.TryGetValue(bound.Id, out target) ||
            !target.CanWrite || target.HasDuplicateName ||
            current.Values.Count(c => c.AccountKey == target.AccountKey && c.Name == target.Name) != 1))
            throw new CalDavException("默认日历已消失、不可写或存在重名，请重新选择。");
        return new CalendarSelection(Visible.Select(book => current.TryGetValue(book.Id, out var c) ? c :
            throw new CalDavException("所选日历已不可用，请重新选择。")), target);
    }
}

public enum SkipReason { Recurrence, Cancelled, Time, Structure }

// Only for the current source window. Never include resource paths, notes or alarm text.
public sealed record CalendarSkipDetail(string CalendarName, string? Title, SkipReason Reason, string Explanation);

public sealed record CalendarSnapshot(IReadOnlyList<CloudEvent> Events, int UnsupportedCount)
{
    public IReadOnlyList<CalendarSkipDetail> SkipDetails { get; init; } = [];
    internal Dictionary<string, List<RemoteItem>>? Resources { get; init; }
    public IReadOnlyList<RemoteItem> ForSync(SourceBinding target)
    {
        if (target.Kind != SourceKind.ICloud || Resources == null ||
            !Resources.TryGetValue(target.Identity, out var originals)) throw new ChangeRejected("TARGET_REQUIRED");
        return originals.Select(item => item with { Data = item.Data with { SourceId = target.Id } }).ToArray();
    }

    // Legacy snapshots contain only a total. Unclassified resources belong to Structure.
    public IReadOnlyDictionary<SkipReason, int> SkipCounts { get; } =
        Enum.GetValues<SkipReason>().ToDictionary(r => r, r => r == SkipReason.Structure ? UnsupportedCount : 0)
            .AsReadOnly();

    internal CalendarSnapshot(IReadOnlyList<CloudEvent> events, Dictionary<SkipReason, int> counts)
        : this(events, counts.Values.Sum()) => SkipCounts = counts.AsReadOnly();
}

public sealed record CloudEvent(CloudCalendar Calendar, string Title, DateTimeOffset Start,
    DateTimeOffset End, bool AllDay, int? ReminderMinutes = null, bool UnresolvedReminder = false,
    bool Recurring = false)
{
    internal string? SeriesZone { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SeriesId { get; internal init; }
    public override string ToString() => Title;
}
