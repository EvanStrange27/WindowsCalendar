using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public partial class TaskCard
{
    private const int BatchSize = 120;
    private int pageLimit = BatchSize;
    private readonly HashSet<FullGroup> collapsed = [];
    private sealed record FullGroup(string? Source, string Title, DateOnly? Day, bool Done);
    private (ReminderAccount Account, int Number)[]? fullOwners;
    // DisplayOrder reads the saved calendar connections. Reuse its order for a whole
    // snapshot instead of loading those connections once per search keystroke.
    internal (ReminderAccount Account, int Number)[] FullOwners => fullOwners ??=
        accounts?.Reminders?.DisplayOrder().Select(p => (p.Account, p.Number)).ToArray() ?? [];
    internal bool CompletedOnly { get; private set; }
    internal int ResultCount { get; private set; }

    private void ResetGroups()
    {
        pageLimit = BatchSize;
        collapsed.Clear();
    }

    internal bool FinishEditing()
    {
        if (inline == null) return !saving;
        if (!CloseInline()) return false;
        // The application may keep running if another open window cancels exit.
        Render();
        return true;
    }

    internal void ManageList(string action, string? id)
    {
        if (state.Privacy || state.Paused || accounts?.ReminderUI is not { } ui || full && !FinishEditing()) return;
        ui.Manage(action, id, Navigate);
    }

    private string? ListId(Todo task) => task.SourceId ?? (book.Demo ? DemoWorkspace.TaskSource : null);

    private string FullLabel(Todo task) => ListId(task) is { } id ?
        ListLabel(id, book.TaskLists.GetValueOrDefault(id) ?? task.List) : task.List;

    private TextBlock FullSection(string name, string? hint = null) => new()
    {
        Text = name, ToolTip = hint ?? name, FontWeight = FontWeights.SemiBold, FontSize = 15,
        Margin = new(2, 9, 0, 2), Foreground = (Brush)Resources["Secondary"],
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    internal Brush ListBrush(string? id)
    {
        var color = accounts?.Reminders?.Target(id)?.List.Color;
        return Palette.Color(color != null && SavedSubscription.ValidColor(color) ? color :
            id != null && book.ReminderLists.ContainsKey(id) ? "#FF9500" : "#1385ED");
    }

    private bool MatchesQuery(Todo task)
    {
        if (string.IsNullOrWhiteSpace(Search)) return true;
        bool Has(string? value) => value?.Contains(Search, StringComparison.CurrentCultureIgnoreCase) == true;
        if (Has(task.Title) || Has(task.Notes) || Has(task.List) ||
            task.SourceId is { } id && Has(book.TaskLists.GetValueOrDefault(id))) return true;
        if (!task.IsReminder || accounts?.Reminders?.Item(task.Id) is not { } item) return false;
        return Has(item.Location?.Name) || Has(item.Url) || item.Tags.Any(t => Has("#" + t.TrimStart('#')));
    }

    private static DateOnly? ScheduledDay(Todo t) => t.DueDate ??
        (!t.UnresolvedReminder && t.RemindAt is { } alarm ? DateOnly.FromDateTime(alarm.LocalDateTime) : null);

    // Full-window smart lists use day and source groups. Manual sorting only reorders
    // the visible rows within one group, leaving the widget's other lists untouched.
    private void AddFullRows(Todo[] tasks, Action<Todo, Todo[]> add)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var labels = new Dictionary<string, string>();
        FullGroup Classify(Todo task)
        {
            if (task.Completed && !CompletedOnly) return new(null, "已完成", null, true);
            if (smartList == TaskFilter.Today)
            {
                bool late = ScheduledDay(task) < today;
                return new(null, late ? "已逾期" : "今天", late ? DateOnly.MinValue : today, false);
            }
            if (smartList == TaskFilter.Scheduled && ScheduledDay(task) is { } day)
                return new(null, day == today ? "今天" : day == today.AddDays(1) ? "明天" :
                    day.ToString(day.Year == today.Year ? "M月d日 dddd" : "yyyy年M月d日 dddd", Dates.Chinese), day, false);
            var id = ListId(task);
            if (CurrentList != null) return new(id, "", null, task.Completed);
            if (id == null) return new(null, task.List, null, task.Completed);
            if (!labels.TryGetValue(id, out var title)) labels[id] = title = FullLabel(task);
            return new(id, title, null, task.Completed);
        }

        var sourceOrder = FullOwners.SelectMany(p => p.Account.Batch?.Lists ?? []).Select(l => l.Id)
            .Concat(book.TaskLists.Keys).Distinct().Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var groups = tasks.GroupBy(Classify).OrderBy(g => g.Key.Done)
            .ThenBy(g => g.Key.Day).ThenBy(g => g.Key.Source is { } id ? sourceOrder.GetValueOrDefault(id) : 0);
        var displayed = new List<Todo>();
        int remaining = 0;
        foreach (var group in groups)
        {
            var key = group.Key;
            bool folded = collapsed.Contains(key);
            if (displayed.Count >= pageLimit && !folded)
            {
                remaining += group.Count();
                continue;
            }
            if (key.Title.Length != 0)
            {
                var ink = key.Day < today ? Palette.Color("#FF3B30") : key.Day != null || key.Source == null
                    ? (Brush)Resources["Secondary"] : ListBrush(key.Source);
                var line = new DockPanel { LastChildFill = true };
                var arrow = AppMenu.Symbol(folded ? "\uE76C" : "\uE70D", 12);
                arrow.Foreground = (Brush)Resources["Secondary"];
                DockPanel.SetDock(arrow, Dock.Right);
                line.Children.Add(arrow);
                line.Children.Add(new TextBlock { Text = key.Title, Foreground = ink, FontSize = 17,
                    FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var heading = new Button { Content = line, MinHeight = 34, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Margin = new(0, 6, 5, 0), ToolTip = folded ? "展开" : "折叠" };
                AutomationProperties.SetName(heading, heading.ToolTip + " · " + key.Title);
                heading.Click += (_, _) =>
                {
                    if (!CloseInline()) return;
                    if (!collapsed.Remove(key)) collapsed.Add(key);
                    Render();
                };
                Rows.Children.Add(heading);
                if (folded) continue;
            }
            var rows = group.Take(pageLimit - displayed.Count).ToArray();
            displayed.AddRange(rows);
            remaining += group.Count() - rows.Length;
            foreach (var section in rows.GroupBy(t =>
                         key.Source != null && accounts?.Reminders?.Item(t.Id) is { } item ?
                             (Name: accounts.Reminders.Section(item), Id: item.SectionId) : default)
                     .OrderBy(g => g.Key.Name != null))
            {
                if (section.Key.Name is { } name) Rows.Children.Add(FullSection(name));
                var siblings = section.ToArray();
                foreach (var task in siblings) add(task, siblings);
            }
        }
        shown = displayed.ToArray();
        if (remaining > 0)
        {
            var more = new Button { Content = $"再显示 {Math.Min(BatchSize, remaining)} 项", Height = 35,
                Foreground = (Brush)Resources["DayAccent"] };
            more.Click += (_, _) => { pageLimit += BatchSize; Render(); };
            Rows.Children.Add(more);
        }
    }

    // A list can disappear while it is being edited on another device. Keep an
    // unsaved local note accessible without offering to write to a different item.
    private void RecoverOrphan()
    {
        if (!full || !NoteChanged || notesBox != null || state.Privacy || !book.Demo && state.Paused) return;
        var warning = new StackPanel { Margin = new(3, 5, 4, 10) };
        warning.Children.Add(new TextBlock { Text = "原提醒事项已不在当前列表里。可以先复制未保存的备注。",
            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Resources["Secondary"] });
        var saved = new TextBox { Text = notes, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new(0), Padding = new(6),
            Foreground = Foreground, Background = (Brush)Resources["Hover"], Margin = new(0, 5, 0, 2) };
        AutomationProperties.SetName(saved, "未保存的备注");
        warning.Children.Add(saved);
        var dismiss = new Button { Content = "放弃更改", HorizontalAlignment = HorizontalAlignment.Right };
        dismiss.Click += (_, _) => { if (CloseInline()) Render(); };
        warning.Children.Add(dismiss);
        Rows.Children.Insert(0, warning);
    }

    private void AddFullMetadata(StackPanel panel, Todo task, ReminderItem? item, string source, Brush muted, Brush red)
    {
        var info = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5,
            Foreground = muted, Margin = new(0, 1, 0, 0) };
        void Part(string text, Brush color)
        {
            if (info.Inlines.Count != 0) info.Inlines.Add(new Run("  ·  "));
            info.Inlines.Add(new Run(text) { Foreground = color });
        }
        if (smartList is TaskFilter.Today or TaskFilter.Scheduled || task.Completed && !CompletedOnly)
            Part(source, muted);
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (task.DueDate is { } due)
        {
            string day = due == today ? "今天" : due == today.AddDays(1) ? "明天" :
                due == today.AddDays(-1) ? "昨天" : due.ToString(due.Year == today.Year ? "M月d日" : "yyyy年M月d日");
            Part(day + (item?.Time is { } time ? $" {time.LocalDateTime:HH:mm}" : ""),
                !task.Completed && due < today ? red : muted);
        }
        if ((item?.Time == null || task.DueDate == null) && (task.RemindAt != null || task.UnresolvedReminder))
            Part(ReminderText.Task(task.RemindAt, task.UnresolvedReminder, true), muted);
        if (item?.Recurring == true) Part(item.Repeat == null ? "重复" : RepeatPicker.Description(item.Repeat), muted);
        if (item is { Tags.Length: > 0 }) Part(string.Join(" ", item.Tags.Select(t => "#" + t.TrimStart('#'))), ListBrush(task.SourceId));
        if (info.Inlines.Count > 0) panel.Children.Add(info);
    }
}
