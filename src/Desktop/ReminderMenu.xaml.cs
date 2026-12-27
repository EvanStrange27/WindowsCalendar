using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class ReminderMenu : ContextMenu
{
    internal ReminderMenu()
    {
        InitializeComponent();
        AppMenu.Apply(this);
        Shortcuts.Style = (Style)FindResource("MenuHeader");
    }
}

internal sealed partial class ReminderActions
{
    private sealed record Clip(string Id, string Source, string Version, bool Move, DateTimeOffset Expiry);
    private Clip? clip;

    private bool CanPaste(ReminderTarget target)
    {
        if (clip == null || !target.Writable) return false;
        var item = manager.Item(clip.Id);
        if (clip.Expiry < DateTimeOffset.UtcNow || item == null || item.SourceId != clip.Source ||
            item.Version != clip.Version)
        {
            clip = null;
            return false;
        }
        return manager.Target(clip.Source)?.Account == target.Account && (!clip.Move || clip.Source != target.List.Id);
    }

    private void Paste(ReminderTarget target)
    {
        if (!CanPaste(target)) return;
        var data = clip!;
        var original = manager.Item(data.Id)!;
        if (data.Move)
        {
            clip = null;
            Change(original, new() { ["destination"] = target.List.Id });
        }
        else Show(target, null, copy: original);
    }

    internal void Attach(FrameworkElement host, ReminderItem item)
    {
        // Build a rich menu only when requested, not once per row on every refresh.
        host.ContextMenu = new ContextMenu();
        ReminderMenu? opened = null;
        host.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            if (!manager.Active || suspended || manager.Item(item.Id) == null) return;
            opened = Menu(item);
            DisplayMenu(opened, e.CursorLeft < 0 ? host : null);
        };
        host.Unloaded += (_, _) => { if (opened != null) opened.IsOpen = false; };
    }

    internal ReminderMenu Menu(ReminderItem item)
    {
        var target = manager.Target(item.SourceId)!;
        var menu = new ReminderMenu();
        bool editable = CanEdit(item);
        bool cloud = target.Account.Batch?.Backend == "cloudkit";
        bool movable = editable && cloud && !item.Recurring && !item.HasChildren && item.ParentId == null;
        bool canSetDay = editable && item.CanSchedule && (!cloud || item.Urgent != null);
        void Shortcut(Button button, Action command, bool enabled)
        {
            button.IsEnabled = enabled;
            button.Click += (_, args) =>
            {
                args.Handled = true;
                menu.IsOpen = false;
                if (manager.Active && !suspended) command();
            };
        }
        MenuItem Add(ItemsControl group, string title, string glyph, Action? run = null, bool enabled = true)
        {
            var choice = new MenuItem { Header = title, IsEnabled = enabled };
            if (glyph == "alarm") choice.Icon = new AlarmIcon { Width = 20, Height = 20, Margin = new(-2, 0, 0, 0) };
            else if (glyph is "#" or "!") choice.Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe UI"),
                FontSize = 18, TextAlignment = TextAlignment.Center, Width = 16, HorizontalAlignment = HorizontalAlignment.Left };
            else if (glyph.Length > 0)
                choice.Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            if (run != null) choice.Click += (_, _) => { if (manager.Active && !suspended) run(); };
            group.Items.Add(choice);
            return choice;
        }

        Shortcut(menu.Details, () => Open(item), true);
        if (item.Flagged == true)
        {
            menu.FlagAction.Text = "取消旗标";
            menu.Flag.Foreground = Palette.Color("#CC6D00");
            AutomationProperties.SetName(menu.Flag, "取消旗标");
        }
        Shortcut(menu.Flag, () => Change(item, new() { ["flagged"] = item.Flagged != true }), editable && cloud && item.Flagged != null);
        Shortcut(menu.Delete, () => Quick(item, ReminderChange.Delete(item)), editable && !item.Recurring && !item.HasChildren);
        if (item.HasChildren) menu.Delete.ToolTip = "请先处理子任务";
        Add(menu, item.Completed ? "标记为未完成" : "标记为完成", item.Completed ? "\uE7A7" : "\uE930",
            () => Complete(item), editable && !item.Recurring);
        var date = Add(menu, "截止日期", "\uE787", enabled: canSetDay);
        foreach (var (title, days) in new[] { ("今天", 0), ("明天", 1), ("一周后", 7) })
        {
            var when = DateOnly.FromDateTime(DateTime.Today.AddDays(days));
            Add(date, title, "", () => Change(item, ReminderFields.Schedule(when, ReminderFields.Clock(item)))).IsChecked =
                item.DueDate == when;
        }
        Add(date, "选择日期和时间…", "", () => Open(item, "date"));
        Add(date, item.Urgent == true ? "清除日期和紧急闹钟" : "清除截止日期", "", () =>
        {
            var patch = ReminderFields.Schedule(null, null);
            if (item.Urgent == true) patch["urgent"] = false;
            Change(item, patch);
        }, !item.Recurring && item.DueDate != null && (item.Urgent != true || item.CanUrgent));
        var urgent = Add(menu, item.Urgent == true ? "取消紧急" : "标记为紧急", "alarm",
            () => Change(item, ReminderFields.ToggleUrgent(item, DateTime.Now)),
            editable && item.CanUrgent && (item.Urgent == true || item.Time != null || canSetDay));
        if (item.Time == null) urgent.ToolTip = "没有指定时间时，将设置下一个整点的闹钟";
        if (!item.CanUrgent) urgent.ToolTip = cloud ? "当前没有可验证的闹钟身份或状态" : "旧版清单不支持紧急闹钟";
        menu.Items.Add(new Separator());
        var lists = Add(menu, "移至列表", "\uE8DE", enabled: movable);
        foreach (var choice in manager.Targets.Where(t => t.Account == target.Account && t.Writable))
        {
            bool same = choice.List.Id == item.SourceId;
            Add(lists, choice.List.Name, "", () => Change(item, new() { ["destination"] = choice.List.Id }), !same)
                .IsChecked = same;
        }
        var section = manager.Section(item);
        var organize = Add(menu, section == null ? "用所选项目新建分区\n（1 个项目）" : "更改分区…",
            "\uE8FD", () => ChooseSection(item), editable && item.CanSection && target.List.SectionsLoaded);
        organize.ToolTip = organize.IsEnabled ? "在 iCloud 清单中选择或创建分区" :
            item.ParentId != null ? "子任务跟随上级提醒事项" : "此清单或分区暂时只读";
        var tags = Add(menu, "标签", "#", enabled: editable && item.CanTags);
        Add(tags, "编辑标签…", "", () => Open(item, "tags"));
        var names = target.Account.Batch!.Tasks.Where(t => target.Account.Visible(t.SourceId)).SelectMany(t => t.Tags)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order().Take(64);
        foreach (var name in names)
        {
            bool has = item.Tags.Contains(name, StringComparer.OrdinalIgnoreCase);
            Add(tags, "#" + name, "", () => Change(item, new()
            {
                ["tags"] = has ? item.Tags.Where(t => !t.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : item.Tags.Append(name).ToArray()
            })).IsChecked = has;
        }
        menu.Items.Add(new Separator());
        var levels = Add(menu, "优先级", "!", enabled: editable);
        foreach (int level in new[] { 0, 9, 5, 1 })
            Add(levels, ReminderInfo.Priority(level), "", () => Change(item, new() { ["priority"] = level }),
                item.Priority != level).IsChecked = item.Priority == level;
        menu.Items.Add(new Separator());
        void Copy(bool move)
        {
            ItemMenus.ClearCut();
            if (!move)
            {
                try { Clipboard.SetText(item.Title); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    MessageBox.Show("剪贴板被占用，请稍后再试。", "WindowsCalendar");
                    return;
                }
            }
            clip = new(item.Id, item.SourceId, item.Version, move, DateTimeOffset.UtcNow.AddMinutes(5));
        }
        Add(menu, "剪切", "\uE8C6", () => Copy(true), movable).ToolTip =
            "5 分钟内在同一账户的其他清单粘贴，粘贴前不会移动原件";
        Add(menu, "拷贝", "\uE8C8", () => Copy(false)).ToolTip =
            "将标题复制到剪贴板。5 分钟内在同一账户粘贴可先检查副本";
        if (CanPaste(target)) Add(menu, "粘贴到此列表", "\uE77F", () => Paste(target));
        if (clip is { Move: true } && clip.Id == item.Id)
            Add(menu, "取消剪切", "\uE711", () => clip = null);
        if (!target.Account.Live)
            Add(menu, "重新读取", "\uE72C", async () =>
            {
                try { await manager.RefreshAsync(target.Account); }
                catch (OperationCanceledException) { }
                catch (ReminderException ex) { if (manager.Active) MessageBox.Show(ReminderInfo.Message(ex.Code)); }
            });
        return menu;
    }

    private void ChooseSection(ReminderItem item)
    {
        if (sectionWindow != null || !CanEdit(item) || !item.CanSection ||
            manager.Target(item.SourceId) is not { List.SectionsLoaded: true } target) return;
        if (editor != null) { editor.Activate(); return; }
        var body = new StackPanel { Margin = new Thickness(18) };
        var sections = target.List.Sections.OrderBy(s => s.Name).ToArray();
        body.Children.Add(new TextBlock { Text = target.Label, TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 10) });
        var name = new ComboBox { IsEditable = true, IsTextSearchEnabled = false, ItemsSource = sections,
            SelectedItem = sections.FirstOrDefault(s => s.Id == item.SectionId),
            Text = manager.Section(item) ?? "", Padding = new(6) };
        AutomationProperties.SetName(name, "分区名称");
        body.Children.Add(name);
        body.Children.Add(new TextBlock
        {
            Text = "选择已有分区或输入新名称，保存后同步到 iCloud。留空可将此项移出分区。",
            Foreground = Palette.Color("#63636A"), FontSize = 13, TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 9, 0, 12)
        });
        var button = new Button { Content = "保存", IsDefault = true, Padding = new(14, 5, 14, 5),
            HorizontalAlignment = HorizontalAlignment.Right };
        body.Children.Add(button);
        var dialog = new Window
        {
            Title = "提醒事项 · 分区", Width = 355, Content = body, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
            FontFamily = WidgetFonts.Text, FontSize = 14, Background = Palette.Color("#F2F2F7")
        };
        sectionWindow = dialog;
        dialog.Closed += (_, _) => sectionWindow = null;
        button.Click += (_, _) =>
        {
            if (name.Text.Trim().Length > 64 || name.Text.Any(char.IsControl))
            {
                MessageBox.Show(dialog, "请输入不超过 64 个字符的分区名称。");
                return;
            }
            var value = name.Text.Trim();
            var matches = sections.Where(s => string.Equals(s.Name, value, StringComparison.OrdinalIgnoreCase)).ToArray();
            var choice = name.SelectedItem as ReminderSection;
            if (choice == null || !matches.Contains(choice))
            {
                if (matches.Length > 1)
                {
                    MessageBox.Show(dialog, "清单中有同名分区，请从下拉列表选取。");
                    return;
                }
                choice = matches.SingleOrDefault();
            }
            if (value.Length == 0 && item.SectionId == null)
            {
                try { if (manager.Section(item) != null) manager.SetLocalSection(item, null); }
                catch (ReminderException ex) { MessageBox.Show(dialog, ReminderInfo.Message(ex.Code)); return; }
                dialog.Close();
                return;
            }
            dialog.Close();
            if (choice != null && choice.Id == item.SectionId) return;
            Quick(item, ReminderChange.SetSection(item, choice, value));
        };
        dialog.ShowDialog();
    }
}
