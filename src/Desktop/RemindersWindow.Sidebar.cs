using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class RemindersWindow
{
    private sealed record Smart(string Name, TaskFilter Filter, string Light, string Dark, string From, string To,
        bool Done = false);
    private static readonly Smart[] SmartViews =
    [
        new("今天", TaskFilter.Today, "#347FF2", "#56A6FF", "#80B6E8", "#5895D9"),
        new("计划", TaskFilter.Scheduled, "#E44640", "#FF655F", "#E09694", "#CF7070"),
        new("全部", TaskFilter.All, "#404145", "#D8D9DD", "#696B71", "#3E4046"),
        new("旗标", TaskFilter.Flagged, "#DC7610", "#FFAE43", "#EBBB81", "#D88F47"),
        new("紧急", TaskFilter.Urgent, "#ED3867", "#FF668B", "#DE8EAA", "#C7597D"),
        new("完成", TaskFilter.All, "#757980", "#BDC1C8", "#9CA6AF", "#727C85", true)
    ];
    private readonly HashSet<string> foldedAccounts = [];

    private Brush Accent(Smart view) => Palette.Color(dark ? view.Dark : view.Light);

    private void OpenSmart(int index)
    {
        if (Inactive) return;
        var view = SmartViews[index];
        if (Card.CurrentList == null && !Card.HasSearch &&
            Card.SmartList == view.Filter && Card.CompletedOnly == view.Done) return;
        Card.ShowView(null, view.Filter, view.Done);
    }

    private static Path Shape(string geometry, Brush color, double size, double thickness = 1.5) => new()
    {
        Data = Geometry.Parse(geometry), Stroke = color, StrokeThickness = thickness, Width = size, Height = size,
        StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    private static FrameworkElement SmartIcon(Smart view, Brush ink)
    {
        if (view.Done) return Shape("M2,9 L7,13.5 L16,3.5", ink, 18, 2.2);
        if (view.Filter == TaskFilter.Urgent) return new AlarmIcon { Width = 21, Height = 21, Foreground = ink };
        if (view.Filter == TaskFilter.Flagged)
            return new Grid
            {
                Children =
                {
                    Shape("M3.5,2 L3.5,16", ink, 18),
                    new Path { Width = 18, Height = 18, Fill = ink,
                        Data = Geometry.Parse("M3.5,2.5 Q7,1 10,2.5 T15.5,2.5 V11 Q13,12.5 10,11 T3.5,11 Z") }
                }
            };
        if (view.Filter == TaskFilter.All)
            return Shape("M1.5,10 L3.8,3 H14.2 L16.5,10 V14.8 H1.5 Z M2,10 H6 L7,12 H11 L12,10 H16", ink, 18);
        var calendar = new Grid();
        calendar.Children.Add(Shape("M3,3 H15 Q16,3 16,4 V15 Q16,16 15,16 H3 Q2,16 2,15 V4 Q2,3 3,3 Z " +
            "M2,6 H16 M5,1.5 V4 M13,1.5 V4", ink, 18, 1.35));
        if (view.Filter == TaskFilter.Today)
            calendar.Children.Add(new TextBlock { Text = DateTime.Today.Day.ToString(), Foreground = ink,
                FontFamily = new FontFamily("Segoe UI"), FontWeight = FontWeights.Bold, FontSize = 8,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 3, 0, 0) });
        else
            calendar.Children.Add(Shape("M5,9 h.4 M9,9 h.4 M13,9 h.4 M5,13 h.4 M9,13 h.4 M13,13 h.4", ink, 18, 2));
        return calendar;
    }

    private void DrawSmartTiles()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var view in SmartViews)
        {
            bool active = Card.CurrentList == null && !Card.HasSearch &&
                Card.SmartList == view.Filter && Card.CompletedOnly == view.Done;
            int count = book.Tasks.Count(t => t.Completed == view.Done && t.Matches(view.Filter, today));
            var tile = new Grid();
            tile.Children.Add(new Viewbox
            {
                Width = 26, Height = 26, Margin = new(0, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Left, Child = SmartIcon(view, Brushes.White)
            });
            tile.Children.Add(new TextBlock
            {
                Text = view.Name, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom,
                Foreground = Brushes.White
            });
            tile.Children.Add(new Viewbox
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                StretchDirection = StretchDirection.DownOnly, MaxHeight = 31, Margin = new(30, -3, 0, 0),
                Child = new TextBlock { Text = count.ToString(), FontSize = 25, FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White }
            });
            int index = SmartTiles.Children.Count;
            Color Tone(string hex)
            {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                return dark ? Color.Multiply(color, .61f) with { A = 255 } : color;
            }
            var button = new Button { Content = tile, Style = (Style)FindResource("SmartTile"),
                Background = new LinearGradientBrush(Tone(view.From), Tone(view.To), 36),
                BorderBrush = active ? Palette.Color(dark ? "#868991" : "#BFC6D0") : Brushes.Transparent,
                ToolTip = $"{view.Name}  Ctrl+{index + 1}" };
            AutomationProperties.SetName(button, $"{view.Name} {count}");
            button.Click += (_, _) => OpenSmart(index);
            SmartTiles.Children.Add(button);
        }
    }

    private bool Group(string key, string label, bool unavailable = false)
    {
        bool hidden = foldedAccounts.Contains(key);
        var row = new DockPanel();
        var chevron = AppMenu.Symbol(hidden ? "\uE76C" : "\uE70D", 10);
        DockPanel.SetDock(chevron, Dock.Right);
        row.Children.Add(chevron);
        row.Children.Add(new TextBlock { Text = label + (unavailable ? "  ·  未刷新" : ""),
            TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button { Style = (Style)FindResource("SectionCaption"), Content = row,
            ToolTip = (hidden ? "展开" : "折叠") + label };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            if (!foldedAccounts.Remove(key)) foldedAccounts.Add(key);
            ListRows.Children.Clear();
            DrawSources();
        };
        ListRows.Children.Add(button);
        return !hidden;
    }

    private void DrawSources()
    {
        if (Inactive) return;
        var counts = book.Tasks.Where(t => !t.Completed).GroupBy(t => t.SourceId ?? DemoWorkspace.TaskSource)
            .ToDictionary(g => g.Key, g => g.Count());
        if (book.Demo)
        {
            if (Group("demo", "离线演示"))
                AddSource(DemoWorkspace.TaskSource, DemoWorkspace.SourceName(DemoWorkspace.TaskSource),
                    counts.GetValueOrDefault(DemoWorkspace.TaskSource));
            return;
        }
        if (accounts?.Reminders is { } manager)
        {
            foreach (var (owner, number) in Card.FullOwners)
            {
                var lists = manager.Targets.Where(t => t.Account == owner).ToArray();
                if (lists.Length == 0) continue;
                var label = manager.MultipleAccounts ? $"iCloud  ·  账户 {number}" : "iCloud";
                if (!Group(owner.Region, label, !owner.Live)) continue;
                foreach (var target in lists)
                    AddSource(target.List.Id, owner.ListName(target.List), counts.GetValueOrDefault(target.List.Id));
            }
        }
        else if (book.ReminderLists.Count > 0 && Group("cloud", "iCloud"))
            foreach (var (id, name) in book.ReminderLists) AddSource(id, name, counts.GetValueOrDefault(id));
        var outlook = book.TaskLists.Where(pair => !book.ReminderLists.ContainsKey(pair.Key)).ToArray();
        if (outlook.Length > 0 && Group("outlook", "Outlook", accounts?.CanOpenTasks != true))
            foreach (var (id, name) in outlook) AddSource(id, name, counts.GetValueOrDefault(id));
        var tags = book.Tasks.Where(t => t.IsReminder).SelectMany(t => accounts?.Reminders?.Item(t.Id)?.Tags ?? [])
            .Select(t => "#" + t.TrimStart('#')).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (tags.Length > 0 && Group("tags", "标签"))
        {
            var wrap = new WrapPanel { Margin = new(4, 1, 2, 0) };
            foreach (var tag in tags)
            {
                bool active = Card.FilterTags.Contains(tag, StringComparer.OrdinalIgnoreCase);
                var button = new Button { Style = (Style)FindResource("MacTool"), FontSize = 13, Height = 25,
                    Content = new TextBlock { Text = tag, TextTrimming = TextTrimming.CharacterEllipsis },
                    ToolTip = active ? "取消筛选 " + tag : "筛选 " + tag, Tag = tag,
                    Background = (Brush)FindResource(active ? "MacBlue" : "MacSearchFill"),
                    Foreground = active ? Brushes.White : (Brush)FindResource("MacText"), Margin = new(2), MaxWidth = 175 };
                AutomationProperties.SetName(button, tag);
                button.Click += (_, _) => Search(active
                    ? Card.FilterTags.Where(t => !t.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : [.. Card.FilterTags, tag]);
                wrap.Children.Add(button);
            }
            ListRows.Children.Add(wrap);
        }
        if (ListRows.Children.Count == 0)
        {
            var connect = new Button { Content = "管理账户…", Style = (Style)FindResource("MacTool"),
                Foreground = (Brush)FindResource("MacBlue"), HorizontalAlignment = HorizontalAlignment.Left };
            connect.Click += (_, _) => settings();
            ListRows.Children.Add(connect);
        }
    }

    private void AddSource(string id, string name, int count)
    {
        var row = new DockPanel();
        row.Children.Add(new Border
        {
            Background = Card.ListBrush(id), Width = 27, Height = 27, CornerRadius = new(14), Margin = new(0, 0, 10, 0),
            Child = Shape("M2.5,4 H3 M2.5,8 H3 M2.5,12 H3 M6,4 H13.5 M6,8 H13.5 M6,12 H13.5", Brushes.White, 16, 1.4)
        });
        var total = new TextBlock { Text = count.ToString(), VerticalAlignment = VerticalAlignment.Center,
            Margin = new(8, 0, 0, 0), Foreground = (Brush)FindResource("MacMuted") };
        DockPanel.SetDock(total, Dock.Right);
        row.Children.Add(total);
        row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Tag = id, Content = row, Style = (Style)FindResource("SourceRow"),
            Background = Card.CurrentList == id ? Palette.Color(dark ? "#454950" : "#D7DCE2") : Brushes.Transparent,
            ToolTip = name };
        AutomationProperties.SetName(button, $"{name} {count}");
        button.Click += (_, _) => GoTo(id, TaskFilter.All);
        if (accounts?.Reminders?.Target(id) is { Writable: true, Account.CanManage: true, List.Version: not null } target)
        {
            var menu = new AppMenu();
            menu.Add("重命名列表", "\uE8AC", () => Card.ManageList("renameList", id));
            menu.Add("新建分区", "\uE8FD", () => Card.ManageList("createSection", id), target.List.SectionsLoaded);
            menu.Divide();
            menu.Add("删除列表", "\uE74D", () => Card.ManageList("deleteList", id), destructive: true);
            button.ContextMenu = menu;
            button.Unloaded += (_, _) => menu.IsOpen = false;
        }
        ListRows.Children.Add(button);
    }
}
