using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;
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
    private readonly bool full;
    private bool navigating;
    internal string? CurrentList => smartList == TaskFilter.All ? listFilter : null;
    internal bool ListStyle => full || state.TaskSize == TaskCardSize.Long;
    internal string Search { get; set; } = "";
    internal TaskFilter SmartList => smartList;
    internal event Action? NavigationChanged;
    private string? listFilter;
    internal double CardHeight => 183 * (int)state.TaskSize;
    internal event Action? CardSizeChanged;
    internal event Action? SortChanged;
    internal event Action<EditorRequest>? Edit;
    internal event Action<Todo>? ToggleTask;
    internal event Action? ConnectRequested;
    internal event Action? ConnectRemindersRequested;

    internal TaskCard(CalendarBook book, PanelState state, Action menu, AccountWorkspace? accounts = null, SavedConnections? preferences = null, bool full = false)
    {
        this.full = full;
        this.accounts = accounts;
        this.preferences = preferences;
        this.state = state;
        this.book = book;
        InitializeComponent();
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (inline == null || saving || NoteChanged || PanelWindow.Interactive(e.OriginalSource, this)) return;
            ResetInline();
            Render();
        };
        if (full)
        {
            Width = Height = double.NaN;
            Background = Brushes.Transparent;
            Paper.Visibility = HeaderBar.Visibility = Visibility.Collapsed;
            Body.Margin = new(21, 0, 10, 13);
            Rows.Margin = new(0, 0, 8, 6);
            ShowCompleted.Click += (_, _) => ToggleCompleted();
            MatchTags.Click += (_, _) => ToggleTagMode();
        }
        Home.Click += (_, _) => Navigate(null);
        BindSelection();
        More.Click += (_, _) => menu();
        Add.Click += (_, _) => AddFrom(Add);
        void Bind(ToggleButton button, TaskFilter filter)
        {
            button.Checked += (_, _) =>
            {
                if (navigating) return;
                if (!CloseInline()) { button.IsChecked = false; return; }
                smartList = filter;
                listFilter = null;
                foreach (var other in SmartLists.Children.OfType<ToggleButton>())
                    if (button != other) other.IsChecked = false;
                Render();
            };
            button.Unchecked += (_, _) =>
            {
                if (navigating || smartList != filter) return;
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
            var menu = new AppMenu { PlacementTarget = Filter };
            void Choice(string? id, string label)
            {
                var choice = new MenuItem { Header = label, IsChecked = smartList == TaskFilter.All && id == listFilter };
                choice.Click += (_, _) => Navigate(id);
                menu.Items.Add(choice);
            }
            Choice(null, "全部");
            foreach (var (id, label) in book.TaskLists) Choice(id, ListLabel(id, label));
            Filter.ContextMenu = menu;
            menu.IsOpen = true;
        };
        Render();
    }

    private string ListLabel(string id, string fallback) => accounts?.Reminders?.DisplayList(id, fallback) ?? fallback;
    internal void AddFrom(FrameworkElement host, DateOnly? day = null, TimeOnly? clock = null)
    {
        if (state.Privacy || !book.Demo && state.Paused || Add.Visibility != Visibility.Visible || CompletedOnly) return;
        var selected = CurrentList;
        ReminderSeed? seed = day is { } date ? new("", "", date.ToDateTime(TimeOnly.MinValue), clock) : null;
        void OutlookTask()
        {
            if (book.Demo || accounts?.CanOpenTasks == true)
                Edit?.Invoke(new(NewTask: true, Destination: selected, Clock: clock,
                    Day: seed?.Day ?? (smartList is TaskFilter.Today or TaskFilter.Scheduled ? DateTime.Today : null)));
        }
        if (selected != null && book.ReminderLists.ContainsKey(selected))
        {
            if (accounts?.Reminders?.Target(selected)?.Writable == true)
                accounts.ReminderUI?.Create(host, selected, smartList, null, seed);
        }
        else if (selected == null && accounts?.ReminderUI is { CanCreate: true } ui)
            ui.Create(host, selected, smartList, accounts.CanOpenTasks ? OutlookTask : null, seed);
        else OutlookTask();
    }

    internal void Navigate(string? id) => Navigate(id, TaskFilter.All);

    internal void Navigate(string? id, TaskFilter filter) => ShowView(id, filter);

    internal bool ShowView(string? id, TaskFilter filter, bool completed = false, string query = "", string[]? tags = null,
        WindowRequest? options = null)
    {
        if (state.Privacy || !CloseInline()) return false;
        navigating = true;
        smartList = filter;
        listFilter = id;
        CompletedOnly = full && completed;
        TodayFilter.IsChecked = filter == TaskFilter.Today;
        ScheduledFilter.IsChecked = filter == TaskFilter.Scheduled;
        FlaggedFilter.IsChecked = filter == TaskFilter.Flagged;
        UrgentFilter.IsChecked = filter == TaskFilter.Urgent;
        navigating = false;
        selecting = false;
        selectedItems.Clear();
        Search = query;
        FilterTags = tags ?? [];
        if (FilterTags.Length < 2) anyTag = false;
        else if (options != null) anyTag = options.AnyTag == true;
        expanded = options?.ShowCompleted ?? expanded;
        splitToday = options?.GroupToday ?? splitToday;
        ResetGroups();
        Viewport.ScrollToTop();
        Render();
        NavigationChanged?.Invoke();
        return true;
    }

    internal void ReloadOrder() { order = null; orderError = false; fullOwners = null; }

    internal void Render()
    {
        if (cancelDrag != null)
        {
            if (state.Privacy || state.Paused) cancelDrag();
            else { redrawAfterDrag = true; return; }
        }
        if (!full)
        {
            Height = CardHeight;
            Clip = CalendarCard.Shell(new Size(Width, Height), 0);
            Paper.Data = CalendarCard.Shell(new Size(Width, Height), .5);
        }
        RememberFocus();
        if (accounts?.Reminders?.Delivery is { } delivery)
        {
            listFilter = delivery.Resolve(listFilter);
            if (inline is { IsReminder: true })
                inline = inline with { Id = delivery.Resolve(inline.Id)!, SourceId = delivery.Resolve(inline.SourceId),
                    ReminderVersion = delivery.Revision(inline.ReminderVersion) };
        }
        FontFamily = WidgetFonts.Text;
        bool dark = Palette.ResolveDark(state.Theme);
        var red = Palette.Color(dark ? "#FF6961" : "#CD3026");
        Resources["Overdue"] = red;
        TodayFilter.Foreground = Palette.Color(dark ? "#53ABFF" : "#0088FF");
        ScheduledFilter.Foreground = Palette.Color(dark ? "#FF453A" : "#FF383C");
        FlaggedFilter.Foreground = Palette.Color(dark ? "#FFB340" : "#FF9500");
        UrgentFilter.Foreground = Palette.Color(dark ? "#FF608C" : "#FF2D6F");
        var muted = Palette.Color(dark ? "#B0B0B8" : "#686B73");
        Resources["Secondary"] = muted;
        Resources["Ring"] = Palette.Color(dark ? "#95969D" : "#A1A3AA");
        Resources["DayAccent"] = Palette.Color(dark ? "#6EB5FF" : "#0564C8");
        Resources["Ink"] = Foreground = Palette.Color(dark ? "#F5F5F7" : full ? "#1D1D1F" : "#000000");
        Resources["Hover"] = Palette.Color(dark ? "#323236" : "#F2F2F7");
        Resources["Line"] = Palette.Color(dark ? "#505054" : "#D7D7D7");
        Paper.Fill = Palette.Alpha(dark ? "#242426" : "#FFFFFF", (byte)Math.Round(Math.Clamp(state.Opacity, .55, 1) * 255));
        Paper.Stroke = Palette.Color(dark ? "#1CFFFFFF" : "#14000000");
        if (Filter.ContextMenu is { } menu) { menu.IsOpen = false; Filter.ContextMenu = null; }
        if (listFilter != null && !book.TaskLists.ContainsKey(listFilter) &&
            !(full && (state.Privacy || state.Paused || book.Demo && listFilter == DemoWorkspace.TaskSource))) listFilter = null;
        bool multiple = !full && book.TaskLists.Count > 0 && !state.Privacy;
        Filter.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        bool acrossLists = smartList != TaskFilter.All;
        Filter.Content = multiple ? new TextBlock { Text = (acrossLists || listFilter == null ? "全部" : ListLabel(listFilter, book.TaskLists[listFilter])) + " ▾",
            TextTrimming = TextTrimming.CharacterEllipsis } : null;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var tasks = book.Tasks.Where(t => acrossLists ? t.Matches(smartList, today) :
                listFilter == null || ListId(t) == listFilter)
            .Where(MatchesQuery)
            .DistinctBy(t => (t.SourceId, t.Id)).ToArray();
        var done = tasks.Count(t => t.Completed);
        bool unconnected = !book.Demo && book.TaskList == null;
        bool live = full && !state.Privacy && (book.Demo || !state.Paused) && !unconnected;
        bool completion = live && !CompletedOnly && done != 0;
        bool tags = live && FilterTags.Length > 0;
        FilterBar.Visibility = completion || tags ? Visibility.Visible : Visibility.Collapsed;
        ShowCompleted.Visibility = CompletedCount.Visibility = completion ? Visibility.Visible : Visibility.Collapsed;
        CompletedCount.Text = completion ? $"已完成 {done} 项" : "";
        ShowCompleted.Content = expanded ? "隐藏" : "显示";
        AutomationProperties.SetName(ShowCompleted, expanded ? "隐藏已完成项目" : "显示已完成项目");
        ClearTags.Visibility = tags ? Visibility.Visible : Visibility.Collapsed;
        MatchTags.Visibility = tags && FilterTags.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        MatchTags.Content = anyTag ? "任一标签" : "所有标签";
        MatchTags.ToolTip = anyTag ? "改为同时包含所有标签" : "改为包含任一标签";
        Caption.Text = "待办";
        Caption.Foreground = red;
        Total.Text = unconnected || state.Privacy ? "" : (tasks.Length - done).ToString();
        Total.Foreground = Foreground;
        bool tracked = !state.Privacy && !state.Paused && accounts?.CanOpenTasks == true;
        var toggleTargets = tracked ? accounts!.TaskToggleTargets() : null;
        var ui = !state.Paused && !state.Privacy ? accounts?.ReminderUI : null;
        bool all = acrossLists || listFilter == null;
        bool newReminder = ui?.CanCreate == true && (all || accounts!.Reminders?.Target(listFilter)?.Writable == true);
        bool newOutlook = tracked && (all || !book.ReminderLists.ContainsKey(listFilter!));
        Add.Visibility = (book.Demo || newOutlook || newReminder) && !state.Privacy ? Visibility.Visible : Visibility.Collapsed;
        if (full) Body.Margin = new(21, 0, 10, Add.Visibility == Visibility.Visible && !CompletedOnly ? 65 : 13);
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
        ContextMenu = full && (state.Privacy || !book.Demo && state.Paused || unconnected)
            ? null : SortMenu(!state.Privacy && !unconnected);
        if (state.Privacy || !book.Demo && state.Paused)
        {
            selectedItems.Clear();
            selecting = false;
            if (!NoteChanged) ResetInline();
            shown = [];
        }
        SelectionBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        Rows.Children.Clear();
        ResultCount = 0;
        if (full && (state.Privacy || !book.Demo && state.Paused)) return;
        if (unconnected) { shown = []; selectedItems.Clear(); }
        if (unconnected && !state.Privacy && !state.Paused)
        {
            var failed = accounts?.Reminders?.Accounts.FirstOrDefault(a => a.Error != null);
            string? hint = failed != null ? $"{failed.Name} · 请检查连接" : null;
            Rows.Children.Add(new SourcePrompt(SourceKind.Reminders, dark,
                () => ConnectRemindersRequested?.Invoke(), hint));
            Rows.Children.Add(new SourcePrompt(SourceKind.Outlook, dark,
                () => ConnectRequested?.Invoke(), accounts?.OutlookHint));
            RecoverOrphan();
            return;
        }
        if (!state.Privacy)
        {
            var visible = Sorted(tasks.Where(t => CompletedOnly ? t.Completed : !t.Completed || expanded)).ToArray();
            ResultCount = CompletedOnly || HasSearch ? visible.Length : tasks.Length - done;
            shown = visible;
            var reminders = accounts?.Reminders;
            (bool Completed, string? Name, string? List, string? SectionId) Section(Todo t)
            {
                if (t.IsReminder && reminders?.Item(t.Id) is { } item && reminders.Section(item) is { } name)
                    return (t.Completed, name, t.SourceId, item.SectionId);
                return (t.Completed, null, null, null);
            }
            if (full) AddFullRows(visible, AddRow);
            else foreach (var section in visible.GroupBy(Section)
                .OrderBy(g => g.Key.Completed).ThenBy(g => g.Key.Name != null))
            {
                if (section.Key.Name is { } name)
                    Rows.Children.Add(new TextBlock { Text = name, ToolTip = name + (section.Key.SectionId == null ? "（本机分区）" : "（iCloud 分区）"),
                        Margin = new(2, 5, 0, 1), FontSize = 13, FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)Resources["DayAccent"] });
                var group = section.ToArray();
                foreach (var task in group) AddRow(task, group, 0);
            }
            SyncSelection();
            if (CurrentList is { } selected && reminders?.Target(selected) is { } target && Search.Length == 0)
                foreach (var section in target.List.Sections.Where(s => !visible.Any(t => reminders.Item(t.Id)?.SectionId == s.Id)))
                    Rows.Children.Add(full ? FullSection(section.Name, "空分区") :
                        new TextBlock { Text = section.Name, ToolTip = "空分区", FontWeight = FontWeights.SemiBold,
                            Foreground = (Brush)Resources["DayAccent"], FontSize = 14, Margin = new(2, 7, 0, 7) });
            void AddRow(Todo task, Todo[] group, int nested)
            {
                var item = task.IsReminder ? reminders?.Item(task.Id) : null;
                var row = new DockPanel { Tag = task };
                if (nested < 0 || !full && item?.ParentId != null) row.Margin = new Thickness(full ? 26 : 18, 0, 0, 0);
                bool open = inline?.Id == task.Id && inline.SourceId == task.SourceId && !selecting && (book.Demo || !state.Paused);
                bool decorated = open || ListStyle;
                if (!CompletedOnly && state.TaskSort == TaskOrder.Manual && !selecting) AddGrip(row, task, group);
                var check = new CheckBox { Width = 28, IsChecked = selecting ? selectedItems.Contains(task.Id) : task.Completed,
                    Margin = full ? new Thickness(0, 2, 0, 0) : default,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsEnabled = selecting || (task.IsReminder ? item is { Recurring: false } && ui?.CanEdit(item) == true :
                        book.Demo || toggleTargets?.Contains(task.Id) == true) };
                if (full && !selecting) check.Resources["CheckAccent"] = ListBrush(task.SourceId);
                AutomationProperties.SetName(check, task.Title);
                // UI Automation toggles the value without raising Click.
                void Preview(object sender, RoutedEventArgs args)
                {
                    if (selecting)
                    {
                        if (check.IsChecked == true) selectedItems.Add(task.Id); else selectedItems.Remove(task.Id);
                        SyncSelection();
                        return;
                    }
                    if (NoteChanged && inline?.Id == task.Id)
                    {
                        if (check.IsChecked != task.Completed)
                        {
                            check.IsChecked = task.Completed;
                            if (CloseInline()) Render();
                        }
                        return;
                    }
                    if (book.Demo) { ToggleTask?.Invoke(task); return; }
                    if (check.IsChecked == task.Completed) return;
                    if (!check.IsEnabled || state.Privacy || state.Paused) { check.IsChecked = task.Completed; return; }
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
                if (selecting) check.ToolTip = "选择提醒事项";
                else if (tracked || task.IsReminder) check.ToolTip = check.IsEnabled ?
                    (task.Completed ? "恢复待办" : "完成待办") : "点标题查看详情";
                row.Children.Add(check);
                // Compact list markers belong to the title line, not the entire
                // column. List names and notes always start at the same x.
                var heading = new DockPanel();
                var markers = decorated && !full ? heading : row;
                void Mark(string glyph, string name, string color)
                {
                    var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0),
                        Foreground = task.Completed ? muted : Palette.Color(color), ToolTip = name };
                    AutomationProperties.SetName(icon, name);
                    markers.Children.Add(icon);
                }
                if (!open && task.Flagged == true) Mark("\uE7C1", "旗标", dark ? "#FFAD49" : "#DC7100");
                if (!open && task.Urgent == true)
                {
                    var clock = new AlarmIcon { Width = 18, Height = 18, ToolTip = "紧急", Margin = new(-1, 0, 4, 0),
                        Foreground = task.Completed ? muted : Palette.Color(dark ? "#FF655D" : "#D4291D") };
                    AutomationProperties.SetName(clock, "紧急");
                    markers.Children.Add(clock);
                }
                if (!decorated && (task.Priority is TaskPriority.High or TaskPriority.Low || task.IsReminder && task.Priority == TaskPriority.Normal))
                {
                    var priority = new TextBlock
                    {
                        Text = task.Priority == TaskPriority.High ? "!!!" : task.Priority == TaskPriority.Normal ? "!!" : "!",
                        ToolTip = "优先级" + ReminderText.Priority(task.Priority),
                        Foreground = task.Completed ? muted : red,
                        FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0)
                    };
                    AutomationProperties.SetName(priority, (string)priority.ToolTip);
                    row.Children.Add(priority);
                }
                if (decorated)
                    foreach (var marker in row.Children.OfType<FrameworkElement>().Where(x => x is not CheckBox && x.Cursor != Cursors.SizeNS))
                    {
                        if (full) DockPanel.SetDock(marker, Dock.Right);
                        marker.VerticalAlignment = VerticalAlignment.Top;
                        marker.Margin = full ? new(7, 10, 3, 0) : new(0, 8, 4, 0);
                    }
                if (nested > 0) AddSubtaskToggle(row, task, nested);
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
                if (!open && !full && (!decorated || due != null || alarm.Length > 0))
                {
                    DockPanel.SetDock(date, Dock.Right);
                    if (decorated) { date.VerticalAlignment = VerticalAlignment.Top; date.Margin = new(5, 7, 1, 0); }
                    row.Children.Add(date);
                }
                if (open)
                {
                    var info = new Button { Content = AppMenu.Symbol("\uE946", 18), ToolTip = "详细信息",
                        VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 5, 0, 0),
                        Foreground = full ? ListBrush(task.SourceId) : Foreground };
                    AutomationProperties.SetName(info, "详细信息");
                    DockPanel.SetDock(info, Dock.Right);
                    info.Click += (_, _) => OpenTool(task, item, null);
                    row.Children.Add(info);
                }
                var label = new TextBlock { Text = task.Title, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = task.List + " · " + task.Title + (task.Priority is null ? "" : "\n优先级" + ReminderText.Priority(task.Priority)) + (alarm.Length == 0 ? "" : "\n" + alarm) };
                if (decorated && task.Priority != null && (task.IsReminder || task.Priority != TaskPriority.Normal))
                    label.Inlines.InsertBefore(label.Inlines.FirstInline, new System.Windows.Documents.Run(
                        task.Priority == TaskPriority.High ? "!!! " : task.Priority == TaskPriority.Normal ? "!! " : "! ")
                        { Foreground = task.Completed ? muted : full ? ListBrush(task.SourceId) : red,
                            FontWeight = FontWeights.SemiBold });
                if (task.Completed) { label.TextDecorations = TextDecorations.Strikethrough; label.Foreground = muted; }
                var edit = new Button { Content = label, Foreground = Foreground, MinHeight = 33, Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(edit, (selecting ? "选择 " : "展开 ") + task.Title);
                edit.Click += (_, _) =>
                {
                    if (selecting) check.IsChecked = check.IsChecked != true;
                    else ToggleInline(task, item);
                };
                if (decorated)
                {
                    var body = new StackPanel { Margin = full ? new(0, 0, 0, 1) : new(0, 0, 0, 5) };
                    var source = full ? FullLabel(task) : task.SourceId != null ? ListLabel(task.SourceId, task.List) : task.List;
                    label.FontSize = 15;
                    if (full)
                    {
                        label.TextWrapping = TextWrapping.Wrap;
                        label.LineHeight = 22;
                    }
                    if (open)
                    {
                        label.TextWrapping = TextWrapping.Wrap;
                        if (!full || !book.Demo && !task.IsReminder) body.Children.Add(edit);
                        InlineBody(body, task, item, source);
                    }
                    else
                    {
                        var overview = new StackPanel { Margin = full ? new(0, 6, 0, 6) : new(0, 5, 0, 2) };
                        edit.Content = overview;
                        if (heading.Children.Count > 0)
                        {
                            heading.Children.Add(label);
                            overview.Children.Add(heading);
                        }
                        else overview.Children.Add(label);
                        void Description(string text) => overview.Children.Add(new TextBlock { Text = text,
                            FontSize = full ? 14 : 13, Foreground = muted,
                            TextWrapping = full ? TextWrapping.Wrap : TextWrapping.NoWrap,
                            TextTrimming = full ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                            Margin = new(0, 1, 0, 0), LineHeight = full ? 20 : 19 });
                        if (!string.IsNullOrWhiteSpace(task.Notes))
                            Description(full ? task.Notes : task.Notes.Trim().ReplaceLineEndings(" "));
                        if (full) AddFullMetadata(overview, task, item, source, muted, red);
                        else Description(source);
                        body.Children.Add(edit);
                    }
                    row.Children.Add(body);
                }
                else row.Children.Add(edit);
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
                if (open) RestoreFocus(row);
            }
        }
        RecoverOrphan();
        if (Rows.Children.Count == 0)
            Rows.Children.Add(new TextBlock { Foreground = muted, FontSize = 16, Margin = new Thickness(0,full ? 135 : 25,0,0),
                HorizontalAlignment = full ? HorizontalAlignment.Center : HorizontalAlignment.Left,
                Text = state.Privacy ? "已隐藏内容" : HasSearch ? "未找到提醒事项" :
                    CompletedOnly ? "没有已完成的提醒事项" : !book.Demo && book.TaskList == null ?
                    "已暂停读取" : smartList switch
                    {
                        TaskFilter.Today => "今天没有未完成的待办", TaskFilter.Scheduled => "还没有计划的待办",
                        TaskFilter.Flagged => "没有标有旗标的待办", TaskFilter.Urgent => "没有紧急待办",
                        _ => "没有未完成的待办"
                    } });
    }
}
