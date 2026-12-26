using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

public partial class TaskCard : UserControl
{
    private readonly CalendarBook book;
    private readonly PanelState state;
    private readonly AccountWorkspace? accounts;
    private bool expanded;
    private string? listFilter;
    internal event Action<EditorRequest>? Edit;
    internal event Action<Todo>? ToggleTask;
    internal event Action? ConnectRequested;

    internal TaskCard(CalendarBook book, PanelState state, Action menu, AccountWorkspace? accounts = null)
    {
        this.accounts = accounts;
        this.state = state;
        this.book = book;
        InitializeComponent();
        Clip = CalendarCard.Shell(new Size(395,183), 0);
        Paper.Data = CalendarCard.Shell(new Size(395,183), .5);
        More.Click += (_, _) => menu();
        Add.Click += (_, _) => Edit?.Invoke(new(NewTask: true));
        Completed.Click += (_, _) => { expanded = !expanded; Render(); };
        Filter.Click += (_, _) =>
        {
            if (state.Privacy) return;
            var menu = new ContextMenu { PlacementTarget = Filter };
            void Choice(string? id, string label)
            {
                var choice = new MenuItem { Header = label, IsChecked = id == listFilter };
                choice.Click += (_, _) => { listFilter = id; Render(); };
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
        FontFamily = WidgetFonts.Text;
        bool dark = Palette.ResolveDark(state.Theme);
        var red = Palette.Color(dark ? "#FF453A" : "#FF383C");
        var muted = Palette.Color(dark ? "#98989D" : "#8A8A8D");
        Resources["Secondary"] = muted;
        Resources["Ink"] = Foreground = Palette.Color(dark ? "#F5F5F7" : "#000000");
        Resources["Hover"] = Palette.Color(dark ? "#323236" : "#F2F2F7");
        Resources["Line"] = Palette.Color(dark ? "#505054" : "#D7D7D7");
        Paper.Fill = Palette.Alpha(dark ? "#242426" : "#FFFFFF", (byte)Math.Round(Math.Clamp(state.Opacity, .55, 1) * 255));
        Paper.Stroke = Palette.Color(dark ? "#1CFFFFFF" : "#14000000");
        if (Filter.ContextMenu is { } menu) { menu.IsOpen = false; Filter.ContextMenu = null; }
        if (listFilter != null && !book.TaskLists.ContainsKey(listFilter)) listFilter = null;
        bool multiple = book.TaskLists.Count > 1 && !state.Privacy;
        Filter.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        Filter.Content = multiple ? new TextBlock { Text = (listFilter == null ? "全部" : book.TaskLists[listFilter]) + " ▾",
            TextTrimming = TextTrimming.CharacterEllipsis } : null;
        var tasks = book.Tasks.Where(t => listFilter == null || t.SourceId == listFilter).ToArray();
        var done = tasks.Count(t => t.Completed);
        bool unconnected = !book.Demo && book.TaskList == null;
        Caption.Text = unconnected || state.Privacy ? "待办" : $"待办 {tasks.Length - done}";
        Caption.Foreground = red;
        bool tracked = !state.Privacy && !state.Paused && accounts?.CanOpenTasks == true;
        var toggleTargets = tracked ? accounts!.TaskToggleTargets() : null;
        Add.Visibility = (book.Demo || tracked) && !state.Privacy ? Visibility.Visible : Visibility.Collapsed;
        Add.Foreground = red;
        Origin.Text = state.Privacy ? "隐私模式" : book.Demo ? "离线演示" :
            book.TaskList == null ? "尚未连接" :
            $"{(tracked ? "Outlook" : "只读")}{SnapshotText.Changes(book.TaskStatus)} · {book.TasksReadAt:M/d HH:mm} · {book.TaskList}";
        Origin.ToolTip = Origin.Text;
        if (Window.GetWindow(this) is PanelWindow { OnDesktop: false }) Origin.Text += " · 兼容窗口";
        if (state.Paused) Origin.Text += " · 暂停";
        Completed.Content = expanded ? "收起" : $"已完成 {done}";
        Completed.Visibility = done == 0 || state.Privacy ? Visibility.Collapsed : Visibility.Visible;
        Rows.Children.Clear();
        if (unconnected && !state.Privacy && !state.Paused)
        {
            Rows.Children.Add(new SourcePrompt(SourceKind.Outlook, dark,
                () => ConnectRequested?.Invoke(), accounts?.OutlookHint));
            return;
        }
        if (!state.Privacy)
        {
            foreach (var task in tasks.Where(t => !t.Completed || expanded)
                         .OrderBy(t => t.Completed).ThenBy(t => t.DueDate ?? DateOnly.MaxValue))
            {
                var row = new DockPanel();
                var check = new CheckBox { Width = 28, IsChecked = task.Completed,
                    IsEnabled = book.Demo || toggleTargets?.Contains(task.Id) == true };
                AutomationProperties.SetName(check, task.Title);
                // UI Automation toggles the value without raising Click.
                void Preview(object sender, RoutedEventArgs args)
                {
                    if (book.Demo) { ToggleTask?.Invoke(task); return; }
                    if (check.IsChecked == task.Completed) return;
                    check.IsChecked = task.Completed;
                    if (check.IsEnabled && !state.Privacy && !state.Paused && accounts?.CanOpenTasks == true)
                        Edit?.Invoke(new(Id: task.Id, Completed: !task.Completed, Revision: task.Revision));
                }
                check.Checked += Preview;
                check.Unchecked += Preview;
                if (tracked) check.ToolTip = check.IsEnabled ?
                    (task.Completed ? "核对并恢复待办" : "核对并完成待办") : "点标题查看详情";
                row.Children.Add(check);
                var due = task.DueDate;
                var today = DateOnly.FromDateTime(DateTime.Now);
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
                    date.FontSize = 11.5;
                    date.TextAlignment = TextAlignment.Right;
                    date.ToolTip = (due == null ? "无截止日" : $"{due:yyyy/M/d} 截止") + "\n" + alarm;
                }
                DockPanel.SetDock(date, Dock.Right);
                row.Children.Add(date);
                if (multiple && listFilter == null)
                {
                    var source = new TextBlock { Text = task.List, ToolTip = task.List, Foreground = muted,
                        MaxWidth = 82, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(5, 0, 2, 0) };
                    DockPanel.SetDock(source, Dock.Right);
                    row.Children.Add(source);
                }
                var label = new TextBlock { Text = task.Title, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = task.List + " · " + task.Title + (alarm.Length == 0 ? "" : "\n" + alarm) };
                if (task.Completed) { label.TextDecorations = TextDecorations.Strikethrough; label.Foreground = muted; }
                if (book.Demo || tracked)
                {
                    var edit = new Button { Content = label, Foreground = Foreground, Padding = new Thickness(0),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetName(edit, "编辑 " + task.Title);
                    edit.Click += (_, _) => Edit?.Invoke(new(Id: task.Id));
                    row.Children.Add(edit);
                }
                else row.Children.Add(label);
                Rows.Children.Add(row);
            }
        }
        if (Rows.Children.Count == 0)
            Rows.Children.Add(new TextBlock { Foreground = muted, FontSize = 16, Margin = new Thickness(0,25,0,0),
                Text = state.Privacy ? "已隐藏内容" : !book.Demo && book.TaskList == null ?
                    "已暂停读取" : "没有未完成的待办" });
    }
}
