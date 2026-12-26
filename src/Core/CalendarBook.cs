namespace WindowsCalendar.Core;

public sealed record Appointment(string Id, string Title, DateTimeOffset Start, DateTimeOffset End,
    string SourceId, string SourceName, bool AllDay = false, string? Accent = null,
    int Revision = 1, string? Location = null, string? Notes = null, int? ReminderMinutes = null, string? Zone = null,
    bool UnresolvedReminder = false, bool Recurring = false);

public sealed record Todo(string Id, string Title, DateOnly? DueDate, bool Completed = false,
    int Revision = 1, string List = "个人任务", string? Notes = null, DateTimeOffset? RemindAt = null,
    string? SourceId = null, bool UnresolvedReminder = false);

public sealed record TaskPreview(string Id, int ExpectedRevision, bool Completed);

public enum CalendarCoverage { NotRead, OutsideRange, Partial, Complete }

public sealed record SnapshotStatus(DateTimeOffset ReadAt, int Pending = 0, int Uncertain = 0);

/// <summary>Owned by the desktop dispatcher. Updating the view does not imply a new provider read.</summary>
public sealed class CalendarBook
{
    public bool Demo { get; }
    public DateTimeOffset AsOf { get; private set; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<Appointment> Events { get; private set; } = [];
    public IReadOnlyList<Todo> Tasks { get; private set; } = [];
    public string? TaskList { get; private set; }
    public SnapshotStatus? TaskStatus { get; private set; }
    public SnapshotStatus? CalendarStatus { get; private set; }
    public DateTimeOffset? TasksReadAt => TaskStatus?.ReadAt.ToLocalTime();
    public DateTimeOffset? EventsReadAt => CalendarStatus?.ReadAt.ToLocalTime();
    public int UnsupportedEvents { get; private set; }

    private DateOnly eventsFrom, eventsUntil;

    public CalendarCoverage CoverageOn(DateOnly day)
    {
        if (Demo) return CalendarCoverage.Complete;
        if (EventsReadAt == null) return CalendarCoverage.NotRead;
        if (day < eventsFrom || day >= eventsUntil) return CalendarCoverage.OutsideRange;
        return UnsupportedEvents > 0 ? CalendarCoverage.Partial : CalendarCoverage.Complete;
    }

    public void ClearCalendarSnapshot()
    {
        if (Demo) throw new InvalidOperationException("Demo cannot clear account data.");
        Events = [];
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
        Events = events.ToArray();
        eventsFrom = from;
        eventsUntil = untilExclusive;
        CalendarStatus = status ?? new(DateTimeOffset.UtcNow);
        UnsupportedEvents = unsupported;
    }

    public void DisplayOutlookSnapshot(string list, IEnumerable<Todo> tasks, SnapshotStatus? status = null)
    {
        if (Demo) throw new InvalidOperationException("Demo cannot display account data.");
        Tasks = tasks.ToArray();
        TaskList = list;
        TaskStatus = status ?? new(DateTimeOffset.UtcNow);
    }

    public void ClearOutlookSnapshot()
    {
        if (Demo) throw new InvalidOperationException("Demo cannot clear account data.");
        Tasks = [];
        TaskList = null;
        TaskStatus = null;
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
        Events.Where(e => e.Start < end && e.End > start).OrderByDescending(e => e.AllDay).ThenBy(e => e.Start);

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
        var changed = task with { Completed = preview.Completed, Revision = task.Revision + 1 };
        Tasks = Tasks.Select(t => t == task ? changed : t).ToArray();
        AsOf = DateTimeOffset.UtcNow;
        return changed;
    }
}
