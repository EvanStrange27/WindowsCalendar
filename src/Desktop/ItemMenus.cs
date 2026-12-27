using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal enum ItemCommand { Details, Due, Priority, Move, Duplicate, Delete }

// Snapshot the local id and revision. A cut never deletes or exports an item.
internal static class ItemMenus
{
    private sealed record Cut(string Id, long Revision, bool Calendar, string Source, DateTimeOffset Expires);
    private static Cut? cut;
    internal static void ClearCut() => cut = null;

    internal static void Attach(FrameworkElement host, string id, long revision, string title,
        string source, bool calendar, bool editable, bool deletable, bool canMove, Action<EditorRequest> open,
        bool completed = false, DateOnly? due = null, TaskPriority? priority = null, Func<bool>? active = null, bool inDay = false)
    {
        var menu = new ContextMenu { FontFamily = WidgetFonts.Text, FontSize = 14, MinWidth = 178 };
        host.ContextMenu = menu;
        host.Unloaded += (_, _) => menu.IsOpen = false;

        var request = new EditorRequest(Id: id, Revision: revision);
        MenuItem Add(ItemsControl parent, string header, string glyph, Action? action = null, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, MinHeight = 30 };
            if (glyph.Length > 0) item.Icon = new TextBlock { Text = glyph, FontSize = 14,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };
            if (action != null)
                item.Click += (_, _) => { if (active?.Invoke() != false) action(); };
            parent.Items.Add(item);
            return item;
        }
        Add(menu, "详细信息", "\uE946", () => open(request));
        if (deletable)
        {
            var remove = Add(menu, "删除…", "\uE74D", () => open(request with { Command = ItemCommand.Delete }));
            remove.Foreground = Palette.Color("#D52B32");
        }
        if (!calendar && editable)
        {
            menu.Items.Add(new Separator());
            Add(menu, completed ? "标记为未完成" : "标记为完成", completed ? "\uE7A7" : "\uE930",
                () => open(request with { Completed = !completed }));
            var day = Add(menu, inDay ? "从我的一天中移除" : "添加到我的一天", "\uE706",
                () => open(request with { JoinDay = !inDay }));
            day.ToolTip = "保留截止日期和提醒。今天截止或今天提醒的待办仍会显示在我的一天。";
            var dates = Add(menu, "截止日期", "\uE787");
            void Day(string label, int? days)
            {
                Add(dates, label, "", () => open(request with { Command = ItemCommand.Due,
                    Due = days.HasValue ? DateOnly.FromDateTime(DateTime.Today.AddDays(days.Value)) : null }),
                    days.HasValue || due.HasValue);
            }
            Day("今天", 0);
            Day("明天", 1);
            Day("一周后", 7);
            Add(dates, "选择日期…", "", () => open(request with { Command = ItemCommand.Due, PickDate = true }));
            Day("清除截止日期", null);
            var levels = Add(menu, "优先级", "\uE7BA");
            foreach (var level in new[] { TaskPriority.High, TaskPriority.Normal, TaskPriority.Low })
                Add(levels, ReminderText.Priority(level), "", () => open(request with
                    { Command = ItemCommand.Priority, Priority = level })).IsChecked = level == priority;
        }
        if (canMove) Add(menu, calendar ? "移至日历…" : "移至清单…", "\uE8DE",
            () => open(request with { Command = ItemCommand.Move }));

        menu.Items.Add(new Separator());
        if (canMove) Add(menu, "剪切", "\uE8C6", () =>
            cut = new(id, revision, calendar, source, DateTimeOffset.UtcNow.AddMinutes(5))).ToolTip =
                "在另一条记录上右键粘贴到它的日历或清单，选择目标前不会移动原件";
        Add(menu, "拷贝标题", "\uE8C8", () =>
        {
            try { Clipboard.SetText(title); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show("剪贴板被占用，请稍后再试。", "WindowsCalendar");
            }
        });
        if (calendar && editable) Add(menu, "复制为新日程", "\uE8F4",
            () => open(request with { Command = ItemCommand.Duplicate }));
        var paste = Add(menu, calendar ? "粘贴到此日历…" : "粘贴到此清单…", "\uE77F", () =>
        {
            if (cut is not { } ready || ready.Calendar != calendar || ready.Source == source ||
                ready.Expires <= DateTimeOffset.UtcNow || !canMove) return;
            cut = null;
            open(new(Id: ready.Id, Revision: ready.Revision, Command: ItemCommand.Move, Destination: source));
        });
        var cancelCut = Add(menu, "取消剪切", "\uE711", ClearCut);
        paste.Visibility = cancelCut.Visibility = Visibility.Collapsed;
        menu.Opened += (_, _) =>
        {
            if (active?.Invoke() == false) { menu.IsOpen = false; return; }
            if (cut?.Expires <= DateTimeOffset.UtcNow) cut = null;
            paste.Visibility = cut is { } ready && ready.Calendar == calendar && ready.Source != source && canMove
                ? Visibility.Visible : Visibility.Collapsed;
            cancelCut.Visibility = cut?.Id == id ? Visibility.Visible : Visibility.Collapsed;
        };
    }
}
