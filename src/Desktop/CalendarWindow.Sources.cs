using System.Windows.Automation;
using System.Windows.Controls;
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
    internal SubscriptionManager? Subscriptions
    {
        set { subscriptions = value; RefreshData(); }
    }
    private int searchLimit = 80;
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
        return rows;
    }

    private void RenderSources()
    {
        CalendarSources.Children.Clear();
        var rows = Sources();
        hidden.IntersectWith(rows.Keys);
        foreach (var group in rows.Values.GroupBy(r => r.Group))
        {
            var anyHidden = group.Any(r => hidden.Contains(r.Id));
            var heading = new DockPanel { Margin = new(7, 6, 5, 1) };
            var toggle = Clickable(Text(anyHidden ? "全选" : "隐藏", 11, Blue), group.Key + "显示或隐藏全部", () =>
            {
                foreach (var row in group)
                    if (anyHidden) hidden.Remove(row.Id); else hidden.Add(row.Id);
                RefreshData();
            });
            DockPanel.SetDock(toggle, Dock.Right);
            toggle.Padding = new Thickness(3, 3, 2, 3);
            heading.Children.Add(toggle);
            var label = Text(group.Key, 12, Muted, FontWeights.SemiBold);
            label.ToolTip = group.Key;
            heading.Children.Add(label);
            CalendarSources.Children.Add(heading);
            foreach (var row in group)
            {
                var content = new DockPanel();
                if (row.ReadOnly)
                {
                    var readOnly = AppMenu.Symbol("\uE72E", 11);
                    DockPanel.SetDock(readOnly, Dock.Right);
                    readOnly.Margin = new(4, 0, 0, 0);
                    readOnly.Foreground = Muted;
                    content.Children.Add(readOnly);
                }
                content.Children.Add(Text(row.Name, 13));
                var checkbox = new CheckBox
                {
                    Style = (Style)FindResource("CalendarSource"), Content = content, Tag = row,
                    IsChecked = !hidden.Contains(row.Id), Background = Palette.Color(row.Color),
                    ToolTip = row.Name + (row.ReadOnly ? " · 只读" : "") + "\n仅调整此窗口中的显示"
                };
                AutomationProperties.SetName(checkbox, group.Key + " " + row.Name);
                checkbox.Click += (_, _) =>
                {
                    if (!Active) return;
                    if (checkbox.IsChecked == true) hidden.Remove(row.Id); else hidden.Add(row.Id);
                    RefreshData();
                };
                var menu = new AppMenu();
                menu.Add("仅显示此日历", "\uE890", () =>
                {
                    if (!Active) return;
                    hidden.Clear();
                    hidden.UnionWith(rows.Keys.Where(id => id != row.Id));
                    RefreshData();
                });
                menu.Add("显示全部日历", "\uE8A9", () => { if (Active) { hidden.Clear(); RefreshData(); } });
                checkbox.ContextMenu = menu;
                TrackMenu(menu);
                checkbox.Unloaded += (_, _) => menu.IsOpen = false;
                CalendarSources.Children.Add(checkbox);
            }
        }
        if (rows.Count == 0)
        {
            var none = Text("尚未连接日历", 12.5, Muted);
            none.Margin = new Thickness(8, 12, 8, 6);
            CalendarSources.Children.Add(none);
            var connect = Clickable(Text("打开设置…", 13, Blue), "打开设置", () =>
                OpenSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            connect.Padding = new Thickness(8, 4, 0, 4);
            CalendarSources.Children.Add(connect);
        }
    }

    private void RenderSearch()
    {
        Results.Children.Clear();
        string term = Search.Text.Trim();
        if (term.Length == 0)
        {
            searchLimit = 80;
            ClearSearch.Visibility = Found.Visibility = Visibility.Collapsed;
            Search.Padding = new(0, 0, 8, 0);
            FitSidebar();
            return;
        }
        ClearSearch.Visibility = Found.Visibility = Visibility.Visible;
        Search.Padding = new(0, 0, 26, 0);
        FitSidebar();
        bool Contains(string? text) => text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true;
        var matches = events.Where(e => Contains(e.Title) || Contains(e.Location) || Contains(e.Notes) || Contains(e.SourceName))
            .OrderBy(e => e.Start).ToArray();
        ResultsCaption.Text = $"搜索结果   {matches.Length}";
        if (matches.Length == 0)
        {
            var hint = Text("在已显示的日历中未找到匹配的日程。", 12, Muted);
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
                var heading = Text(date.ToString("yyyy年M月d日 dddd", Dates.Chinese), 11.5, Muted, FontWeights.SemiBold);
                heading.Margin = new Thickness(8, 8, 5, 4);
                Results.Children.Add(heading);
                previous = date;
            }
            var stack = new StackPanel { Margin = new Thickness(8, 1, 0, 1) };
            stack.Children.Add(Text(item.Title, 13, weight: FontWeights.SemiBold));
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
