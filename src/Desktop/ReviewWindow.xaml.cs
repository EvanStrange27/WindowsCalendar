using System.Windows.Controls;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal enum ReviewAction { Cancel, Local, Latest, Copy }

internal partial class ReviewWindow : Window
{
    private readonly bool deleted;
    internal ReviewAction Action { get; private set; }

    internal ReviewWindow(EditReview review)
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        var comparison = review.Comparison;
        deleted = comparison.Latest == null;
        if (deleted)
        {
            Heading.Text = "原记录已删除";
            Hint.Text = "保留草稿可以另存为新记录。若接受删除，请返回编辑后点「放弃修改」。";
            Latest.Visibility = Visibility.Collapsed;
            Mine.Content = "另存为新草稿";
        }

        Row(["编辑前", "我的草稿", "最新记录"], true);
        var fields = deleted ? new[] { ChangeField.Deletion } : comparison.Fields;
        foreach (var field in fields)
        {
            Differences.Children.Add(new TextBlock
            {
                Text = Label(field), FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(7, 12, 0, 4), Foreground = Palette.Color("#C62938")
            });
            Row([Value(comparison.Baseline, field), Value(comparison.Local, field), Value(comparison.Latest, field)]);
        }
    }

    private void Row(string[] values, bool header = false)
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        foreach (var text in values)
            grid.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(7, 2, 12, 4), Foreground = Palette.Color(header ? "#66666E" : "#1B1B1E"),
                FontSize = header ? 13 : 14 });
        Differences.Children.Add(grid);
    }

    private static string Label(ChangeField field) => field switch
    {
        ChangeField.Attachments => "附件", ChangeField.Title => "标题", ChangeField.Notes => "备注", ChangeField.Location => "地点",
        ChangeField.Priority => "优先级", ChangeField.Schedule => "时间和提醒", ChangeField.Completion => "完成状态", _ => "记录"
    };

    private static string Value(ItemData? data, ChangeField field)
    {
        if (data == null) return "已删除";
        var schedule = data.When is { } w
            ? w.AllDay ? $"{w.Start:yyyy/M/d} 至 {w.End.AddDays(-1):yyyy/M/d} 全天"
                : w.IsPoint ? $"{w.Start:yyyy/M/d HH:mm}  {w.Zone}"
                : $"{w.Start:yyyy/M/d HH:mm} 至 {w.End:yyyy/M/d HH:mm}  {w.Zone}"
            : data.DueDate?.ToString("yyyy/M/d 截止") ?? "无截止日期";
        if (data.RemindAt != null) schedule += $"  {data.RemindAt:yyyy/M/d HH:mm} 提醒";
        foreach (int minutes in data.Alarms()) schedule += $"  提前 {minutes} 分钟提醒";
        if (data.Options?.Url is { } url) schedule += $"  {url}";
        if (data.Options?.TravelMinutes is { } travel) schedule += $"  行程时间 {travel} 分钟";
        if (data.Options?.Repeat is { } rule) schedule += $"  {rule}";
        return field switch
        {
            ChangeField.Priority => ReminderText.Priority(data.Priority),
            ChangeField.Attachments => data.Files.Count == 0 ? "无附件" : string.Join("、", data.Files.Select(f => f.Name)),
            ChangeField.Title => data.Title, ChangeField.Location => data.Location ?? "无地点",
            ChangeField.Notes => data.Notes ?? "无备注", ChangeField.Schedule => schedule,
            ChangeField.Completion => data.Completed ? "已完成" : "未完成",
            _ => string.Join(Environment.NewLine, new[] { data.Title, schedule, data.Location, data.Notes }
                .Where(value => !string.IsNullOrWhiteSpace(value)))
        };
    }

    private void UseMine(object sender, RoutedEventArgs e)
    {
        Action = deleted ? ReviewAction.Copy : ReviewAction.Local;
        DialogResult = true;
    }

    private void UseLatest(object sender, RoutedEventArgs e)
    {
        Action = ReviewAction.Latest;
        DialogResult = true;
    }
}
