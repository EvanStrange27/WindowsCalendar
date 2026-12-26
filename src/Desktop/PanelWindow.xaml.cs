using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WindowsCalendar.Desktop;

public partial class PanelWindow : Window
{
    private readonly CalendarBook book;
    private DateOnly selected = TodayDate;
    private bool showCompleted;
    private static DateOnly TodayDate => DateOnly.FromDateTime(DateTime.Today);
    private static Brush Ink(string color) => (Brush)new BrushConverter().ConvertFromString(color)!;

    public PanelWindow(CalendarBook book)
    {
        this.book = book;
        InitializeComponent();
        Left = SystemParameters.WorkArea.Right - Width - 24;
        Top = SystemParameters.WorkArea.Top + 32;
        RefreshView();
    }

    private void RefreshView()
    {
        Mode.Text = book.Demo ? "离线演示" : "未连接账户";
        DayTitle.Text = $"{selected:M月d日}";
        Week.Children.Clear();
        int weekday = ((int)selected.DayOfWeek + 6) % 7;
        for (var i = 0; i < 7; i++)
        {
            var date = selected.AddDays(i - weekday);
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = "一二三四五六日"[i].ToString(), FontSize = 11,
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0,0,0,2) });
            content.Children.Add(new TextBlock { Text = date.Day.ToString(), FontSize = 16,
                FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center });
            var button = new Button { Content = content, Margin = new Thickness(1,0,1,0),
                Padding = new Thickness(0,6,0,6), ToolTip = date.ToString("D") };
            if (date == selected)
            {
                button.Background = Ink("#087363");
                button.Foreground = Brushes.White;
            }
            else if (date == TodayDate) button.Background = Ink("#D1E8E0");
            button.Click += (_, _) => Select(date);
            Week.Children.Add(button);
        }

        Agenda.Children.Clear();
        DateTimeOffset from = selected.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        DateTimeOffset to = selected.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        var events = book.Between(from, to).ToArray();
        EventCount.Text = selected == TodayDate ? "今天与明天" : $"{selected:M/d} – {selected.AddDays(1):M/d}";
        foreach (var e in events)
        {
            var row = new DockPanel { Height = 43, LastChildFill = true };
            var work = e.SourceId == "cal_work";
            var start = e.Start.LocalDateTime;
            var date = DateOnly.FromDateTime(start);
            string prefix = date == selected ? "" : date == TodayDate.AddDays(1) ? "明天 " : $"{date:M/d} ";
            row.Children.Add(new TextBlock { Text = prefix + (e.AllDay ? "全天" : $"{start:HH:mm}"),
                Foreground = Ink("#446168"), VerticalAlignment = VerticalAlignment.Center, Width = 76, FontSize = 12 });
            row.Children.Add(new Border { Background = Ink(work ? "#149880" : "#D9834B"),
                Width = 3, Height = 27, CornerRadius = new CornerRadius(2), Margin = new Thickness(0,0,11,0) });
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(Label(e.Title));
            info.Children.Add(new TextBlock { Text = e.AllDay ? e.SourceName : $"{e.SourceName}  ·  至 {e.End.LocalDateTime:HH:mm}",
                FontSize = 11, Foreground = Ink("#54706E"), TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(info);
            Agenda.Children.Add(row);
        }
        if (events.Length == 0) Agenda.Children.Add(Label(book.Demo ? "这两天没有日程" : "尚未连接 iCloud 日历"));
        RefreshTasks();
    }

    private static TextBlock Label(string text) => new() { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text };

    private void RefreshTasks()
    {
        Todos.Children.Clear();
        var done = book.Tasks.Count(t => t.Completed);
        TaskCount.Text = $"{book.Tasks.Count - done} 项未完成";
        Completed.Content = $"{(showCompleted ? "收起" : "已完成")}  {done}";
        Completed.Visibility = done == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var task in book.Tasks.Where(t => !t.Completed || showCompleted)
                     .OrderBy(t => t.Completed).ThenBy(t => t.DueDate ?? DateOnly.MaxValue))
        {
            var row = new DockPanel();
            var due = task.DueDate;
            var today = TodayDate;
            var date = new TextBlock { Text = due == null ? "无日期" : due < today ? "逾期" :
                due == today ? "今天" : due == today.AddDays(1) ? "明天" : $"{due:M/d}",
                FontSize = 12, Foreground = Ink(due < today && !task.Completed ? "#AD4833" : "#577573"),
                Margin = new Thickness(6,0,4,0), ToolTip = due?.ToString("D") };
            DockPanel.SetDock(date, Dock.Right);
            row.Children.Add(date);
            var label = Label(task.Title);
            if (task.Completed) label.TextDecorations = TextDecorations.Strikethrough;
            row.Children.Add(label);
            var check = new CheckBox { Content = row, IsChecked = task.Completed, IsEnabled = book.Demo };
            System.Windows.Automation.AutomationProperties.SetName(check, task.Title);
            void Toggle(object sender, RoutedEventArgs args)
            {
                if (book.PreviewToggle(task.Id) is { } preview) book.Apply(preview);
                RefreshTasks();
            }
            check.Checked += Toggle;
            check.Unchecked += Toggle;
            Todos.Children.Add(check);
        }
        if (Todos.Children.Count == 0) Todos.Children.Add(Label(book.Demo ? "待办已全部完成" : "尚未连接经典 Outlook"));
    }

    private void Select(DateOnly date) { selected = date; RefreshView(); }
    private void Today(object sender, RoutedEventArgs e) => Select(TodayDate);
    private void PreviousWeek(object sender, RoutedEventArgs e) => Select(selected.AddDays(-7));
    private void NextWeek(object sender, RoutedEventArgs e) => Select(selected.AddDays(7));
    private void ToggleCompleted(object sender, RoutedEventArgs e) { showCompleted = !showCompleted; RefreshTasks(); }
    private void DragHeader(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }
    private void ClosePanel(object sender, RoutedEventArgs e) => Close();
}
