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
    private sealed record FullGroup(string? Source, string Title, DateOnly? Day, bool Done, int Part = 0);
    private readonly HashSet<(string Source, string? Id, string Name)> foldedSections = [];
    private readonly HashSet<(string? Source, string Id)> foldedParents = [];
    private bool splitToday = true;
    private (ReminderAccount Account, int Number)[]? fullOwners;
    // DisplayOrder reads the saved calendar connections. Reuse its order for a whole
    // snapshot instead of loading those connections once per search keystroke.
    internal (ReminderAccount Account, int Number)[] FullOwners => fullOwners ??=
        accounts?.Reminders?.DisplayOrder().Select(p => (p.Account, p.Number)).ToArray() ?? [];
    internal bool CompletedOnly { get; private set; }
    internal int ResultCount { get; private set; }
    internal string[] FilterTags { get; private set; } = [];
    internal bool HasSearch => Search.Length != 0 || FilterTags.Length != 0;
    private bool anyTag;

    private void ResetGroups()
    {
        pageLimit = BatchSize;
        collapsed.Clear();
        foldedSections.Clear();
        foldedParents.Clear();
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

    // Preserve the actual list color in the large heading, icon and completion
    // ring. Small labels need more contrast for bright yellows and dark blues.
    private Brush LegibleAccent(string? id)
    {
        var brush = ListBrush(id);
        if (brush is not SolidColorBrush { Color: var c }) return brush;
        double light = (.2126 * c.R + .7152 * c.G + .0722 * c.B) / 255;
        bool dark = Palette.ResolveDark(state.Theme);
        if (dark ? light >= .68 : light <= .45) return brush;
        double weight = dark ? .32 / (1 - light) : .45 / light;
        byte Shade(byte b) => (byte)Math.Round(dark ? 255 - weight * (255 - b) : b * weight);
        return new SolidColorBrush(Color.FromRgb(Shade(c.R), Shade(c.G), Shade(c.B)));
    }

    private bool MatchesQuery(Todo task)
    {
        if (FilterTags.Length != 0)
        {
            if (!task.IsReminder || accounts?.Reminders?.Item(task.Id) is not { } tagged) return false;
            bool HasTag(string match) => tagged.Tags.Any(tag =>
                ("#" + tag.TrimStart('#')).Equals(match, StringComparison.OrdinalIgnoreCase));
            if (!(anyTag ? FilterTags.Any(HasTag) : FilterTags.All(HasTag))) return false;
        }
        if (string.IsNullOrWhiteSpace(Search)) return true;
        bool Has(string? value) => value?.Contains(Search, StringComparison.CurrentCultureIgnoreCase) == true;
        if (Has(task.Title) || Has(task.Notes) || Has(task.List) ||
            task.SourceId is { } id && Has(book.TaskLists.GetValueOrDefault(id))) return true;
        if (!task.IsReminder || accounts?.Reminders?.Item(task.Id) is not { } item) return false;
        return Has(item.Location?.Name) || Has(item.Url) || item.Tags.Any(t => Has("#" + t.TrimStart('#')));
    }

    private void ToggleTagMode()
    {
        if (!full || FilterTags.Length < 2 || !CloseInline()) return;
        anyTag = !anyTag;
        ResetGroups();
        Render();
        NavigationChanged?.Invoke();
    }

    private static DateOnly? ScheduledDay(Todo t) => TaskOrdering.ScheduledDay(t);

    private static string CompletionLabel(DateOnly day, DateOnly today) =>
        day == today ? "今天" : day == today.AddDays(-1) ? "昨天" :
        day.ToString(day.Year == today.Year ? "M月d日 ddd" : "yyyy年M月d日 ddd", Dates.Chinese);

    // Full-window smart lists use day and source groups. Manual sorting only reorders
    // the visible rows within one group, leaving the widget's other lists untouched.
    private void AddFullRows(Todo[] tasks, Action<Todo, Todo[], int> add)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var labels = new Dictionary<string, string>();
        FullGroup Part(int part) => new(null, part switch { 1 => "上午", 2 => "下午", _ => "今晚" }, today, false, part);
        FullGroup Day(DateOnly day) => new(null, day == today ? "今天" : day == today.AddDays(1) ? "明天" :
            day == today.AddDays(2) ? "后天" : day.ToString(day.Year == today.Year ? "M月d日 ddd" :
                "yyyy年M月d日 ddd", Dates.Chinese), day, false);
        FullGroup Classify(Todo task)
        {
            if (CompletedOnly)
                return task.CompletionDay is { } completed
                    ? new(null, CompletionLabel(completed, today), completed, true)
                    : new(null, "完成时间未知", null, true);
            if (task.Completed) return new(null, "已完成", null, true);
            if (smartList == TaskFilter.Today)
            {
                bool late = ScheduledDay(task) < today;
                if (!late && splitToday && !task.UnresolvedReminder && task.RemindAt is { } at &&
                    DateOnly.FromDateTime(at.LocalDateTime) == today)
                {
                    int part = at.LocalDateTime.Hour switch { < 12 => 1, < 18 => 2, _ => 3 };
                    return Part(part);
                }
                return new(null, late ? "已逾期" : "今天", late ? DateOnly.MinValue : today, false);
            }
            if (smartList == TaskFilter.Scheduled && ScheduledDay(task) is { } day)
                return Day(day);
            var id = ListId(task);
            if (CurrentList != null) return new(id, "", null, task.Completed);
            if (id == null) return new(null, task.List, null, task.Completed);
            if (!labels.TryGetValue(id, out var title)) labels[id] = title = FullLabel(task);
            return new(id, title, null, task.Completed);
        }

        var sourceOrder = FullOwners.SelectMany(p => p.Account.View?.Lists ?? []).Select(l => l.Id)
            .Concat(book.TaskLists.Keys).Distinct().Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var groups = tasks.GroupBy(Classify).ToDictionary(g => g.Key, g => g.ToArray());
        if (!CompletedOnly && smartList == TaskFilter.Today && splitToday)
            for (int part = 1; part <= 3; part++) groups.TryAdd(Part(part), []);
        if (!CompletedOnly && smartList == TaskFilter.Scheduled)
            for (int offset = 0; offset < 7; offset++) groups.TryAdd(Day(today.AddDays(offset)), []);
        var ordered = CompletedOnly ? groups.OrderByDescending(g => g.Key.Day) :
            groups.OrderBy(g => g.Key.Done).ThenBy(g => g.Key.Day).ThenBy(g => g.Key.Part)
            .ThenBy(g => g.Key.Source is { } id ? sourceOrder.GetValueOrDefault(id) : 0);
        var displayed = new List<Todo>();
        int remaining = 0;
        DateOnly? lastMonth = null;
        foreach (var (key, group) in ordered)
        {
            bool folded = collapsed.Contains(key);
            if (displayed.Count >= pageLimit && !folded)
            {
                remaining += group.Length;
                continue;
            }
            if (!CompletedOnly && key.Day is { } scheduled && scheduled >= today.AddDays(7))
            {
                var month = new DateOnly(scheduled.Year, scheduled.Month, 1);
                if (lastMonth != month)
                {
                    lastMonth = month;
                    var monthName = month.ToString(month.Year == today.Year ? "M月" : "yyyy年M月", Dates.Chinese);
                    Rows.Children.Add(new TextBlock { Text = monthName + (month <= today.AddDays(6) ? "其他时间" : ""),
                        FontSize = 19, FontWeight = FontWeights.Bold, Margin = new(0, 16, 0, 7), Foreground = Foreground });
                }
            }
            if (group.Length == 0)
            {
                AddEmptyTime(key);
                continue;
            }
            if (key.Title.Length != 0)
            {
                var ink = !key.Done && key.Day < today ? (Brush)Resources["Overdue"] :
                    key.Day != null || key.Source == null ? Foreground : LegibleAccent(key.Source);
                AddHeading(key.Title, ink, group.Length, collapsed, key);
                if (folded) continue;
            }
            // Each completion has its own place in time, including a child finished after its parent.
            if (CompletedOnly)
            {
                int take = Math.Min(pageLimit - displayed.Count, group.Length);
                foreach (var task in group.Take(take))
                {
                    displayed.Add(task);
                    add(task, group, 0);
                }
                remaining += group.Length - take;
                continue;
            }
            // Resolve families within this exact list, day and completion filter before
            // pagination. A child still stands alone when its parent is filtered out.
            var hierarchy = new ReminderHierarchy(accounts?.Reminders, group, key.Source);
            foreach (var section in hierarchy.Sections)
            {
                if (section.Key is { } sk)
                {
                    if (displayed.Count < pageLimit)
                        AddHeading(sk.Name, (Brush)Resources["Secondary"], section.Count(), foldedSections, sk, true);
                    if (foldedSections.Contains(sk)) continue;
                }
                var entries = new List<(Todo Parent, Todo[] Children, int Total)>();
                foreach (var task in section)
                {
                    var nested = hierarchy.Children(task);
                    bool visible = nested.Length != 0 && !foldedParents.Contains((task.SourceId, task.Id));
                    int free = pageLimit - displayed.Count;
                    if (free <= 0)
                    {
                        remaining += 1 + (visible ? nested.Length : 0);
                        continue;
                    }
                    var children = visible ? nested.Take(free - 1).ToArray() : [];
                    if (visible) remaining += nested.Length - children.Length;
                    entries.Add((task, children, nested.Length));
                    displayed.Add(task);
                    displayed.AddRange(children);
                }
                var siblings = entries.Select(x => x.Parent).ToArray();
                foreach (var (task, children, count) in entries)
                {
                    add(task, siblings, count);
                    foreach (var child in children) add(child, children, -1);
                }
            }
            if (key.Day is { } day && day >= today && !key.Done && !selecting &&
                Add.Visibility == Visibility.Visible && (key.Part > 0 || smartList == TaskFilter.Scheduled))
                Rows.Children.Add(AddForTime(key));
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

    private void AddEmptyTime(FullGroup key)
    {
        if (Rows.Children.Count != 0) Rows.Children.Add(new Border { Height = 1,
            Background = (Brush)Resources["Line"], Opacity = .52 });
        bool editable = Add.Visibility == Visibility.Visible && !selecting;
        var text = new TextBlock { Text = key.Title, FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Resources["Secondary"], Opacity = .86, VerticalAlignment = VerticalAlignment.Center };
        if (editable && key is { Part: 0, Title: "今天" })
        {
            text.Foreground = Foreground;
            text.Opacity = 1;
            text.FontSize = 18;
            Rows.Children.Add(text);
            Rows.Children.Add(AddForTime(key));
        }
        else if (editable) Rows.Children.Add(AddForTime(key, text));
        else
        {
            text.Height = 38;
            Rows.Children.Add(text);
        }
    }

    private Button AddForTime(FullGroup key, TextBlock? label = null)
    {
        var date = key.Day!.Value;
        TimeOnly? time = key.Part switch { 1 => new(9, 0), 2 => new(14, 0), 3 => new(19, 0), _ => null };
        string hint = $"新建提醒事项 · {date:yyyy年M月d日}" + (time is { } at ? $" {at:HH:mm}" : "");
        var button = new Button { MinHeight = label == null ? 32 : 40, Margin = new(-4, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left, ToolTip = hint, Tag = (date, time) };
        button.Content = (object?)label ?? new System.Windows.Shapes.Ellipse
        {
            Width = 19, Height = 19, Stroke = (Brush)Resources["Ring"], StrokeThickness = 1.6,
            StrokeDashArray = [0.45, 1.85], StrokeDashCap = PenLineCap.Round, Margin = new(0, 0, 0, 2)
        };
        AutomationProperties.SetName(button, hint);
        button.Click += (_, _) => AddFrom(button, date, time);
        return button;
    }

    private void ToggleFold<T>(HashSet<T> folded, T key)
    {
        if (!CloseInline()) return;
        if (!folded.Remove(key)) folded.Add(key);
        Render();
    }

    private void AddHeading<T>(string title, Brush ink, int count, HashSet<T> set, T key, bool section = false)
    {
        bool folded = set.Contains(key);
        var line = new DockPanel();
        var arrow = AppMenu.Symbol(folded ? "\uE76C" : "\uE70D", 11);
        DockPanel.SetDock(arrow, Dock.Right);
        line.Children.Add(arrow);
        if (folded)
        {
            var number = new TextBlock { Text = count.ToString(), FontSize = 13, Margin = new(8, 0, 9, 0) };
            DockPanel.SetDock(number, Dock.Right);
            line.Children.Add(number);
        }
        line.Children.Add(new TextBlock { Text = title, Foreground = ink, FontSize = section ? 15 : 17,
            FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var heading = new Button { Content = line, MinHeight = section ? 29 : 33,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new(-4, Rows.Children.Count == 0 ? 0 : 9, 0, 0),
            ToolTip = (folded ? "展开" : "折叠") + " · " + title };
        AutomationProperties.SetName(heading, (string)heading.ToolTip);
        heading.Click += (_, _) => ToggleFold(set, key);
        Rows.Children.Add(heading);
    }

    private void AddSubtaskToggle(DockPanel row, Todo task, int count)
    {
        var key = (task.SourceId, task.Id);
        bool folded = foldedParents.Contains(key);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = count.ToString(), FontSize = 12, Margin = new(0, 0, 6, 0) });
        panel.Children.Add(AppMenu.Symbol(folded ? "\uE76C" : "\uE70D", 11));
        var toggle = new Button { Content = panel, ToolTip = folded ? "展开子任务" : "折叠子任务",
            VerticalAlignment = VerticalAlignment.Top, Height = 31, Margin = new(4, 4, 0, 0) };
        AutomationProperties.SetName(toggle, toggle.ToolTip + " · " + task.Title);
        DockPanel.SetDock(toggle, Dock.Right);
        toggle.Click += (_, _) => ToggleFold(foldedParents, key);
        row.Children.Add(toggle);
    }

    // A list can disappear while it is being edited on another device. Keep an
    // unsaved local note accessible without offering to write to a different item.
    private void RecoverOrphan()
    {
        if (!full || !NoteChanged || notesBox != null || state.Privacy || !book.Demo && state.Paused) return;
        var warning = new StackPanel { Margin = new(3, 5, 4, 10) };
        warning.Children.Add(new TextBlock { Text = "原提醒事项已不在当前列表里。可以先复制未保存的内容。",
            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Resources["Secondary"] });
        var saved = new TextBox { Text = title != inline?.Title ? title + Environment.NewLine + notes : notes,
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new(0), Padding = new(6),
            Foreground = Foreground, Background = (Brush)Resources["Hover"], Margin = new(0, 5, 0, 2) };
        AutomationProperties.SetName(saved, "未保存的内容");
        warning.Children.Add(saved);
        var dismiss = new Button { Content = "放弃更改", HorizontalAlignment = HorizontalAlignment.Right };
        dismiss.Click += (_, _) => { if (CloseInline()) Render(); };
        warning.Children.Add(dismiss);
        Rows.Children.Insert(0, warning);
    }

    private void AddFullMetadata(StackPanel panel, Todo task, ReminderItem? item, string source, Brush muted, Brush red)
    {
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13,
            Foreground = muted, Margin = new(0, 1, 0, 0), LineHeight = 19 };
        void Part(string text, Brush color)
        {
            if (info.Inlines.Count != 0) info.Inlines.Add(new Run("  ·  "));
            info.Inlines.Add(new Run(text) { Foreground = color });
        }
        if (smartList is TaskFilter.Today or TaskFilter.Scheduled || task.Completed)
            Part(source, muted);
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (task.DueDate is { } due)
        {
            string day = due == today ? "今天" : due == today.AddDays(1) ? "明天" :
                due == today.AddDays(-1) ? "昨天" : due.ToString(due.Year == today.Year ? "M月d日" : "yyyy年M月d日");
            var late = !task.Completed && (due < today || due == today && item?.Time < DateTimeOffset.Now);
            if (smartList == TaskFilter.Scheduled && !task.Completed)
            {
                if (item?.Time is { } scheduled) Part(scheduled.LocalDateTime.ToString("HH:mm"), late ? red : muted);
            }
            else Part(day + (item?.Time is { } time ? $" {time.LocalDateTime:HH:mm}" : ""), late ? red : muted);
        }
        if ((item?.Time == null || task.DueDate == null) && (task.RemindAt != null || task.UnresolvedReminder))
            Part(ReminderText.Task(task.RemindAt, task.UnresolvedReminder, true), muted);
        if (item?.Recurring == true) Part(item.Repeat == null ? "重复" : RepeatPicker.Description(item.Repeat), muted);
        if (item?.Location is { } place) Part((place.Leaving ? "离开" : "到达") + place.Name, muted);
        if (item is { ImageCount: > 0 }) Part($"{item.ImageCount} 张图像", muted);
        if (item is { Tags.Length: > 0 }) Part(string.Join(" ", item.Tags.Select(t => "#" + t.TrimStart('#'))),
            (Brush)Resources["DayAccent"]);
        if (info.Inlines.Count > 0)
        {
            info.ToolTip = info.Text;
            panel.Children.Add(info);
        }
        if (CompletedOnly && task.CompletionDay is { } completed)
        {
            var text = task.CompletedAt is { } at
                ? $"完成时间　{CompletionLabel(completed, today)} {at.LocalDateTime:HH:mm}"
                : "完成日期　" + CompletionLabel(completed, today);
            panel.Children.Add(new TextBlock { Text = text, Foreground = muted, FontSize = 13,
                TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
        }
    }
}
