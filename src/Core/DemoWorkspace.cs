namespace WindowsCalendar.Core;

/// <summary>The editable, local-only sample book. All edits follow the same revision and draft rules.</summary>
public sealed class DemoWorkspace
{
    public const string TaskSource = "list_demo";
    public const string Work = "cal_work";
    public const string Life = "cal_life";
    public static string Zone => TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana)
        ? iana : TimeZoneInfo.Local.Id;
    private readonly CalendarBook book;
    public ChangeQueue Queue { get; }
    public event Action? Changed;

    public static string SourceName(string id) => id switch
    {
        Work => "工作", Life => "生活", TaskSource => "个人任务",
        _ => throw new ChangeRejected("TARGET_REQUIRED")
    };

    public DemoWorkspace(CalendarBook book, IWorkspaceStore store)
    {
        if (!book.Demo) throw new InvalidOperationException("Account data is not a demo workspace.");
        this.book = book;
        if (store.List<LocalItem>(Section.Entry).Count == 0)
        {
            var initial = book.Events.Select(e => new ItemData(e.SourceId, e.Title, e.Notes,
                When: new(e.Start, e.End, e.Zone ?? Zone, e.AllDay), Location: e.Location))
                .Concat(book.Tasks.Select(t => new ItemData(TaskSource, t.Title, t.Notes, t.DueDate, t.Completed, Priority: t.Priority)));
            store.Commit(initial.Select(i => new StoreEdit(Section.Entry, Guid.NewGuid(), 0, new LocalItem(i, false))).ToArray());
        }
        Queue = new ChangeQueue(store);
        Project();
    }

    public ItemChange Edit(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var key) || Queue.Item(key) is not { Value.Deleted: false } row)
            throw new ChangeRejected("NOT_FOUND");
        return new(Guid.NewGuid(), row.Id, row.Revision, row.Value.Data, Baseline: row.Value.Data);
    }

    public EditReview? Review(ItemChange draft) => Queue.Review(draft);
    public ItemChange Resolve(EditReview review, ConflictChoice? choice = null) => Queue.Resolve(review, choice);
    public ItemChange CopyDeletedDraft(EditReview review) => Queue.CopyDeletedDraft(review);

    public Operation Apply(ItemChange request, DateTimeOffset now)
    {
        if (request.Data.When == null ? request.Data.SourceId != TaskSource : request.Data.SourceId is not (Work or Life))
            throw new ChangeRejected("TARGET_REQUIRED");
        var operation = Queue.Submit(request, now, localOnly: true);
        Project();
        return operation;
    }

    public Operation Delete(string id, DateTimeOffset now) => Apply(Edit(id) with { Delete = true }, now);

    public void Undo(Guid requestId, DateTimeOffset now)
    {
        Queue.UndoDelete(requestId, now);
        Project();
    }

    public void Toggle(Todo task, DateTimeOffset now)
    {
        var current = Edit(task.Id);
        if (current.ExpectedRevision != task.Revision || current.Data.When != null)
            throw new ChangeRejected("CONFLICT");
        Apply(current with { Data = current.Data with { Completed = !task.Completed } }, now);
    }

    internal void Refresh() => Project();

    private void Project()
    {
        var events = new List<Appointment>();
        var tasks = new List<Todo>();
        foreach (var row in Queue.Items.Where(r => !r.Value.Deleted))
        {
            var value = row.Value.Data;
            string id = row.Id.ToString("N");
            int revision = checked((int)row.Revision);
            if (value.When is { } when)
                events.Add(new(id, value.Title, when.Start, when.End, value.SourceId, SourceName(value.SourceId),
                    when.AllDay, Revision: revision, Location: value.Location, Notes: value.Notes,
                    ReminderMinutes: value.ReminderMinutes, Zone: when.Zone, UnresolvedReminder: value.UnresolvedReminder)
                    { Options = value.Options });
            else
                tasks.Add(new(id, value.Title, value.DueDate, value.Completed, revision, SourceName(value.SourceId),
                    value.Notes, value.RemindAt, Priority: value.Priority, CreatedAt: row.Value.CreatedAt)
                    { CompletedAt = row.Value.CompletedAt });
        }
        book.DisplayDemo(events.OrderBy(e => e.Start).ToArray(), tasks.OrderBy(t => t.DueDate ?? DateOnly.MaxValue).ToArray());
        Changed?.Invoke();
    }
}
