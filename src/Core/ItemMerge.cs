namespace WindowsCalendar.Core;

public enum ChangeField { Title, Notes, Location, Schedule, Completion, Deletion, Priority, Attachments }
public enum ConflictChoice { Local, Latest }

/// <summary>Compare copies of one verified identity. Null is evidence of deletion, never a failed read.</summary>
public sealed class ItemMerge
{
    public ItemData Baseline { get; }
    public ItemData? Local { get; }
    public ItemData? Latest { get; }
    public IReadOnlyList<ChangeField> Fields { get; }
    public bool HasConflict => Fields.Count != 0;

    private ItemMerge(ItemData baseline, ItemData? local, ItemData? latest)
    {
        Baseline = baseline;
        Local = local;
        Latest = latest;
        var fields = new List<ChangeField>();
        Merge(ConflictChoice.Latest, fields);
        Fields = fields.AsReadOnly();
    }

    public static ItemMerge Compare(ItemData baseline, ItemData? local, ItemData? latest)
    {
        foreach (var item in new[] { local, latest })
            if (item != null && (item.SourceId != baseline.SourceId || (item.When == null) != (baseline.When == null)))
                throw new ChangeRejected("TARGET_REQUIRED");
        return new(baseline, local, latest);
    }

    public ItemData? Resolve(ConflictChoice? preference = null)
    {
        if (HasConflict && !preference.HasValue) throw new ChangeRejected("CONFLICT");
        return Merge(preference ?? ConflictChoice.Latest, null);
    }

    private ItemData? Merge(ConflictChoice preference, List<ChangeField>? conflicts)
    {
        T Pick<T>(ChangeField field, T before, T mine, T theirs)
        {
            var equals = EqualityComparer<T>.Default;
            if (equals.Equals(mine, before) || equals.Equals(mine, theirs)) return theirs;
            if (equals.Equals(theirs, before)) return mine;
            conflicts?.Add(field);
            return preference == ConflictChoice.Local ? mine : theirs;
        }

        if (Local == null || Latest == null) return Pick(ChangeField.Deletion, Baseline, Local, Latest);
        // Start, end, all-day boundaries and associated alarm must move as a unit.
        static (EventSpan? When, DateOnly? DueDate, DateTimeOffset? RemindAt, int? ReminderMinutes, bool UnresolvedReminder,
            CalendarOptions? Options) Schedule(ItemData d) =>
            (d.When, d.DueDate, d.RemindAt, d.ReminderMinutes, d.UnresolvedReminder,
                d.Options == null ? null : (d.Options with { Attachments = null }).Compact());
        var timing = Pick(ChangeField.Schedule, Schedule(Baseline), Schedule(Local), Schedule(Latest));
        var files = Pick(ChangeField.Attachments, Baseline.Options?.Attachments,
            Local.Options?.Attachments, Latest.Options?.Attachments);
        return Latest with
        {
            Title = Pick(ChangeField.Title, Baseline.Title, Local.Title, Latest.Title),
            Notes = Pick(ChangeField.Notes, Baseline.Notes, Local.Notes, Latest.Notes),
            Location = Pick(ChangeField.Location, Baseline.Location, Local.Location, Latest.Location),
            Priority = Pick(ChangeField.Priority, Baseline.Priority, Local.Priority, Latest.Priority),
            Completed = Pick(ChangeField.Completion, Baseline.Completed, Local.Completed, Latest.Completed),
            When = timing.When, DueDate = timing.DueDate, RemindAt = timing.RemindAt,
            ReminderMinutes = timing.ReminderMinutes, UnresolvedReminder = timing.UnresolvedReminder, Options = ((timing.Options ?? new()) with { Attachments = files }).Compact()
        };
    }
}
