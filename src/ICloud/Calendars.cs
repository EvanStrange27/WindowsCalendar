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
        => (Id, Address, Name, Color, CanWrite, DisplayName) = (id, address, name, color, canWrite, name);

    internal Uri Address { get; }
    internal string? AccountKey { get; init; }
    public string? AccessAccountId => AccountKey is { Length: >= 32 } ? AccountKey[..32].ToLowerInvariant() : null;
    public string Id { get; }
    public string Name { get; }
    public string? Color { get; }
    // Apple may append alpha to RGB. Only pass validated six-digit colors to WPF.
    public string DisplayColor => Color?.Length is 7 or 9 && Color[0] == '#' && Color[1..].All(Uri.IsHexDigit)
        ? Color[..7] : "#007AFF";
    public bool CanWrite { get; }
    public bool CanDelete { get; internal init; }
    public bool CanMoveTo(CloudCalendar other) => CanDelete && CanWrite && other.CanWrite && Id != other.Id &&
        AccountKey != null && other.AccountKey != null && Address != other.Address &&
        (AccountKey != other.AccountKey || Address.Authority == other.Address.Authority);
    public bool HasDuplicateName { get; private set; }
    public string? AccountLabel { get; private set; }
    public string DisplayName { get; private set; }
    public override string ToString() => CanWrite ? DisplayName : DisplayName + "（只读）";

    // Label the complete catalog of one account, including hidden calendars.
    // Keep the provider's name untouched and never use a label as a binding.
    internal static void LabelCatalog(IReadOnlyCollection<CloudCalendar> calendars, string? accountLabel = null)
    {
        static string Fit(string value) => value.Length <= 256 ? value :
            value[..(char.IsHighSurrogate(value[254]) ? 254 : 255)] + "…";

        var prefix = accountLabel == null ? "" : accountLabel + " · ";
        var names = calendars.ToLookup(c => c.Name, StringComparer.Ordinal);
        foreach (var calendar in calendars)
        {
            calendar.HasDuplicateName = names[calendar.Name].Count() > 1;
            calendar.AccountLabel = accountLabel;
            calendar.DisplayName = Fit(prefix + calendar.Name);
        }

        // Prefixing and truncation can introduce collisions, even with a real
        // calendar whose name happens to resemble one of our numbered labels.
        var reserved = calendars.Select(c => c.DisplayName).ToHashSet(StringComparer.Ordinal);
        foreach (var group in calendars.GroupBy(c => c.DisplayName).Where(g => g.Count() > 1)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            int number = 0;
            foreach (var calendar in group.OrderBy(c => c.Id, StringComparer.Ordinal))
            {
                string label;
                do label = Fit($"{prefix}日历 {++number} · {calendar.Name}");
                while (!reserved.Add(label));
                calendar.DisplayName = label;
            }
        }
    }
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
        return originals.Select(item => item with
        {
            Data = item.Data with { SourceId = target.Id },
            SeriesMaster = item.SeriesMaster is { } master ? master with { SourceId = target.Id } : null
        }).ToArray();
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
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SeriesZone { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Notes { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Location { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public CalendarOptions? Options { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public HolidayKind Holiday { get; internal init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SeriesId { get; internal init; }
    // Untracked browsing keeps only a short-lived locator in memory.
    private RemoteItem? FileTarget { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FileHandle { get; private init; }
    internal CloudEvent Browse(RemoteItem remote) => remote.Data.Files.Any(f => f.Kind == EventFileKind.Managed)
        ? this with { Options = remote.Data.Options, FileHandle = Guid.NewGuid().ToString("N"),
            FileTarget = remote with { Original = null, Editable = false } }
        : this with { Options = remote.Data.Options };

    public Task<byte[]> ReadFileAsync(ICloudSession session, CalendarSelection selection, EventFile file, CancellationToken ct)
    {
        if (FileTarget == null || !FileTarget.Data.Files.Contains(file) || !selection.Visible.Contains(Calendar))
            throw new ChangeRejected("CONFLICT");
        return session.FileAsync(selection, new(Calendar.Id, SourceKind.ICloud, Calendar.Id, Calendar.Name),
            FileTarget, file, ct);
    }
    public override string ToString() => Title;
}
