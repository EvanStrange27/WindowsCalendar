using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal sealed record CalendarSourceRow(string Id, string Group, string Name, string Color, bool ReadOnly);

internal sealed partial class AccountWorkspace
{
    // A calendar can be empty in the current range. The selected catalog, not
    // just the event list, supplies sidebar rows, including those empty sources.
    internal IEnumerable<CalendarSourceRow> CalendarSidebar()
    {
        if (selection == null) yield break;
        foreach (var calendar in selection.Visible)
        {
            if (!visible.TryGetValue(calendar.Id, out var source)) continue;
            var group = calendar.AccountLabel ?? "iCloud";
            string label = calendar.DisplayName;
            if (label.StartsWith(group + " · ", StringComparison.Ordinal)) label = label[(group.Length + 3)..];
            yield return new(source.Id, group, label, calendar.DisplayColor, !calendar.CanWrite);
        }
    }
}

internal partial class CalendarWindow
{
    private SubscriptionManager? subscriptions;
    internal Action? ManageCloud { get; init; }
    internal Action? ManageFeeds { get; init; }
    internal Action? ManageReminders { get; init; }
    internal SubscriptionManager? Subscriptions
    {
        set { subscriptions = value; RefreshData(); }
    }
    private int searchLimit = 80;
    private bool listPinned;
    private readonly HashSet<string> folded = [];
    private static string ColorOf(Appointment e) =>
        e.Accent is { Length: 7 } color && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
            ? color : e.SourceId == DemoWorkspace.Life ? "#FF375F" : "#2489DC";

    private Dictionary<string, CalendarSourceRow> Sources()
    {
        var rows = new Dictionary<string, CalendarSourceRow>();
        if (accounts != null)
            foreach (var row in accounts.CalendarSidebar()) rows.TryAdd(row.Id, row);
        if (book.Demo)
            foreach (var id in new[] { DemoWorkspace.Work, DemoWorkspace.Life })
                rows[id] = new(id, "我的日历", DemoWorkspace.SourceName(id),
                    id == DemoWorkspace.Work ? "#2489DC" : "#FF375F", false);
        if (subscriptions != null)
            foreach (var row in subscriptions.Rows.Where(r => r.Enabled))
                rows.TryAdd(row.Id, new(row.Id, "已订阅", row.Name, row.Color, true));
        foreach (var item in book.Events)
        {
            if (rows.ContainsKey(item.SourceId)) continue;
            bool feed = item.SourceId.StartsWith("ics:", StringComparison.Ordinal);
            rows[item.SourceId] = new(item.SourceId, feed ? "已订阅" : "iCloud",
                feed && item.SourceName.EndsWith(" · 订阅", StringComparison.Ordinal)
                    ? item.SourceName[..^5] : item.SourceName, ColorOf(item), !book.Demo);
        }
        if (book.ReminderLists.Count > 0)
            rows.Add(CalendarVisibility.Scheduled, new(CalendarVisibility.Scheduled, "其他", "计划的提醒事项", "#367DFB", false));
        return rows;
    }

    private void RenderSources()
    {
        var focused = CalendarSources.Children.OfType<CheckBox>().FirstOrDefault(c => c.IsKeyboardFocusWithin)?.Tag;
        CalendarSources.Children.Clear();
        var rows = Sources();
        foreach (var group in rows.Values.GroupBy(r => r.Group).OrderBy(g =>
            g.Key == "其他" ? 2 : g.Key == "已订阅" ? 1 : 0))
        {
            bool collapsed = folded.Contains(group.Key);
            bool anyHidden = group.Any(r => !Display.Visible(r.Id));
            bool anyVisible = group.Any(r => Display.Visible(r.Id));
            var heading = new DockPanel { Margin = new(4, 9, 2, 2) };
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("CalendarSource"), IsChecked = !anyHidden ? true : anyVisible ? null : false,
                Background = Muted, BorderBrush = dark ? Brushes.Black : Brushes.White,
                ToolTip = anyHidden ? "显示本组全部日历" : "隐藏本组全部日历", Margin = new(0, -4, -9, -4)
            };
            AutomationProperties.SetName(toggle, group.Key + "显示或隐藏全部");
            void ToggleGroup(object sender, RoutedEventArgs e)
            {
                if (Active && CalendarSources.Children.Contains(heading))
                    Display.Show(group.Select(r => r.Id), anyHidden);
            }
            toggle.Checked += ToggleGroup;
            toggle.Unchecked += ToggleGroup;
            DockPanel.SetDock(toggle, Dock.Right);
            heading.Children.Add(toggle);
            var rowHead = new DockPanel();
            var arrow = AppMenu.Symbol(collapsed ? "\uE76C" : "\uE70D", 12);
            arrow.Foreground = Muted;
            arrow.Margin = new Thickness(0, 0, 8, 0);
            rowHead.Children.Add(arrow);
            var label = Text(group.Key, 14.5, Muted, FontWeights.SemiBold);
            label.ToolTip = group.Key;
            rowHead.Children.Add(label);
            var fold = Clickable(rowHead, (collapsed ? "展开" : "折叠") + group.Key, () =>
            {
                if (!folded.Remove(group.Key)) folded.Add(group.Key);
                RenderSources();
            });
            fold.Padding = new(5, 4, 2, 4);
            heading.Children.Add(fold);
            CalendarSources.Children.Add(heading);
            if (collapsed) continue;
            foreach (var row in group)
            {
                var checkbox = SourceCheckbox(row, rows);
                CalendarSources.Children.Add(checkbox);
                if (row == focused as CalendarSourceRow) checkbox.Focus();
            }
        }
        if (rows.ContainsKey(CalendarVisibility.Scheduled) && !folded.Contains("其他"))
        {
            var completed = new CheckBox
            {
                IsChecked = Display.CompletedReminders, Style = (Style)FindResource("ReminderSwitch"),
                Margin = new(0, 8, 0, 4), IsEnabled = Display.Visible(CalendarVisibility.Scheduled),
                Tag = "completed"
            };
            AutomationProperties.SetName(completed, "显示已完成的提醒事项");
            void ToggleCompleted(object sender, RoutedEventArgs e)
            {
                if (Active && CalendarSources.Children.Contains(completed))
                    Display.ShowCompleted(completed.IsChecked == true);
            }
            completed.Checked += ToggleCompleted;
            completed.Unchecked += ToggleCompleted;
            CalendarSources.Children.Add(completed);
            if (focused as string == "completed") completed.Focus();
        }
        if (rows.Count == 0)
        {
            var none = Text("尚未连接日历", 14, Muted);
            none.Margin = new Thickness(9, 16, 8, 8);
            CalendarSources.Children.Add(none);
        }
        if (!book.Demo)
        {
            var connect = Clickable(Text("＋  添加日历或订阅", 14, Red), "添加日历或订阅");
            var add = new AppMenu();
            void Manage(Action? action)
            {
                if (!Active || !CalendarSources.Children.Contains(connect)) return;
                if (action != null) action();
                else OpenSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            add.Add("连接 iCloud 日历…", "\uE753", () => Manage(ManageCloud));
            add.Add("节假日、休班标记与 ICS 订阅…", "\uE787", () => Manage(ManageFeeds));
            add.Add("连接提醒事项…", "\uE73B", () => Manage(ManageReminders));
            TrackMenu(add);
            connect.Click += (_, args) =>
            {
                args.Handled = true;
                if (CalendarSources.Children.Contains(connect)) ShowOptions(add, connect);
            };
            connect.Unloaded += (_, _) => add.IsOpen = false;
            connect.Padding = new Thickness(9, 10, 0, 10);
            CalendarSources.Children.Add(connect);
        }
        if (Display.Warning is { } notice)
        {
            var warning = Text(notice, 12.5, Muted);
            warning.TextWrapping = TextWrapping.Wrap;
            warning.Margin = new(9, 8, 9, 0);
            CalendarSources.Children.Add(warning);
        }
    }

    private void ShowOptions(AppMenu menu, Button button)
    {
        if (!Active) return;
        menu.Placement = PlacementMode.Bottom;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    private CheckBox SourceCheckbox(CalendarSourceRow row, Dictionary<string, CalendarSourceRow> rows)
    {
        var content = new DockPanel();
        bool subscription = row.Id.StartsWith("ics:", StringComparison.Ordinal);
        bool scheduled = row.Id == CalendarVisibility.Scheduled;
        var color = (SolidColorBrush)Palette.Color(row.Color);
        double brightness = (color.Color.R * .3 + color.Color.G * .59 + color.Color.B * .11) / 255;
        var checkbox = new CheckBox
        {
            Style = (Style)FindResource("CalendarSource"), Content = content, Tag = row,
            IsChecked = Display.Visible(row.Id), Background = color,
            BorderBrush = brightness > .75 ? Palette.Color("#343438") : Brushes.White,
            ToolTip = row.Name + (row.ReadOnly ? " · 只读" : "") + "\n同时控制日历和桌面组件的显示，不更改连接。\n按住 Alt 点按可单独显示，再次点按可显示全部。"
        };
        AutomationProperties.SetName(checkbox, row.Group + " " + row.Name);
        bool Current() => Active && CalendarSources.Children.Contains(checkbox);
        void ToggleSource(object sender, RoutedEventArgs e)
        {
            if (!Current()) return;
            if (Keyboard.Modifiers != ModifierKeys.Alt) Display.Show([row.Id], checkbox.IsChecked == true);
            else if (rows.Keys.Where(Display.Visible).SequenceEqual([row.Id])) Display.ShowAll();
            else Display.ShowOnly(rows.Keys, row.Id);
        }
        checkbox.Checked += ToggleSource;
        checkbox.Unchecked += ToggleSource;
        var menu = new AppMenu();
        menu.Add("仅显示此日历", "\uE890", () => { if (Current()) Display.ShowOnly(rows.Keys, row.Id); });
        menu.Add("显示全部日历", "\uE8A9", () => { if (Current()) Display.ShowAll(); });
        menu.Add("隐藏全部日历", "\uED1A", () => { if (Current()) Display.Show(rows.Keys, false); });
        if (!book.Demo)
        {
            menu.Divide();
            menu.Add(subscription ? "管理订阅与颜色…" : scheduled ? "管理提醒事项账户…" : "管理日历账户…", "\uE713", () =>
            {
                if (!Current()) return;
                var action = subscription ? ManageFeeds : scheduled ? ManageReminders : ManageCloud;
                if (action != null) action();
                else OpenSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
        }
        checkbox.ContextMenu = menu;
        TrackMenu(menu);
        checkbox.Unloaded += (_, _) => menu.IsOpen = false;
        if (!scheduled)
        {
            var icon = AppMenu.Symbol("\uE946", 18);
            icon.Foreground = Red;
            var info = Clickable(icon, row.Name + " 日历选项");
            info.ToolTip = "日历选项";
            info.Width = 26;
            info.Height = 27;
            info.HorizontalContentAlignment = HorizontalAlignment.Center;
            info.Margin = new(4, 0, 0, 0);
            info.Click += (_, args) => { args.Handled = true; if (Current()) ShowOptions(menu, info); };
            DockPanel.SetDock(info, Dock.Right);
            content.Children.Add(info);
        }
        var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(Text(row.Name, 14.5));
        if (row.ReadOnly) name.Children.Add(Text(subscription ? "已订阅" : "只读", 11.5, Muted));
        content.Children.Add(name);
        return checkbox;
    }

    private void ToggleList()
    {
        listPinned = Found.Visibility != Visibility.Visible;
        if (Search.Text.Length != 0) Search.Clear();
        searchLimit = 80;
        ResultsScroll.ScrollToHome();
        RenderSearch();
    }

    private void FocusResult(int delta)
    {
        var rows = Results.Children.OfType<Button>().ToArray();
        int index = Array.FindIndex(rows, b => b.IsKeyboardFocusWithin) + delta;
        if (index < 0) Search.Focus();
        else if (index < rows.Length)
        {
            rows[index].Focus();
            rows[index].BringIntoView();
        }
    }

    private void RenderSearch()
    {
        Results.Children.Clear();
        string term = Search.Text.Trim();
        if (term.Length == 0 && !listPinned)
        {
            searchLimit = 80;
            ToolActive(ShowList, false);
            ClearSearch.Visibility = Found.Visibility = Visibility.Collapsed;
            Search.Padding = new(0, 0, 8, 0);
            FitSidebar();
            return;
        }
        Found.Visibility = Visibility.Visible;
        ClearSearch.Visibility = term.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ToolActive(ShowList, true);
        Search.Padding = new(0, 0, 26, 0);
        FitSidebar();
        bool Contains(string? text) => text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true;
        var matches = events.Where(e => term.Length == 0 ? Start(e) >= SelectedDay || End(e) > SelectedDay :
                Contains(e.Title) || Contains(e.Location) || Contains(e.Notes) || Contains(e.SourceName))
            .OrderBy(e => e.Start).ToArray();
        ResultsCaption.Text = term.Length == 0 ? $"{SelectedDay:M月d日}起" : $"搜索结果   {matches.Length}";
        if (matches.Length == 0)
        {
            var hint = Text(term.Length == 0 ? "没有即将到来的日程" : "没有匹配的日程", 13, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(8, 8, 8, 0);
            Results.Children.Add(hint);
            return;
        }
        DateTime? previous = null;
        foreach (var item in matches.Take(searchLimit))
        {
            var date = Start(item).Date;
            if (previous != date)
            {
                var heading = Text(date.ToString("yyyy年M月d日 dddd", Dates.Chinese) + MarkSuffix(date), 12.5, Muted, FontWeights.SemiBold);
                heading.Margin = new Thickness(8, 8, 5, 4);
                Results.Children.Add(heading);
                previous = date;
            }
            var stack = new StackPanel { Margin = new Thickness(8, 1, 0, 1) };
            stack.Children.Add(Text(item.Title, 14, weight: FontWeights.SemiBold));
            stack.Children.Add(Text(TimeLabel(item), 12, Muted));
            if (!string.IsNullOrWhiteSpace(item.Location)) stack.Children.Add(Text(item.Location, 12, Muted));
            var block = new Border
            {
                BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Palette.Color(ColorOf(item)),
                CornerRadius = new CornerRadius(1.5), Child = stack
            };
            var button = EventButton(item, block, fromSearch: true);
            button.Padding = new Thickness(8, 5, 5, 5);
            Results.Children.Add(button);
        }
        if (matches.Length > searchLimit)
        {
            var append = Clickable(Text("显示更多", 13, Blue), "显示更多搜索结果",
                () => { searchLimit += 80; RenderSearch(); });
            append.Padding = new Thickness(8);
            Results.Children.Add(append);
        }
    }
}
