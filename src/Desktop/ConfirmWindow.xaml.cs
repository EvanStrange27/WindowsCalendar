using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class ConfirmWindow : Window
{
    internal ConfirmWindow(string provider, string target, ItemChange change)
    {
        InitializeComponent();
        FontFamily = WidgetFonts.Text;
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        var data = change.Data;
        Heading.Text = (change.ExpectedRevision == 0 ? "新增一条" : "更新一条") +
            (data.When == null ? "待办" : "日程");
        Destination.Text = $"{provider}  ›  {target}";
        Summary.Text = data.Title;
        if (data.When is { } span)
        {
            Schedule.Text = span.AllDay
                ? span.End.Date == span.Start.Date.AddDays(1) ? $"{span.Start:yyyy/M/d}  全天" :
                    $"{span.Start:yyyy/M/d} 至 {span.End.AddDays(-1):yyyy/M/d}  全天"
                : $"{span.Start.LocalDateTime:yyyy/M/d HH:mm:ss} 至 {span.End.LocalDateTime:yyyy/M/d HH:mm:ss}（本地时间）";
            Place.Text = data.Location ?? "无地点";
            NotesLabel.Text = data.Notes == null ? "无备注" : "备注";
            Notes.Text = data.Notes ?? "";
            Hint.Text = "只向上方 iCloud 日历写入这一条日程，不发送邀请。";
        }
        else
        {
            Details.Visibility = Visibility.Collapsed;
            Schedule.Text = data.Completed ? "已完成" : "未完成";
            Hint.Text = "保存后会从 Outlook 读回这条待办。手机同步结果请在手机核对。";
        }
        if (change.Baseline is { } before)
        {
            var fields = new List<string>();
            if (before.Title != data.Title) fields.Add("标题");
            if (before.Completed != data.Completed) fields.Add("完成状态");
            if (before.When != data.When) fields.Add("时间");
            if (before.Location != data.Location) fields.Add("地点");
            if (before.Notes != data.Notes) fields.Add("备注");
            Changes.Text = "本次修改" + string.Join("、", fields);
        }
        else Changes.Visibility = Visibility.Collapsed;
    }

    private void Approved(object sender, RoutedEventArgs e) => DialogResult = true;
}
