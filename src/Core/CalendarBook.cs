namespace WindowsCalendar.Core;

public enum HolidayKind { None, Observance, SolarTerm, DayOff, Workday }

public sealed record Appointment(string Id, string Title, DateTimeOffset Start, DateTimeOffset End,
    string SourceId, string SourceName, bool AllDay = false, string? Accent = null,
    int Revision = 1, string? Location = null, string? Notes = null, int? ReminderMinutes = null, string? Zone = null,
    bool UnresolvedReminder = false, bool Recurring = false,
    [property: System.Text.Json.Serialization.JsonIgnore] string? SeriesId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public HolidayKind Holiday { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public CalendarOptions? Options { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DayMarkColor { get; init; }
    [property: System.Text.Json.Serialization.JsonIgnore]
    public ItemData? SeriesMaster { get; init; }
    [property: System.Text.Json.Serialization.JsonIgnore]
    public bool HasExceptions { get; init; }
}

public enum TaskPriority { Low, Normal, High }

public enum TaskFilter { All, Today, Scheduled, Flagged, Urgent }

public sealed record Todo(string Id, string Title, DateOnly? DueDate, bool Completed = false,
    int Revision = 1, string List = "个人任务", string? Notes = null, DateTimeOffset? RemindAt = null,
    string? SourceId = null, bool UnresolvedReminder = false, TaskPriority? Priority = null,
    DateTime? CreatedAt = null, bool? Flagged = null, bool? Urgent = null, bool IsReminder = false)
{
    // The CloudKit projection has its own opaque, version-checked read token.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReminderVersion { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
    // Classic Outlook may supply only a calendar date. Never display a made-up midnight.
    public DateOnly? CompletedDate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateOnly? CompletionDay => CompletedAt is { } at ? DateOnly.FromDateTime(at.LocalDateTime) : CompletedDate;

    public bool Matches(TaskFilter filter, DateOnly today)
    {
        DateOnly? alarm = !UnresolvedReminder && RemindAt is { } at ? DateOnly.FromDateTime(at.LocalDateTime) : null;
        return filter switch
        {
            TaskFilter.All => true,
            TaskFilter.Today => DueDate == today || alarm == today ||
                !Completed && (DueDate < today || DueDate == null && alarm < today),
            TaskFilter.Scheduled => DueDate != null || alarm != null,
            TaskFilter.Flagged => Flagged == true,
            TaskFilter.Urgent => Urgent == true,
            _ => false
        };
    }
}

public sealed record TaskPreview(string Id, int ExpectedRevision, bool Completed);

public enum CalendarCoverage { NotRead, OutsideRange, Partial, Complete }

public sealed record SnapshotStatus(DateTimeOffset ReadAt, int Pending = 0, int Uncertain = 0);

/// <summary>Owned by the desktop dispatcher. Updating the view does not imply a new provider read.</summary>
public sealed class CalendarBook
{
    public bool Demo { get; }
    public DateTimeOffset AsOf { get; private set; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<Appointment> Events { get; private set; } = [];
    internal IReadOnlyList<Appointment> CloudEvents { get; private set; } = [];
    private IReadOnlyList<Appointment> subscriptionEvents = [];
    public DateTimeOffset? SubscriptionsReadAt { get; private set; }
    public bool SubscriptionsPartial { get; private set; }
    private DateOnly subscriptionsFrom, subscriptionsUntil;
    public IReadOnlyList<Todo> Tasks { get; private set; } = [];
    private IReadOnlyList<Todo> outlookTasks = [], reminderTasks = [];
    private IReadOnlyDictionary<string, string> outlookLists = new Dictionary<string, string>();
    private string? outlookSummary;
    public IReadOnlyDictionary<string, string> ReminderLists { get; private set; } = new Dictionary<string, string>();
    public DateTimeOffset? RemindersReadAt { get; private set; }
    public string? TaskList { get; private set; }
    public IReadOnlyDictionary<string, string> TaskLists { get; private set; } = new Dictionary<string, string>();
    public SnapshotStatus? TaskStatus { get; private set; }
    public SnapshotStatus? CalendarStatus { get; private set; }
    public DateTimeOffset? TasksReadAt => TaskStatus?.ReadAt.ToLocalTime();
    public DateTimeOffset? EventsReadAt => CalendarStatus?.ReadAt.ToLocalTime() ?? SubscriptionsReadAt;
    public int UnsupportedEvents { get; private set; }

    private DateOnly eventsFrom, eventsUntil;

    public CalendarCoverage CoverageOn(DateOnly day)
    {
        var cloud = CloudCoverage(day);
        if (SubscriptionsReadAt == null) return cloud;
        var feeds = day < subscriptionsFrom || day >= subscriptionsUntil ? CalendarCoverage.OutsideRange :
            SubscriptionsPartial ? CalendarCoverage.Partial : CalendarCoverage.Complete;
        // A holiday feed can extend beyond the common coverage of the other subscriptions.
        if (feeds == CalendarCoverage.OutsideRange && subscriptionEvents.Any(e =>
            e.Holiday != HolidayKind.None && DateOnly.FromDateTime(e.Start.Date) <= day &&
            day < DateOnly.FromDateTime(e.End.Date))) return CalendarCoverage.Partial;
        if (cloud == CalendarCoverage.NotRead || feeds == cloud) return feeds;
        return CalendarCoverage.Partial;
    }

    internal CalendarCoverage CloudCoverage(DateOnly day)
    {
        if (Demo) return CalendarCoverage.Complete;
        if (CalendarStatus == null) return CalendarCoverage.NotRead;
        if (day < eventsFrom || day >= eventsUntil) return CalendarCoverage.OutsideRange;
        return UnsupportedEvents > 0 ? CalendarCoverage.Partial : CalendarCoverage.Complete;
    }

    public void ClearCalendarSnapshot()
    {
        if (Demo) throw new InvalidOperationException("Demo cannot clear account data.");
        CloudEvents = [];
        Events = subscriptionEvents;
        CalendarStatus = null;
        UnsupportedEvents = 0;
        eventsFrom = eventsUntil = default;
    }

    public void DisplayCalendarSnapshot(IEnumerable<Appointment> events, int unsupported,
        DateOnly from, DateOnly untilExclusive, SnapshotStatus? status = null)
    {
        if (Demo) throw new InvalidOperationException("Demo cannot display account data.");
        if (from >= untilExclusive) throw new ArgumentOutOfRangeException(nameof(untilExclusive));
        ArgumentOutOfRangeException.ThrowIfNegative(unsupported);
        CloudEvents = events.ToArray();
        CombineEvents();
        eventsFrom = from;
        eventsUntil = untilExclusive;
        CalendarStatus = status ?? new(DateTimeOffset.UtcNow);
        UnsupportedEvents = unsupported;
    }

    // Subscriptions are transient and never enter the editor, change queue or automation scope.
    public void DisplaySubscriptions(IReadOnlyList<Appointment> events, DateOnly from, DateOnly until,
        DateTimeOffset? readAt, bool partial)
    {
        if (Demo || (readAt != null && from >= until)) throw new InvalidOperationException();
        (subscriptionEvents, subscriptionsFrom, subscriptionsUntil, SubscriptionsReadAt, SubscriptionsPartial) =
            (events, from, until, readAt?.ToLocalTime(), partial);
        CombineEvents();
    }

    private void CombineEvents() => Events = subscriptionEvents.Count == 0 ? CloudEvents :
        CloudEvents.Concat(subscriptionEvents).OrderBy(e => e.Start).ToArray();

    public void DisplayOutlookSnapshot(string list, IEnumerable<Todo> tasks, SnapshotStatus? status = null,
        Dictionary<string, string>? lists = null)
    {
        if (Demo) throw new InvalidOperationException("Demo cannot display account data.");
        outlookTasks = tasks.ToArray();
        outlookSummary = list;
        outlookLists = lists ?? [];
        CombineTasks();
        TaskStatus = status ?? new(DateTimeOffset.UtcNow);
    }

    public void ClearOutlookSnapshot()
    {
        if (Demo) throw new InvalidOperationException("Demo cannot clear account data.");
        outlookTasks = [];
        outlookSummary = null;
        outlookLists = new Dictionary<string, string>();
        TaskStatus = null;
        CombineTasks();
    }

    // Refreshing either task provider must never replace the other provider's rows.
    public void DisplayReminders(IEnumerable<Todo> tasks, IReadOnlyDictionary<string, string> lists,
        DateTimeOffset? readAt)
    {
        var rows = tasks.ToArray();
        if (Demo || rows.Any(t => !t.IsReminder || t.SourceId == null || !lists.ContainsKey(t.SourceId)) ||
            rows.DistinctBy(t => t.Id).Count() != rows.Length || lists.Keys.Any(outlookLists.ContainsKey))
            throw new InvalidOperationException("Invalid reminder snapshot.");
        reminderTasks = rows;
        ReminderLists = new Dictionary<string, string>(lists);
        RemindersReadAt = readAt?.ToLocalTime();
        CombineTasks();
    }

    private void CombineTasks()
    {
        Tasks = reminderTasks.Count == 0 ? outlookTasks : [.. outlookTasks, .. reminderTasks];
        TaskLists = outlookLists.Concat(ReminderLists).ToDictionary();
        TaskList = ReminderLists.Count == 0 ? outlookSummary :
            TaskLists.Count == 1 ? TaskLists.Values.Single() : $"{TaskLists.Count} 个清单";
    }

    public CalendarBook(bool demo, DateOnly today)
    {
        Demo = demo;
        if (!demo) return;

        Appointment Create(string id, string title, int day, int hour, int minute, int duration, bool work)
        {
            DateTimeOffset start = today.AddDays(day).ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Local);
            return new(id, title, start, start.AddMinutes(duration),
                work ? "cal_work" : "cal_life", work ? "工作" : "生活");
        }

        var morning = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        Events = [
            new("evt_exhibition", "春季展览开放日", morning, morning.AddDays(1), "cal_work", "工作", true),
            Create("evt_review", "春季展览设计评审", 0, 9, 30, 60, true),
            Create("evt_coffee", "与小林喝咖啡", 0, 15, 0, 45, false),
            Create("evt_read", "线上读书会", 0, 20, 0, 60, true),
            Create("evt_plan", "周末摄影课", 1, 10, 0, 90, false),
            Create("evt_walk", "沿河慢跑", 2, 18, 30, 45, false)
        ];
        Tasks = [
            new("tsk_book", "归还图书馆的样书", today.AddDays(-1)),
            new("tsk_notes", "整理展览评审笔记", today),
            new("tsk_ticket", "预订周末车票", today.AddDays(1)),
            new("tsk_plant", "给绿植浇水", null, true)
        ];
    }

    public IEnumerable<Appointment> Between(DateTimeOffset start, DateTimeOffset end) =>
        Events.Where(e => EventSpan.Intersects(e.Start, e.End, start, end)).OrderByDescending(e => e.AllDay).ThenBy(e => e.Start);

    internal void DisplayDemo(IReadOnlyList<Appointment> events, IReadOnlyList<Todo> tasks)
    {
        if (!Demo) throw new InvalidOperationException();
        Events = events;
        Tasks = tasks;
        AsOf = DateTimeOffset.UtcNow;
    }

    public TaskPreview? PreviewToggle(string id) =>
        Demo && Tasks.FirstOrDefault(t => t.Id == id) is { } item
            ? new(item.Id, item.Revision, !item.Completed) : null;

    public Todo? Apply(TaskPreview preview)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == preview.Id);
        if (!Demo || task == null || task.Revision != preview.ExpectedRevision || task.Completed == preview.Completed)
            return null;
        var changed = task with { Completed = preview.Completed, Revision = task.Revision + 1,
            CompletedAt = preview.Completed ? DateTimeOffset.Now : null, CompletedDate = null };
        Tasks = Tasks.Select(t => t == task ? changed : t).ToArray();
        AsOf = DateTimeOffset.UtcNow;
        return changed;
    }
}
