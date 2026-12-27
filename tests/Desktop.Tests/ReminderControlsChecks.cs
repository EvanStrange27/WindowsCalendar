using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    internal static void Export()
    {
        var directory = Directory.CreateDirectory($"artifacts/reminder-ui-{Guid.NewGuid():N}").FullName;
        Run((ok, test) => { if (!ok) throw new InvalidOperationException(test); }, directory);
        using var updates = new UpdateCheck();
        var settings = new SettingsWindow(new(), new(false, new DateOnly(2031, 1, 1)), true, () => { },
            () => { }, () => { }, () => { }, () => { }, updates, default);
        MacFrame.Theme(settings, false);
        Picture(directory, "settings", (FrameworkElement)settings.Content, 754, 536);
        settings.UpdateTab.IsChecked = true;
        Picture(directory, "settings-update", (FrameworkElement)settings.Content, 754, 536);
        settings.GeneralTab.IsChecked = true;
        MacFrame.Theme(settings, true);
        Picture(directory, "settings-general-dark", (FrameworkElement)settings.Content, 754, 536);
        settings.Close();
        var icons = new StackPanel { Orientation = Orientation.Horizontal, Background = System.Windows.Media.Brushes.Gray };
        foreach (var app in AppLauncher.All)
            icons.Children.Add(new Image { Source = CalendarIcon.Draw(new(2026, 12, 28), 256, app.App),
                Width = 120, Height = 120, Margin = new(8) });
        Picture(directory, "window-icons", icons, 408, 136);
        Console.WriteLine(directory);
    }

    private static void Picture(string directory, string name, FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        var image = new RenderTargetBitmap((int)width * 2, (int)height * 2, 192, 192, PixelFormats.Pbgra32);
        image.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(file);
    }

    private static void Controls(Action<bool, string> check, AccountWorkspace owner, CalendarBook book,
        Fake fake, string? path)
    {
        var manager = owner.Reminders!;
        var ui = new ReminderActions(manager, new(1, 1), () => default, (_, _) => Task.FromResult(false), () => { });
        owner.ReminderUI = ui;
        var item = manager.Account("CN").Batch!.Tasks.Single();
        var legacy = manager.Account("US").Batch!.Tasks.Single();
        var list = manager.Target(item.SourceId)!;
        var other = manager.Targets.Single(t => t.Writable && t.List.Id != list.List.Id);
        var menu = ui.Menu(item);
        var card = new TaskCard(book, new PanelState { Theme = ThemePreference.Light }, () => { }, owner);
        static double[] Positions(TaskCard c)
        {
            c.Measure(new Size(395, c.CardHeight));
            c.Arrange(new Rect(0, 0, 395, c.CardHeight));
            c.UpdateLayout();
            return new[] { c.TodayFilter, c.ScheduledFilter, c.FlaggedFilter, c.UrgentFilter }
                .Select(b => b.TranslatePoint(new Point(), c).X).ToArray();
        }
        var normal = Positions(card);
        var counts = card.Total.Text;
        foreach (var caption in new[] { "0", "10", "1000" })
        {
            card.Total.Text = caption;
            check(Positions(card).SequenceEqual(normal), "Counts never move the four smart lists");
        }
        card.Total.Text = counts;
        card.TodayFilter.IsChecked = true;
        check(Positions(card).SequenceEqual(normal) && new[] { card.TodayFilter, card.ScheduledFilter,
            card.FlaggedFilter, card.UrgentFilter }.Select(b => b.Foreground.ToString()).Distinct().Count() == 4,
            "Four stable, differently colored smart lists");
        card.TodayFilter.IsChecked = false;
        foreach (var (label, height) in new[] { ("大", 366), ("列表", 549), ("中", 183) })
        {
            IEnumerable<ToggleButton> Sizes() => card.ContextMenu.Items.OfType<MenuItem>()
                .Select(m => m.Header).OfType<UniformGrid>().Single().Children.OfType<ToggleButton>();
            Sizes().Single(m => Equals(m.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(card.CardHeight == height && card.Height == height && card.Clip.Bounds.Height == height &&
                card.Paper.Data.Bounds.Height == height - 1 && Positions(card).SequenceEqual(normal) &&
                Sizes().Single(m => m.IsChecked == true).Content.Equals(label),
                "Card size changes preserve the header, outline and clipping");
            if (height == 549)
            {
                var offsets = card.Rows.Children.OfType<DockPanel>()
                    .Where(row => row.Tag is Todo).Select(row =>
                    {
                        var lines = WidgetChecks.Children(row).OfType<StackPanel>()
                            .First(stack => stack.Children.OfType<TextBlock>().Any(block => block.LineHeight == 19));
                        return lines.Children.OfType<TextBlock>().Last().TranslatePoint(new Point(), card).X;
                    }).ToList();
                check(offsets.Count >= 2 && offsets.Max() - offsets.Min() < .5,
                    "Flag, priority and urgent markers never indent the list name");
            }
            if (path != null && height != 183) Picture(path, "tasks-" + height, card, 395, height);
        }
        MenuItem? Menu(string header) => card.ContextMenu.Items.OfType<MenuItem>().SingleOrDefault(x => Equals(x.Header, header));
        check(Menu("新建列表")?.IsEnabled == true && Menu("新建分区") == null && Menu("删除列表") == null &&
            Menu("选择提醒事项") != null && Menu("显示完成项目") != null && Menu("卡片大小") == null,
            "Only global actions and an inline size selector on the all-lists menu");
        card.Navigate(list.List.Id);
        check(Menu("新建分区")?.IsEnabled == true && Menu("删除列表")?.Foreground.ToString() == "#FFFF3B30",
            "Only an individual list offers sections and destructive list actions");
        Menu("选择提醒事项")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        card.SelectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(card.SelectionCount.Text == "已选 1 项" && card.CheckSelection.IsEnabled,
            "Selecting an item is separate from completing one");
        card.FinishSelection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (path != null) Picture(path, "blank-menu", card.ContextMenu, 258, 301);
        card.Home.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(card.CurrentList == null && card.Total.Foreground.ToString() == "#FF000000", "Header returns to all with black count");
        void Expand() => card.Rows.Children.OfType<DockPanel>().Single(p => p.Tag is Todo t && t.Id == item.Id)
            .Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Expand();
        Positions(card);
        var memo = WidgetChecks.Children(card.Rows).OfType<TextBox>().Single();
        check(memo.Text == item.Notes && !memo.IsReadOnly && card.IsExpanded(item.Id), "Expand notes in place");
        if (path != null) Picture(path, "inline", card, 395, 183);
        memo.Text = "草稿";
        card.Render();
        Positions(card);
        check(card.NoteChanged && WidgetChecks.Children(card.Rows).OfType<TextBox>().Single().Text == "草稿",
            "Repainting never loses an inline draft");
        WidgetChecks.Children(card.Rows).OfType<TextBox>().Single().Text = item.Notes;
        card.CloseInline();
        card.Render();
        int outlookRequests = 0;
        card.Edit += _ => outlookRequests++;
        var editor = new ReminderEditor(manager, list, item, manager.SaveAsync, dark: false);
        var dark = new ReminderEditor(manager, list, item, manager.SaveAsync, dark: true);
        check(dark.TitleInput.Foreground.ToString() != editor.TitleInput.Foreground.ToString() &&
            dark.Background.ToString() != editor.Background.ToString() && dark.BuildChange() == null,
            "Dark reminder editor uses separate ink and panel colors without staging a change");
        if (path != null) Picture(path, "details-dark", (FrameworkElement)dark.Content, 420, 640);
        dark.Close();
        if (path != null)
        {
            Picture(path, "tasks", card, 395, 183);
            Picture(path, "menu", menu, 274, 423);
            var content = (FrameworkElement)editor.Content;
            Picture(path, "details", content, 466, 774);
            editor.Scroll.ScrollToEnd();
            Picture(path, "bottom", content, 466, 774);
            var connection = new ReminderAccountsWindow(manager, _ => true);
            Picture(path, "connection", (FrameworkElement)connection.Content, 462, 570);
            connection.Region.SelectedIndex = 1;
            Picture(path, "connection-cloud", (FrameworkElement)connection.Content, 462, 570);
            connection.Close();
        }
        check(editor.Headline.Text == "详细信息" && editor.Dirty == false && editor.BuildChange() == null,
            "Opening details does not rewrite reminder values");
        check(editor.Lists.Items.Count == 2 && editor.Priority.Items.Count == 4 && editor.Urgent.IsChecked == true &&
            editor.Flag.IsChecked == true && editor.PickImage.IsEnabled && !editor.Messaging.IsEnabled,
            "Reminder-only fields, independent flag, urgency and four priority levels");
        var rule = new RepeatEditor("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=13", DateTime.Today, true, true);
        check(rule.Build() == "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=13", "Custom reminder preserves specific weekdays, interval and count");
        rule.Frequency.SelectedIndex = 2;
        rule.Ordinal.SelectedIndex = 2;
        check(rule.Build() == "FREQ=MONTHLY;INTERVAL=2;BYDAY=2MO,2WE;COUNT=13", "Monthly weekday ordinals are stored explicitly");
        if (path != null) Picture(path, "recurrence", (FrameworkElement)rule.Content, 428, 576);
        rule.Close();
        var calendarRule = new RepeatEditor("FREQ=MONTHLY;BYDAY=-1FR;COUNT=4", new DateTime(2031, 1, 31), true, false);
        check(calendarRule.Build() == "FREQ=MONTHLY;BYDAY=-1FR;COUNT=4", "Calendar custom last weekday and end count");
        calendarRule.Close();
        const string limited = "FREQ=WEEKLY;BYDAY=TU;BYMONTH=1,2;BYHOUR=9,17;BYMINUTE=0;UNTIL=20300201T095959Z";
        var utcRule = new RepeatEditor(limited, new DateTime(2030, 1, 1, 9, 0, 0), false, false, TimeZoneInfo.Utc);
        check(utcRule.Build() == limited, "Weekly month filter, multiple times and exact UTC boundary survive reopen");
        utcRule.Close();
        editor.Repeat.SelectedIndex = 2;
        check(editor.BuildChange()?.Patch is { Count: 1 } repeat && Equals(repeat["repeat"], "FREQ=WEEKLY"),
            "Simple weekly recurrence does not rewrite notes, dates or alarms");
        editor.Repeat.SelectedIndex = 0;
        editor.Flag.IsChecked = false;
        check(editor.BuildChange()?.Patch is { Count: 1 } flag && Equals(flag["flagged"], false),
            "Toggling a flag is a single-field update");
        editor.Flag.IsChecked = true;
        editor.UseDate.IsChecked = false;
        check(editor.UseTime.IsChecked == false && editor.Urgent.IsChecked == false &&
            editor.BuildChange()?.Patch is { Count: 3 } schedule && schedule["dueDate"] == null &&
            schedule["time"] == null && Equals(schedule["urgent"], false), "Clear clock and urgent together");
        editor.Urgent.IsChecked = true;
        check(editor.UseTime.IsChecked == true && editor.UseDate.IsChecked == true &&
            TimeOnly.TryParse(editor.At.Text, out var time) && time.Minute == 0,
            "Turning on urgent without a clock selects a full hour");
        editor.Due.SelectedDate = item.DueDate!.Value.ToDateTime(TimeOnly.MinValue);
        editor.At.Text = "17:00";
        editor.Lists.SelectedItem = other;
        check(editor.BuildChange()?.Patch is { Count: 1 } move && Equals(move["destination"], other.List.Id),
            "Details can move to another visible private list in the same account");
        editor.Lists.SelectedItem = list;
        var tagMenu = editor.TagMenu();
        var weekend = tagMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "#周末"));
        weekend.IsChecked = false;
        weekend.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(editor.BuildChange()?.Patch is { Count: 1 } remove && remove["tags"] is string[] left &&
            left.SequenceEqual(["出行"]), "A tag changed via the picker is compared with the original revision");
        editor.TagsInput.Text = "#周末 #地点 #周末";
        check(editor.BuildChange()?.Patch?["tags"] is string[] tags && tags.SequenceEqual(["周末", "地点"]),
            "Tags are normalized, not appended to the title");
        editor.TagsInput.Text = "#周末 #出行";
        editor.UsePlace.IsChecked = true;
        try { editor.BuildChange(); throw new Exception("Invalid location"); }
        catch (ReminderException e) { check(e.Code == "location", "Validate coordinate inputs before network"); }
        editor.UsePlace.IsChecked = false;
        check(!editor.Dirty, "Restoring all original controls clears the dirty marker");
        editor.NotesInput.Text = "保留当前输入";
        manager.Select(list.Account, [other.List.Id], false);
        editor.CheckSource();
        check(!editor.Save.IsEnabled && !editor.Form.IsEnabled && editor.NotesInput.Text == "保留当前输入",
            "A hidden source cannot overwrite an in-flight form");
        manager.Select(list.Account, [list.List.Id, other.List.Id], true);
        editor.CheckSource();
        check(editor.Save.IsEnabled && editor.Form.IsEnabled && editor.Dirty, "Rebinding retains unsaved notes");
        editor.NotesInput.Text = item.Notes;
        editor.Close();
        var empty = new ReminderEditor(manager, list, null, manager.SaveAsync, TaskFilter.Flagged);
        empty.TitleInput.Text = "新建普通提醒";
        check(empty.BuildChange() is { Action: "create", Patch.Count: 2, RequestId: not null },
            "Create on the selected smart list without spurious fields");
        empty.TitleInput.Text = "";
        empty.Close();
        var old = new ReminderEditor(manager, manager.Target(legacy.SourceId)!, legacy, manager.SaveAsync);
        check(old.TitleInput.IsReadOnly && !old.UseDate.IsEnabled && !old.Urgent.IsEnabled &&
            old.Save.Visibility == Visibility.Collapsed && !old.PickImage.IsEnabled, "Legacy details read-only");
        old.Close();
        var next = ReminderFields.NextHour(new DateTime(2030, 3, 31, 23, 45, 38), null);
        check(next == new DateTime(2030, 4, 1, 0, 0, 0), "Urgent default rolls over midnight");
        check(Enumerable.SequenceEqual(menu.Items.OfType<MenuItem>().Skip(1).Select(m => m.Header as string),
            ["标记为完成", "截止日期", "取消紧急", "移至列表", "用所选项目新建分区\n（1 个项目）", "标签", "优先级", "剪切", "拷贝"]),
            "Native menu groups and order");
        check(menu.Items.OfType<MenuItem>().Single(m => (m.Header as string)?.Contains("新建分区") == true).IsEnabled,
            "CloudKit section action is available for ordinary records");
        var assign = ReminderChange.SetSection(item, null, "  采购  ");
        var sectionJson = System.Text.Json.JsonSerializer.SerializeToElement(assign.Patch);
        check(sectionJson.GetProperty("section").GetProperty("name").GetString() == "采购" &&
            assign.Version == item.Version && assign.SourceId == item.SourceId, "Native section creation uses the source revision");
        var pick = ReminderChange.SetSection(item, new("section", "Same title", "version"));
        var existing = System.Text.Json.JsonSerializer.SerializeToElement(pick.Patch).GetProperty("section");
        check(existing.GetProperty("id").GetString() == "section" && existing.GetProperty("version").GetString() == "version" &&
            ReminderChange.SetSection(item, null).Patch!["section"] == null, "Move by section identity or clear membership");
        check(menu.FlagAction.Text == "取消旗标" && menu.Flag.IsEnabled && menu.Delete.IsEnabled,
            "Three top shortcuts respect the item's state");
        void Invoke(Action act, string field)
        {
            fake.Last = null;
            act();
            var stop = DateTime.UtcNow.AddSeconds(3);
            while (ui.Pending != null && DateTime.UtcNow < stop)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            check(fake.Last is { Mode: "write", Region: "CN", Change: { } c } && c.Id == item.Id &&
                c.SourceId == item.SourceId && c.Version == item.Version && c.Patch?.ContainsKey(field) == true,
                "Menu sends only the concrete CloudKit edit for " + field);
        }
        Invoke(() => menu.Flag.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), "flagged");
        MenuItem Choice(string label) => menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, label));
        Invoke(() => Choice("取消紧急").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), "urgent");
        Invoke(() => ((MenuItem)Choice("优先级").Items[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), "priority");
        Invoke(() => ((MenuItem)Choice("截止日期").Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), "dueDate");
        Invoke(() => ((MenuItem)Choice("移至列表").Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), "destination");
        var active = card.Rows.Children.OfType<DockPanel>().Single(row => row.Tag is Todo t && t.Id == item.Id);
        Invoke(() => active.Children.OfType<CheckBox>().Single().IsChecked = true, "completed");
        var full = new TaskCard(book, new(), () => { }, owner, full: true);
        full.Navigate(item.SourceId);
        var row = full.Rows.Children.OfType<DockPanel>().Single(p => p.Tag is Todo t && t.Id == item.Id);
        row.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single()
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        full.Measure(new Size(520, 380));
        full.Arrange(new Rect(0, 0, 520, 380));
        full.UpdateLayout();
        var title = WidgetChecks.Children(full.Rows).OfType<TextBox>().Single(t => t.MaxLength == 256);
        title.Text = "检查行内标题";
        Invoke(() => full.SaveDraft(), "title");
        check(!full.NoteChanged && fake.Last?.Change?.Patch is { Count: 1 } text && Equals(text["title"], title.Text),
            "Saving an inline title preserves all untouched fields including notes");
        check(outlookRequests == 0, "Reminders never use the Outlook mutation path");
        card.FlaggedFilter.IsChecked = true;
        check(card.Rows.Children.OfType<DockPanel>().Count() == 1 && card.Total.Text == "1",
            "Only the flagged reminder passes the filter");
        card.UrgentFilter.IsChecked = true;
        check(card.FlaggedFilter.IsChecked == false && card.UrgentFilter.IsChecked == true, "Filters stay exclusive");
        card.UrgentFilter.IsChecked = false;
        check(card.Rows.Children.OfType<DockPanel>().Count() == 3, "Clear smart filter");
        var pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[] { 0, 90, 240, 0 }, 4);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(pixel));
        using var stream = new MemoryStream();
        png.Save(stream);
        stream.Position = 0;
        var encoded = ReminderEditor.EncodeImage(stream);
        check(encoded.Data.Width == 1 && encoded.Data.Height == 1 && encoded.Data.Data.StartsWith("/9j/", StringComparison.Ordinal),
            "Re-encode an attachment as JPEG");
    }
}
