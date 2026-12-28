namespace WindowsCalendar.Core;

public enum TaskOrder { Manual, Due, Created, Priority, Title }

public static class TaskOrdering
{
    // Nullable keys put unknown days last and date-only entries after timed entries on that day.
    public static IEnumerable<Todo> ByCompletion(IEnumerable<Todo> items) =>
        items.OrderByDescending(t => t.CompletionDay).ThenByDescending(t => t.CompletedAt)
            .ThenBy(t => t.SourceId, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal);

    public static DateOnly? ScheduledDay(Todo t) => t.DueDate ??
        (!t.UnresolvedReminder && t.RemindAt is { } at ? DateOnly.FromDateTime(at.LocalDateTime) : null);

    public static IEnumerable<Todo> Sort(IEnumerable<Todo> items, TaskOrder mode, bool reverse,
        IReadOnlyList<string>? order = null)
    {
        var sorted = items.OrderBy(t => t.Completed);
        switch (mode)
        {
            case TaskOrder.Title:
                return reverse ? sorted.ThenByDescending(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                    : sorted.ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase);
            case TaskOrder.Priority:
                return sorted.ThenBy(t => t.Priority == null)
                    .ThenBy(t => (reverse ? 1 : -1) * (int)(t.Priority ?? TaskPriority.Normal));
            case TaskOrder.Created:
                return sorted.ThenBy(t => !t.CreatedAt.HasValue).ThenBy(t => (reverse ? 1 : -1) * t.CreatedAt?.Ticks);
            case TaskOrder.Manual:
                var ranks = (order ?? []).Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
                return sorted.ThenBy(t => ranks.GetValueOrDefault(t.Id, int.MaxValue));
            default:
                return sorted.ThenBy(t => ScheduledDay(t) == null)
                    .ThenBy(t => (reverse ? -1 : 1) * ScheduledDay(t)?.DayNumber)
                    .ThenBy(t => (reverse ? -1 : 1) *
                        (t.UnresolvedReminder ? 0L : t.RemindAt?.LocalDateTime.TimeOfDay.Ticks ?? 0L));
        }
    }

    // A filtered drag or automation reorder must not shift anyone else's slots.
    public static string[] Replace(IReadOnlyList<string> slots, IReadOnlyList<string> desired)
    {
        var members = desired.ToHashSet();
        if (members.Count != desired.Count || !members.IsSubsetOf(slots)) throw new ChangeRejected("CONFLICT");
        int index = 0;
        return slots.Select(id => members.Contains(id) ? desired[index++] : id).ToArray();
    }
}
