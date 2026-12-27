using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

public partial class TaskCard : UserControl
{
    private readonly CalendarBook book;
    private readonly PanelState state;
    private readonly AccountWorkspace? accounts;
    private TaskFilter smartList;
    private bool expanded;
    private string? listFilter;
    internal double CardHeight => 183 * (int)state.TaskSize;
    internal event Action? CardSizeChanged;
    internal event Action? SortChanged;
    internal event Action<EditorRequest>? Edit;
    internal event Action<Todo>? ToggleTask;
    internal event Action? ConnectRequested;
    internal event Action? ConnectRemindersRequested;

    internal TaskCard(CalendarBook book, PanelState state, Action menu, AccountWorkspace? accounts = null, SavedConnections? preferences = null)
    {
        this.accounts = accounts;
        this.preferences = preferences;
        this.state = state;
        this.book = book;
        InitializeComponent();
        More.Click += (_, _) => menu();
        Add.Click += (_, _) =>
        {
            if (state.Privacy || !book.Demo && state.Paused) return;
            void OutlookTask() => Edit?.Invoke(new(NewTask: true));
            var selected = smartList == TaskFilter.All ? listFilter : null;
            if (accounts?.ReminderUI is { CanCreate: true } ui &&
                (selected == null || book.ReminderLists.ContainsKey(selected)))
                ui.Create(Add, selected, smartList, accounts.CanOpenTasks ? OutlookTask : null);
            else OutlookTask();
        };
        Completed.Click += (_, _) => { expanded = !expanded; Render(); };
        void Bind(ToggleButton button, TaskFilter filter)
        {
            button.Checked += (_, _) =>
            {
                smartList = filter;
                foreach (var other in SmartLists.Children.OfType<ToggleButton>())
                    if (button != other) other.IsChecked = false;
                Render();
            };
            button.Unchecked += (_, _) =>
            {
                if (smartList != filter) return;
                smartList = TaskFilter.All;
                Render();
            };
        }
        Bind(TodayFilter, TaskFilter.Today);
        Bind(ScheduledFilter, TaskFilter.Scheduled);
        Bind(FlaggedFilter, TaskFilter.Flagged);
        Bind(UrgentFilter, TaskFilter.Urgent);
        Filter.Click += (_, _) =>
        {
            if (state.Privacy) return;
            var menu = new ContextMenu { PlacementTarget = Filter };
            void Choice(string? id, string label)
            {
                var choice = new MenuItem { Header = label, IsChecked = smartList == TaskFilter.All && id == listFilter };
                choice.Click += (_, _) =>
                {
                    listFilter = id;
                    if (SmartLists.Children.OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true) is { } active)
                        active.IsChecked = false;
                    else Render();
                };
                menu.Items.Add(choice);
            }
            Choice(null, "全部清单");
            foreach (var (id, label) in book.TaskLists) Choice(id, label);
            Filter.ContextMenu = menu;
            menu.IsOpen = true;
        };
        Render();
    }

    internal void Render()
    {
        Height = CardHeight;
        Clip = CalendarCard.Shell(new Size(Width, Height), 0);
        Paper.Data = CalendarCard.Shell(new Size(Width, Height), .5);
        FontFamily = WidgetFonts.Text;
        bool dark = Palette.ResolveDark(state.Theme);
        var red = Palette.Color(dark ? "#FF453A" : "#FF383C");
        TodayFilter.Foreground = Palette.Color(dark ? "#53ABFF" : "#0088FF");
        ScheduledFilter.Foreground = red;
        FlaggedFilter.Foreground = Palette.Color(dark ? "#FFB340" : "#FF9500");
        UrgentFilter.Foreground = Palette.Color(dark ? "#FF608C" : "#FF2D6F");
        var muted = Palette.Color(dark ? "#98989D" : "#8A8A8D");
        Resources["Secondary"] = muted;
        Resources["DayAccent"] = Palette.Color(dark ? "#6EB5FF" : "#0564C8");
        Resources["Ink"] = Foreground = Palette.Color(dark ? "#F5F5F7" : "#000000");
        Resources["Hover"] = Palette.Color(dark ? "#323236" : "#F2F2F7");
        Resources["Line"] = Palette.Color(dark ? "#505054" : "#D7D7D7");
        Paper.Fill = Palette.Alpha(dark ? "#242426" : "#FFFFFF", (byte)Math.Round(Math.Clamp(state.Opacity, .55, 1) * 255));
        Paper.Stroke = Palette.Color(dark ? "#1CFFFFFF" : "#14000000");
        if (Filter.ContextMenu is { } menu) { menu.IsOpen = false; Filter.ContextMenu = null; }
        if (listFilter != null && !book.TaskLists.ContainsKey(listFilter)) listFilter = null;
        bool multiple = book.TaskLists.Count > 1 && !state.Privacy;
        Filter.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        bool acrossLists = smartList != TaskFilter.All;
        Filter.Content = multiple ? new TextBlock { Text = (acrossLists || listFilter == null ? "全部" : book.TaskLists[listFilter]) + " ▾",
            TextTrimming = TextTrimming.CharacterEllipsis } : null;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var tasks = book.Tasks.Where(t => acrossLists ? t.Matches(smartList, today) : listFilter == null || t.SourceId == listFilter)
            .DistinctBy(t => (t.SourceId, t.Id)).ToArray();
        var done = tasks.Count(t => t.Completed);
        bool unconnected = !book.Demo && book.TaskList == null;
        Caption.Text = unconnected || state.Privacy ? "待办" : $"待办 {tasks.Length - done}";
        Caption.Foreground = red;
        bool tracked = !state.Privacy && !state.Paused && accounts?.CanOpenTasks == true;
        var toggleTargets = tracked ? accounts!.TaskToggleTargets() : null;
        var ui = !state.Paused && !state.Privacy ? accounts?.ReminderUI : null;
        bool all = acrossLists || listFilter == null;
        bool newReminder = ui?.CanCreate == true && (all || accounts!.Reminders?.Target(listFilter)?.Writable == true);
        bool newOutlook = tracked && (all || !book.ReminderLists.ContainsKey(listFilter!));
        Add.Visibility = (book.Demo || newOutlook || newReminder) && !state.Privacy ? Visibility.Visible : Visibility.Collapsed;
        Add.ToolTip = newReminder ? (newOutlook ? "选择清单并新建待办" : "新建提醒事项") : "新建待办或日程";
        AutomationProperties.SetName(Add, (string)Add.ToolTip);
        Add.Foreground = red;
        SmartLists.Visibility = state.Privacy || unconnected ? Visibility.Collapsed : Visibility.Visible;
        string origin = state.Privacy ? "隐私模式" : book.Demo ? "离线演示" :
            book.TaskList == null ? "尚未连接" :
            $"{(tracked ? "Outlook" : "只读")}{SnapshotText.Changes(book.TaskStatus)} · {book.TasksReadAt:M/d HH:mm} · {book.TaskList}";
        if (!state.Privacy && !state.Paused && book.RemindersReadAt != null)
        {
            origin = $"iCloud 提醒事项 · {book.RemindersReadAt:M/d HH:mm}";
            if (book.TasksReadAt != null) origin += $"\nOutlook · {book.TasksReadAt:M/d HH:mm}{SnapshotText.Changes(book.TaskStatus)}";
            if (accounts?.Reminders?.Accounts.Any(a => a.Error != null) == true) origin += "\n部分提醒事项未能刷新，请在设置中检查。";
        }
        if (Window.GetWindow(this) is PanelWindow { OnDesktop: false }) origin += " · 兼容窗口";
        if (state.Paused) origin += " · 暂停";
        Caption.ToolTip = origin;
        if (ContextMenu != null) ContextMenu.IsOpen = false;
        ContextMenu = SortMenu(!state.Privacy && !unconnected);
        var showCompleted = expanded ? "隐藏已完成" : "显示已完成";
        Completed.ToolTip = showCompleted;
        Completed.Foreground = expanded ? (Brush)Resources["DayAccent"] : muted;
        AutomationProperties.SetName(Completed, showCompleted);
        Completed.Visibility = done == 0 || state.Privacy ? Visibility.Collapsed : Visibility.Visible;
        Rows.Children.Clear();
        if (unconnected && !state.Privacy && !state.Paused)
        {
            var failed = accounts?.Reminders?.Accounts.FirstOrDefault(a => a.Error != null);
            string? hint = failed != null ? $"{failed.Name} · 请检查连接" :
                accounts?.Reminders?.Accounts.Any(a => a.Busy) == true ? "正在读取已保存的清单…" : null;
            Rows.Children.Add(new SourcePrompt(SourceKind.Reminders, dark,
                () => ConnectRemindersRequested?.Invoke(), hint));
            Rows.Children.Add(new SourcePrompt(SourceKind.Outlook, dark,
                () => ConnectRequested?.Invoke(), accounts?.OutlookHint));
            return;
        }
        if (!state.Privacy)
        {
            var visible = Sorted(tasks.Where(t => !t.Completed || expanded)).ToArray();
            var groups = state.TaskSort == TaskOrder.Manual ? visible.GroupBy(t => t.Completed)
                .ToDictionary(g => g.Key, g => g.ToArray()) : null;
            var reminders = accounts?.Reminders;
            (bool Completed, string? Name, string? List, string? SectionId) Section(Todo t)
            {
                if (t.IsReminder && reminders?.Item(t.Id) is { } item && reminders.Section(item) is { } name)
                    return (t.Completed, name, t.SourceId, item.SectionId);
                return (t.Completed, null, null, null);
            }
            foreach (var section in visible.GroupBy(Section)
                .OrderBy(g => g.Key.Completed).ThenBy(g => g.Key.Name != null))
            {
                if (section.Key.Name is { } name)
                    Rows.Children.Add(new TextBlock { Text = name, ToolTip = name + (section.Key.SectionId == null ? "（本机分区）" : "（iCloud 分区）"),
                        Margin = new(2, 5, 0, 1), FontSize = 13, FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)Resources["DayAccent"] });
                foreach (var task in section) AddRow(task);
            }
            void AddRow(Todo task)
            {
                var item = task.IsReminder ? reminders?.Item(task.Id) : null;
                var row = new DockPanel { Tag = task };
                if (item?.ParentId != null) row.Margin = new Thickness(18, 0, 0, 0);
                if (groups != null) AddGrip(row, task, groups[task.Completed]);
                var check = new CheckBox { Width = 28, IsChecked = task.Completed,
                    IsEnabled = task.IsReminder ? item != null && ui?.CanEdit(item) == true :
                        book.Demo || toggleTargets?.Contains(task.Id) == true };
                AutomationProperties.SetName(check, task.Title);
                // UI Automation toggles the value without raising Click.
                void Preview(object sender, RoutedEventArgs args)
                {
                    if (book.Demo) { ToggleTask?.Invoke(task); return; }
                    if (check.IsChecked == task.Completed) return;
                    check.IsChecked = task.Completed;
                    if (!check.IsEnabled || state.Privacy || state.Paused) return;
                    if (task.IsReminder)
                    {
                        if (item != null) ui?.Complete(item);
                        return;
                    }
                    if (accounts?.CanOpenTasks == true)
                        Edit?.Invoke(new(Id: task.Id, Completed: !task.Completed, Revision: task.Revision));
                }
                check.Checked += Preview;
                check.Unchecked += Preview;
                if (tracked || task.IsReminder) check.ToolTip = check.IsEnabled ?
                    (task.Completed ? "恢复待办" : "完成待办") : "点标题查看详情";
                row.Children.Add(check);
                void Mark(string glyph, string name, string color)
                {
                    var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0),
                        Foreground = task.Completed ? muted : Palette.Color(color), ToolTip = name };
                    AutomationProperties.SetName(icon, name);
                    row.Children.Add(icon);
                }
                if (task.Flagged == true) Mark("\uE7C1", "旗标", dark ? "#FFAD49" : "#DC7100");
                if (task.Urgent == true)
                {
                    var clock = new AlarmIcon { Width = 18, Height = 18, ToolTip = "紧急", Margin = new(-1, 0, 4, 0),
                        Foreground = task.Completed ? muted : Palette.Color(dark ? "#FF655D" : "#D4291D") };
                    AutomationProperties.SetName(clock, "紧急");
                    row.Children.Add(clock);
                }
                if (task.Priority is TaskPriority.High or TaskPriority.Low)
                {
                    var priority = new TextBlock
                    {
                        Text = task.Priority == TaskPriority.High ? "!!!" : "↓",
                        ToolTip = "优先级" + ReminderText.Priority(task.Priority),
                        Foreground = task.Completed ? muted : Palette.Color(dark ? "#64ACFF" : "#0066CC"),
                        FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0)
                    };
                    AutomationProperties.SetName(priority, (string)priority.ToolTip);
                    row.Children.Add(priority);
                }
                if (ui?.Pending == task.Id)
                    Mark("\uE895", "正在保存", dark ? "#64ACFF" : "#0066CC");
                var due = task.DueDate;
                var date = new TextBlock { Text = due == null ? "无日期" : due < today ? "逾期" :
                    due == today ? "今天" : due == today.AddDays(1) ? "明天" : $"{due:M/d}",
                    FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = due < today && !task.Completed ? red : muted,
                    Margin = new Thickness(6,0,2,0), ToolTip = due?.ToString("D") };
                var alarm = ReminderText.Task(task.RemindAt, task.UnresolvedReminder);
                if (alarm.Length != 0)
                {
                    date.Text = (due == null ? "无截止日" : due < today ? "已逾期" : date.Text + "截止") + "\n" +
                        ReminderText.Task(task.RemindAt, task.UnresolvedReminder, compact: true);
                    if (item?.Time is { } time)
                    {
                        var day = due == today ? "今天" : due == today.AddDays(1) ? "明天" : $"{due:M/d}";
                        date.Text = $"{day}\n{time.LocalDateTime:HH:mm}";
                    }
                    date.FontSize = 11.5;
                    date.TextAlignment = TextAlignment.Right;
                    date.ToolTip = (due == null ? "无截止日" : $"{due:yyyy/M/d} 截止") + "\n" + alarm;
                }
                DockPanel.SetDock(date, Dock.Right);
                row.Children.Add(date);
                if (multiple && (acrossLists || listFilter == null))
                {
                    var labelText = item != null && reminders?.Target(item.SourceId) is { } target
                        ? target.List.Name + (target.Account.Region == "CN" ? " · 大陆" : " · 美国") : task.List;
                    var source = new TextBlock { Text = labelText, ToolTip = task.List, Foreground = muted,
                        MaxWidth = 82, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(5, 0, 2, 0) };
                    DockPanel.SetDock(source, Dock.Right);
                    row.Children.Add(source);
                }
                var label = new TextBlock { Text = task.Title, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = task.List + " · " + task.Title + (task.Priority is null ? "" : "\n优先级" + ReminderText.Priority(task.Priority)) + (alarm.Length == 0 ? "" : "\n" + alarm) };
                if (task.Completed) { label.TextDecorations = TextDecorations.Strikethrough; label.Foreground = muted; }
                if (task.IsReminder ? item != null && ui != null : book.Demo || tracked)
                {
                    var edit = new Button { Content = label, Foreground = Foreground, Padding = new Thickness(0),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetName(edit, "编辑 " + task.Title);
                    edit.Click += (_, _) =>
                    {
                        if (item != null) ui?.Open(item);
                        else if (!task.IsReminder) Edit?.Invoke(new(Id: task.Id));
                    };
                    row.Children.Add(edit);
                }
                else row.Children.Add(label);
                row.Background = Brushes.Transparent;
                if (task.IsReminder && item != null && ui != null) ui.Attach(row, item);
                else if (!task.IsReminder && (book.Demo || tracked))
                    ItemMenus.Attach(row, task.Id, task.Revision, task.Title, task.SourceId ?? DemoWorkspace.TaskSource,
                        false, check.IsEnabled, check.IsEnabled, check.IsEnabled && accounts?.CanMoveList(task.SourceId) == true,
                        request => Edit?.Invoke(request), task.Completed, task.DueDate, task.Priority,
                        () => !state.Privacy && (book.Demo || !state.Paused && accounts?.CanOpenTasks == true));
                else
                    ItemMenus.Attach(row, task.Id, task.Revision, task.Title, task.SourceId ?? "",
                        false, false, false, false,
                        _ => MessageBox.Show($"{label.ToolTip}\n{date.ToolTip}", "待办详细信息"),
                        active: () => !state.Privacy);
                Rows.Children.Add(row);
            }
        }
        if (Rows.Children.Count == 0)
            Rows.Children.Add(new TextBlock { Foreground = muted, FontSize = 16, Margin = new Thickness(0,25,0,0),
                Text = state.Privacy ? "已隐藏内容" : !book.Demo && book.TaskList == null ?
                    "已暂停读取" : smartList switch
                    {
                        TaskFilter.Today => "今天没有未完成的待办", TaskFilter.Scheduled => "还没有计划的待办",
                        TaskFilter.Flagged => "没有标有旗标的待办", TaskFilter.Urgent => "没有紧急待办",
                        _ => "没有未完成的待办"
                    } });
    }
}
