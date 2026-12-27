using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderActions
{
    private Window? review;

    internal void AddRecovery(AppMenu menu)
    {
        if (!manager.Active || suspended) return;
        var entries = delivery.Reviews.OrderByDescending(c => c.Created).ToArray();
        if (entries.Length == 0) return;
        var group = menu.Add("核对本机副本", "\uE8A5");
        foreach (var entry in entries)
        {
            var button = new MenuItem { Header = $"{entry.Created.LocalDateTime:M/d HH:mm}  {RecoveryTitle(entry)}" };
            button.Click += (_, _) => ShowReview(entry);
            group.Items.Add(button);
        }
    }

    private static string RecoveryTitle(PendingReminder entry) =>
        entry.Change.Patch?.GetValueOrDefault("title") as string ?? entry.Change.Patch?.GetValueOrDefault("name") as string ??
        entry.Before?.Title ?? (entry.Removing ? "删除列表" : "编辑列表");

    private void ShowReview(PendingReminder entry)
    {
        if (!manager.Active || suspended || !delivery.Reviews.Contains(entry)) return;
        if (review != null) { review.Activate(); return; }
        var dark = isDark();
        var ink = Palette.Color(dark ? "#F2F2F7" : "#1D1D1F");
        var paper = Palette.Color(dark ? "#242426" : "#FFFFFF");
        var body = new DockPanel { Margin = new(20) };
        var view = review = new Window { Title = "核对本机副本", Content = body,
            FontFamily = WidgetFonts.Text, FontSize = 14, Background = paper, Foreground = ink,
            Width = 480, Height = 390, MinHeight = 280, MinWidth = 390, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        var caption = new TextBlock { Text = ReminderInfo.Message(entry.Problem) + " 核对前不会自动重发。",
            TextWrapping = TextWrapping.Wrap, Foreground = ink, Margin = new(0, 0, 0, 16) };
        DockPanel.SetDock(caption, Dock.Top);
        body.Children.Add(caption);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 16, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        void Add(string label, Action act)
        {
            var button = new Button { Content = label, Padding = new(9, 5, 9, 5), Margin = new(6, 0, 0, 0) };
            button.Click += (_, _) =>
            {
                if (manager.Active && !suspended && delivery.Reviews.Contains(entry)) act();
                else view.Close();
            };
            footer.Children.Add(button);
        }
        var patch = entry.Change.Patch;
        var content = new List<string> { RecoveryTitle(entry), patch?.GetValueOrDefault("notes") as string ?? entry.Before?.Notes ?? "" };
        foreach (var (name, value) in patch ?? new Dictionary<string, object?>())
        {
            var label = name switch
            {
                "url" => "网址", "dueDate" => "日期", "time" => "时间", "priority" => "优先级", "tags" => "标签",
                "flagged" => "旗标", "urgent" => "紧急", "completed" => "已完成", "repeat" => "重复",
                "destination" => "目标列表", "location" => "地点", "section" => "分区", _ => null
            };
            if (label == null) continue;
            string? text = value switch
            {
                string[] tags => string.Join("  ", tags),
                bool enabled => enabled ? "是" : "否",
                ReminderLocation location => location.Name,
                string id when name == "destination" => manager.Target(id)?.List.Name ?? "原目标不可用",
                _ when name == "section" => "请核对分区归属",
                _ => value?.ToString()
            };
            content.Add($"{label}  {text ?? "已移除"}");
        }
        if (entry.Removing) content.Add("本次操作为删除。");
        var field = new TextBox { Text = string.Join(Environment.NewLine, content), IsReadOnly = true,
            Background = Brushes.Transparent, Foreground = ink, Padding = new(10), TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(field);
        if (patch?.GetValueOrDefault("image") is ReminderImage image)
            Add("导出图片…", () =>
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JPEG|*.jpg", FileName = "提醒事项图片.jpg" };
                if (dialog.ShowDialog(view) != true || suspended) return;
                try { File.WriteAllBytes(dialog.FileName, Convert.FromBase64String(image.Data)); }
                catch (Exception e) when (App.IsStorageError(e) || e is FormatException) { caption.Text = "无法导出图片，本机副本已保留。"; }
            });
        Add("已核对并移除副本", () =>
        {
            try { delivery.Dismiss(entry); view.Close(); }
            catch (ReminderException) { caption.Text = "无法移除本机副本，请检查存储空间。"; }
        });
        Add("保留并关闭", view.Close);
        view.Closed += (_, _) => review = null;
        view.Show();
    }
}
