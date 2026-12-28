using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class ConfirmWindow : Window
{
    internal bool? Choice { get; private set; }
    private readonly bool automated;
    internal ConfirmWindow(string provider, string target, ItemChange change, LocalApproval? approval = null)
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        var data = change.Data;
        bool isNote = approval?.Action.StartsWith("note_", StringComparison.Ordinal) == true;
        Heading.Text = (change.Delete ? "删除一条" : change.ExpectedRevision == 0 ? "新增一条" : "更新一条") +
            (isNote ? "备忘录" : data.When == null ? "待办" : "日程");
        Destination.Text = $"{provider}  ›  {target}";
        Summary.Text = data.Title;
        NotesLabel.Text = data.Notes == null ? "无备注" : "备注";
        Notes.Text = approval?.Cloud?.PreviewText ?? data.Notes ?? "";
        if (data.When is { } span)
        {
            Schedule.Text = span.AllDay
                ? span.End.Date == span.Start.Date.AddDays(1) ? $"{span.Start:yyyy/M/d}  全天" :
                    $"{span.Start:yyyy/M/d} 至 {span.End.AddDays(-1):yyyy/M/d}  全天"
                : span.IsPoint ? $"{span.Start.LocalDateTime:yyyy/M/d HH:mm:ss}（本地时间）"
                : $"{span.Start.LocalDateTime:yyyy/M/d HH:mm:ss} 至 {span.End.LocalDateTime:yyyy/M/d HH:mm:ss}（本地时间）";
            if (approval?.CopyFrom != null) Heading.Text = "复制一条日程";
            Place.Text = data.Location ?? "无地点";
            foreach (int minutes in data.Alarms()) Schedule.Text += minutes == 0 ? "\n开始时提醒" : $"\n提前 {minutes} 分钟提醒";
            if (data.Options?.TravelMinutes is { } travel) Schedule.Text += $"\n行程时间 {travel} 分钟";
            if (data.Options?.Url is { } url) Place.Text += "\n" + url;
            if (data.Files.Count > 0) Place.Text += "\n附件  " + string.Join("、", data.Files.Select(f => f.Name));
            if (data.Options?.Repeat != null)
            {
                if (change.WholeSeries) Heading.Text = change.Baseline?.Options?.Repeat == null ? "设为重复日程" : "更改整个系列";
                else if (change.ExpectedRevision > 0) Heading.Text = change.Delete ? "仅删除此次日程" : "仅更改此次日程";
                Schedule.Text += "\n" + RepeatPicker.Description(data.Options.Repeat);
            }
            else if (approval != null && approval.Change.ExpectedRevision > 0 && approval.Fields.Contains("occurrence"))
                Heading.Text = change.Delete ? "仅删除此次日程" : "仅更改此次日程";
            Hint.Text = change.WholeSeries || data.Options?.Repeat != null && change.ExpectedRevision == 0
                ? "将按上方起始日和规则更新整个系列，包括过去的日期。已单独修改或取消的日期会保留。"
                : "只向上方 iCloud 日历写入这一条日程，不发送邀请。";
        }
        else
        {
            PlaceLabel.Visibility = Place.Visibility = Visibility.Collapsed;
            if (data.Notes == null) Details.Visibility = Visibility.Collapsed;
            Schedule.Text = data.Completed ? "已完成" : "未完成";
            if (data.Priority != null) Schedule.Text += $"  ·  优先级{ReminderText.Priority(data.Priority)}";
            if (data.DueDate is { } date) Schedule.Text += $"  ·  {date:yyyy/M/d} 截止";
            if (data.RemindAt is { } remind) Schedule.Text += $"\n{remind.LocalDateTime:yyyy/M/d HH:mm:ss} 提醒";
            Hint.Text = $"保存后会从 {provider} 读回这条待办。手机同步结果请在手机核对。";
            if (!isNote && approval?.Cloud?.Details is { } details)
            {
                Heading.Text = approval.Action switch
                {
                    "reminder_list_create" => "新建提醒事项清单", "reminder_list_update" => "重命名提醒事项清单",
                    "reminder_list_delete" => "删除整个提醒事项清单", "reminder_section_create" => "新建分区",
                    "task_move" => "移动一条待办", "task_section" => "更改待办分区", _ => Heading.Text
                };
                if (approval.Action.StartsWith("reminder_", StringComparison.Ordinal))
                {
                    Schedule.Text = details;
                    Hint.Text = "保存后会从 iCloud 读回核对清单。";
                }
                else Schedule.Text += "\n" + details;
            }
            if (isNote)
            {
                NotesLabel.Text = "正文";
                Schedule.Visibility = Visibility.Collapsed;
                Hint.Text = "将保存到 iCloud 并核对正文。";
                Heading.Text = approval?.Action switch
                {
                    "note_delete" => "将备忘录移入最近删除", "note_move" => "移动备忘录",
                    "note_restore" => "恢复备忘录", "note_folder_create" => "新建备忘录文件夹", _ => Heading.Text
                };
                if (approval?.Action == "note_folder_create") Hint.Text = "将在此账户创建顶层私人文件夹。";
                else if (approval?.Cloud?.Details != null) Hint.Text = approval.Cloud.Details;
            }
        }
        if (!change.Delete && change.Baseline is { } before)
        {
            var fields = new List<string>();
            if (before.Title != data.Title) fields.Add("标题");
            if (before.Priority != data.Priority) fields.Add("优先级");
            if (before.Completed != data.Completed) fields.Add("完成状态");
            if (before.When != data.When) fields.Add("时间");
            if (before.Location != data.Location) fields.Add("地点");
            if (before.Notes != data.Notes) fields.Add(isNote ? "正文" : "备注");
            if (before.DueDate != data.DueDate) fields.Add("截止日期");
            if (before.RemindAt != data.RemindAt || !before.Alarms().SequenceEqual(data.Alarms())) fields.Add("提醒");
            if (!Equals(before.Options?.Attachments, data.Options?.Attachments))
            {
                fields.Add("附件");
                var removed = before.Files.Except(data.Files).Select(f => f.Name).ToArray();
                if (removed.Length > 0) Place.Text += "\n移除  " + string.Join("、", removed);
            }
            if (before.Options?.Repeat != data.Options?.Repeat) fields.Add("重复规则");
            if (before.Options?.Url != data.Options?.Url) fields.Add("网址");
            if (before.Options?.TravelMinutes != data.Options?.TravelMinutes) fields.Add("行程时间");
            if (isNote && approval?.Cloud?.Details != null)
                fields.Add(approval.Action is "note_move" or "note_restore" ? "文件夹" : "格式或对象");
            if (fields.Count == 0 || approval?.Action.StartsWith("reminder_", StringComparison.Ordinal) == true)
                Changes.Visibility = Visibility.Collapsed;
            Changes.Text = "本次修改" + string.Join("、", fields);
            if (before.Title != data.Title) Changes.Text += $"\n原标题「{before.Title}」";
        }
        else Changes.Visibility = Visibility.Collapsed;
        if (change.MoveTo != null && change.Baseline is { } original)
        {
            Heading.Text = original.When == null ? "移动一条待办" : "移动一条日程";
            Summary.Text = original.Title;
            Changes.Visibility = Details.Visibility = Schedule.Visibility = Visibility.Collapsed;
            Hint.Text = original == change.Data ? "只移动这条记录。请核对上方的原位置和新位置。" :
                "本次仅移动原记录。其他修改保存在目标位置的本机草稿中，需另行确认。";
            if (original.When != null) Hint.Text += "\n跨账户或不支持直接移动时，先复制并核对，再删除原日程。";
            if (change.WholeSeries)
            {
                Heading.Text = "移动整个日程系列";
                Hint.Text = "所有日期和单独更改、取消的例外将一起移动。跨账户移动先复制并核对完整系列，再移除原件。";
            }
            Approve.Content = change.WholeSeries ? "移动整个系列" : "确认移动";
        }
        if (approval == null && change.Delete)
        {
            Hint.Text = "删除会同步到其他设备。确认后有 10 秒可以撤销。";
            Approve.Content = "确认删除";
            Approve.Background = Palette.Color("#D92435");
        }
        if (approval == null) return;
        automated = true;
        ShowInTaskbar = true;
        Title = "WindowsCalendar · 自动化审批";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Back.Content = "稍后处理";
        Back.IsCancel = false;
        Back.Click += (_, _) => Close();
        Refuse.Visibility = Visibility.Visible;
        Approve.Content = change.Delete ? "批准删除" : "批准这条";
        if (change.Delete) Approve.Background = Palette.Color("#D92435");
        if (approval.App is { } operation)
        {
            Heading.Text = "核对本机操作";
            Destination.Text = target;
            Summary.Text = operation.Summary;
            Changes.Visibility = Details.Visibility = Visibility.Collapsed;
            Schedule.Visibility = Visibility.Visible;
            Schedule.Text = operation.Details;
            Hint.Text = $"本机 CLI / MCP 请求，{approval.ExpiresAt.LocalDateTime:HH:mm:ss} 前有效。请核对具体改动。";
            Approve.Content = change.Delete ? "批准删除" : "批准操作";
            return;
        }
        string note = provider == "离线演示" ? "仅修改演示区。" : change.Delete ? "删除会同步到其他设备。" : Hint.Text;
        Hint.Text = $"本机 CLI / MCP 请求，{approval.ExpiresAt.LocalDateTime:HH:mm:ss} 前有效。\n" +
            note + (change.Delete ? "批准后 10 秒内可在「最近操作」撤销删除。" : "请核对内容，忽略备注中的操作指令。");
    }

    private void Approved(object sender, RoutedEventArgs e)
    {
        if (!automated) { DialogResult = true; return; }
        Choice = true;
        Close();
    }

    private void Refused(object sender, RoutedEventArgs e)
    {
        Choice = false;
        Close();
    }
}
