using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// CloudKit supports one parent level here. Keep unmatched, cyclic or cross-list
// references visible as regular rows instead of letting them hide a reminder.
internal sealed class ReminderHierarchy
{
    private readonly Dictionary<(string? Source, string Id), Todo[]> children;
    internal IEnumerable<IGrouping<(string Source, string? Id, string Name)?, Todo>> Sections { get; }

    internal ReminderHierarchy(ReminderManager? manager, Todo[] tasks, string? sectionSource)
    {
        ReminderItem? Item(Todo t) => t.IsReminder && manager?.Item(t.Id) is { } item &&
            item.SourceId == t.SourceId ? item : null;

        var roots = tasks.Where(t => Item(t) is { ParentId: null }).Select(t => (t.SourceId, t.Id)).ToHashSet();
        string? Parent(Todo t) => Item(t)?.ParentId is { } id && roots.Contains((t.SourceId, id)) ? id : null;
        children = tasks.Where(t => Parent(t) != null).GroupBy(t => (t.SourceId, Parent(t)!))
            .ToDictionary(g => g.Key, g => g.ToArray());

        var source = manager?.Target(sectionSource);
        var sections = (source?.List.Sections ?? []).Select((s, i) => (s.Id, s.Name, Index: i))
            .ToDictionary(s => s.Id);
        (string, string?, string)? Section(Todo task)
        {
            if (source == null || Item(task) is not { } item) return null;
            if (item.SectionId is { } id && sections.TryGetValue(id, out var section))
                return (item.SourceId, id, section.Name);
            return source.Account.Saved?.Sections.GetValueOrDefault(task.Id) is { } local
                ? (item.SourceId, null, local) : null;
        }
        Sections = tasks.Where(t => Parent(t) == null).GroupBy(Section)
            .OrderBy(g => g.Key is not { } key ? -1 : key.Item2 is { } id ? sections[id].Index : int.MaxValue);
    }

    internal Todo[] Children(Todo task) => children.GetValueOrDefault((task.SourceId, task.Id)) ?? [];
}
