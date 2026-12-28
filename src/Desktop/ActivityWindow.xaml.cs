namespace WindowsCalendar.Desktop;

internal sealed record ActivityRow(string Action, string Status, string Detail, string Ink, string Tint, Guid? UndoId)
{
    public Visibility UndoVisibility => UndoId.HasValue ? Visibility.Visible : Visibility.Collapsed;
    internal static ActivityRow From(LocalActivity entry)
    {
        var action = entry.Action switch
        {
            "subscription_add" => "添加订阅", "subscription_update" => "修改订阅",
            "subscription_remove" => "移除订阅", "subscription_enable_all" => "调整全部订阅",
            "demo_note_change" => "修改演示备忘录",
            "recovery_discard" => "丢弃本机副本",
            "source_configure" => "调整来源偏好",
            "app_configure" => "修改本机设置", "app_command" => "执行本机操作", "calendar_display" => "调整日历显示",
            "task_create" => "新增待办", "task_update" => "修改待办", "task_complete" => "完成待办",
            "task_reopen" => "恢复待办", "task_delete" => "删除待办",
            "event_move" => "移动日程", "event_duplicate" => "复制日程",
            "event_create" => "新增日程", "event_update" => "修改日程", "event_delete" => "删除日程",
            "note_create" => "新增备忘录", "note_update" => "修改备忘录", "note_delete" => "移入最近删除",
            "note_move" => "移动备忘录", "note_restore" => "恢复备忘录", "note_folder_create" => "新建文件夹",
            "task_reorder" => "调整待办顺序", "task_move" => "移动待办", "task_section" => "更改分区", "reminder_section_create" => "新建分区",
            "reminder_list_create" => "新建清单", "reminder_list_update" => "重命名清单", "reminder_list_delete" => "删除清单",
            _ => "早期版本的申请"
        };
        var provider = entry.Provider switch
        {
            "subscriptions" => "订阅日历", "desktop" => "本机", "reminders" => "iCloud 提醒事项", "notes" => "iCloud 备忘录",
            "icloud" => "iCloud", "outlook" => "Outlook", "demo" => "离线演示", _ => "账户"
        };
        var status = entry.State switch
        {
            "awaitingApproval" => "待批准", "checking" => "正在核对", "queued" => "等待提交",
            "requested" => "已安排", "localSaved" => "本机已保存", "outlookSaved" => "Outlook 已读回", "icloudConfirmed" => "iCloud 已读回",
            "outlookDeleted" => "Outlook 已删除", "icloudDeleted" => "iCloud 已删除",
            "cancelled" => "已取消", "rejected" => "已拒绝", "conflict" => "版本冲突", "expired" => "已过期",
            "failed" => "未完成", _ => "结果待核对"
        };
        var (ink, tint) = entry.State switch
        {
            "localSaved" or "outlookSaved" or "icloudConfirmed" or "outlookDeleted" or "icloudDeleted" => ("#147642", "#E6F7EC"),
            "awaitingApproval" or "checking" or "queued" => ("#045FC8", "#EAF4FF"),
            "expired" or "cancelled" or "rejected" => ("#585861", "#F1F1F4"),
            _ => ("#B32232", "#FFF0F0")
        };
        var time = entry.RequestedAt?.ToLocalTime().ToString("yyyy/M/d HH:mm") ?? "时间未知";
        return new(action, status, $"{time}   ·   {provider}   ·   #{entry.ShortId}", ink, tint, entry.UndoId);
    }
}

internal partial class ActivityWindow : Window
{
    internal event Action<Guid>? UndoRequested;

    private void UndoClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ActivityRow { UndoId: { } id } }) UndoRequested?.Invoke(id);
    }

    internal ActivityWindow()
    {
        InitializeComponent();
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
    }

    internal void Present(IReadOnlyList<LocalActivity> entries, int pending)
    {
        Rows.ItemsSource = entries.Select(ActivityRow.From).ToArray();
        Empty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Caption.Text = entries.Count == 0 ? "仅显示此电脑上提交的自动化申请" :
            $"最近 {entries.Count} 条自动化申请 · 编号取自请求号前八位";
        Review.IsEnabled = pending > 0;
        Review.Content = pending == 0 ? "暂无待批准的请求" : $"查看待批准的请求（{pending}）";
    }

    private void DoneClick(object sender, RoutedEventArgs e) => Close();
}
