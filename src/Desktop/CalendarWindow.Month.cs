using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow
{
    private const double StripHeight = 18;
    private const double WeekdaysHeight = 22;
    private const double DateHeight = 25;
    private const string DayNames = "一二三四五六日";
    private int monthLines, yearColumns;
    private bool compactMonth;
    private readonly Dictionary<DateTime, Border> selections = [];

    private static int Weeks(DateTime month) =>
        ((month.AddMonths(1) - Dates.GridStart(month)).Days + 6) / 7;

    private int MonthLines()
    {
        double height = Page.ActualHeight > 0 ? Page.ActualHeight : 500;
        return Math.Max(1, (int)Math.Floor(((height - WeekdaysHeight) /
            Weeks(MonthStart(SelectedDay)) - DateHeight - 1) / StripHeight));
    }

    private int YearColumns() => Page.ActualWidth is > 0 and < 600 ? 3 : 4;

    private void RenderMini()
    {
        MiniTitle.Content = $"{miniMonth:yyyy年M月}";
        MiniGrid.Children.Clear();
        MiniGrid.Children.Add(MiniCalendar(miniMonth, true, null));
    }

    private DateTime[] MarkedDays(DateTime month)
    {
        var until = month.AddMonths(1);
        var marked = new HashSet<DateTime>();
        foreach (var item in events.Where(e => Intersects(e, month, until)))
        {
            var first = Start(item).Date;
            var last = End(item) > Start(item) ? End(item).AddTicks(-1).Date : first;
            for (var d = first < month ? month : first; d < until && d <= last; d = d.AddDays(1)) marked.Add(d);
        }
        return marked.ToArray();
    }

    private void SelectDate(DateTime date)
    {
        if (!Active || !selections.ContainsKey(date)) return;
        if (selections.TryGetValue(SelectedDay, out var previous)) previous.BorderBrush = Brushes.Transparent;
        SelectedDay = Limit(date);
        miniMonth = MonthStart(SelectedDay);
        selections[date].BorderBrush = date == today && View != Period.Month ? Brushes.Transparent : Blue;
        RenderMini();
    }

    private Grid MiniCalendar(DateTime month, bool sidebar, IReadOnlyDictionary<DateTime, int>? activity)
    {
        var mini = Table(7, 7);
        KeyboardNavigation.SetTabNavigation(mini, KeyboardNavigationMode.Once);
        var gridStart = Dates.GridStart(month);
        for (int column = 0; column < 7; column++)
        {
            var name = Text(DayNames[column].ToString(), 10.5, Muted);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            Place(mini, name, column);
        }
        var marked = sidebar ? MarkedDays(month) : [];
        for (int i = 0; i < 42; i++)
        {
            var date = gridStart.AddDays(i);
            bool current = date == today, selected = date == SelectedDay, outside = month.Month != date.Month;
            if (outside && !sidebar) continue;
            bool on = sidebar && selected || current;
            var number = Text(date.Day.ToString(), sidebar ? 11 : 11.5,
                on ? Brushes.White : outside || IsWeekend(date) ? Muted : Ink,
                selected || current || marked.Contains(date) ? FontWeights.SemiBold : FontWeights.Normal);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            if (outside && !on) number.Opacity = .65;
            int busy = activity?.GetValueOrDefault(date) ?? 0;
            var background = on ? current ? Red : Blue : busy > 0 ?
                Palette.Alpha(busy >= 4 ? "#FF532D" : "#FFAF16", (byte)(Math.Min(busy, 5) * 27 + 43)) : Brushes.Transparent;
            var cell = new Border
            {
                Child = number, CornerRadius = new CornerRadius(on ? 13 : 4),
                MaxWidth = sidebar ? 17 : 19, MaxHeight = sidebar ? 17 : 19, Background = background,
                BorderBrush = selected && !current && !sidebar ? Blue : Brushes.Transparent, BorderThickness = new Thickness(sidebar ? 0 : 1)
            };
            var button = Clickable(cell, date.ToString("D", Dates.Chinese), () =>
            {
                if (sidebar) GoTo(date);
                else { SelectDate(date); Page.Focus(); }
            });
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            button.Padding = new Thickness(0);
            button.ToolTip = ShortDate(date) + (busy > 0 ? $" · {busy} 项" : "");
            if (!sidebar)
            {
                selections.Add(date, cell);
                button.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter) { e.Handled = true; ChangePeriod(Period.Day, date); }
                };
            }
            BindCreation(button, date);
            Place(mini, button, i % 7, 1 + i / 7);
        }
        return mini;
    }

    private void RenderYear(DateTime start)
    {
        yearColumns = YearColumns();
        int rows = 12 / yearColumns;
        var year = Table(yearColumns, rows);
        year.MinHeight = rows * 143;
        year.Margin = new Thickness(5, 0, 5, 6);
        var activity = new Dictionary<DateTime, int>();
        var until = start.AddYears(1);
        foreach (var item in events.Where(e => Intersects(e, start, until)))
        {
            var first = Start(item).Date;
            var last = End(item) > Start(item) ? End(item).AddTicks(-1).Date : first;
            for (var d = first < start ? start : first; d < until && d <= last; d = d.AddDays(1))
                activity[d] = activity.GetValueOrDefault(d) + 1;
        }
        for (int i = 0; i < 12; i++)
        {
            var month = start.AddMonths(i);
            var block = new DockPanel { Margin = new Thickness(8, 3, 8, 6) };
            var label = Text($"{month:M月}", 15, Red, FontWeights.SemiBold);
            var head = Clickable(label, $"查看{month:M月}", () => ChangePeriod(Period.Month, month));
            head.Padding = new Thickness(6, 0, 0, 2);
            DockPanel.SetDock(head, Dock.Top);
            block.Children.Add(head);
            block.Children.Add(MiniCalendar(month, false, activity));
            Place(year, block, i % yearColumns, i / yearColumns);
        }
        Page.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = year
        });
    }

    private void RenderMonth(DateTime month)
    {
        var display = new DockPanel();
        var days = Table(7);
        days.Height = WeekdaysHeight;
        DockPanel.SetDock(days, Dock.Top);
        for (int i = 0; i < 7; i++)
        {
            var weekday = Text("周" + DayNames[i], 12.5, i >= 5 ? Muted : Ink, FontWeights.Medium);
            weekday.Margin = new Thickness(0, 0, 8, 4);
            weekday.HorizontalAlignment = HorizontalAlignment.Right;
            Place(days, weekday, i);
        }
        display.Children.Add(days);
        int weeks = Weeks(month);
        var rows = Table(1, weeks);
        var first = Dates.GridStart(month);
        monthLines = MonthLines();
        compactMonth = Page.ActualWidth < 572;
        for (int row = 0; row < weeks; row++)
        {
            var monday = first.AddDays(row * 7);
            var week = Table(7);
            week.ClipToBounds = true;
            var strips = Strips(events, monday, 7);
            var extras = new int[7];
            foreach (var strip in strips.Where(s => s.Row >= monthLines))
                for (int i = strip.Day; i < strip.Day + strip.Days; i++) extras[i]++;
            for (int i = 0; i < 7; i++)
            {
                var day = monday.AddDays(i);
                var cell = new Border
                {
                    Background = IsWeekend(day) ? Weekend : Brushes.Transparent,
                    BorderBrush = Rule, BorderThickness = new(i == 0 ? 0 : 1, 1, 0, 0),
                    ClipToBounds = true
                };
                var outline = new Border
                {
                    BorderBrush = day == SelectedDay ? Blue : Brushes.Transparent,
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                    Child = DayCaption(day, month, extras[i])
                };
                selections[day] = outline;
                cell.Child = outline;
                BindCreation(cell, day);
                Place(week, cell, i);
            }
            foreach (var strip in strips.Where(s => s.Row < monthLines))
            {
                var entry = StripButton(strip.Item, monday.AddDays(strip.Day));
                entry.VerticalAlignment = VerticalAlignment.Top;
                entry.Margin = new Thickness(3, DateHeight + StripHeight * strip.Row, 2, 0);
                Place(week, entry, strip.Day, columns: strip.Days);
            }
            Place(rows, week, 0, row);
        }
        EnableDrag(rows, first, 7, weeks);
        display.Children.Add(rows);
        Page.Children.Add(display);
    }

    private DockPanel DayCaption(DateTime day, DateTime month, int extra)
    {
        var content = new DockPanel { VerticalAlignment = VerticalAlignment.Top, Height = DateHeight - 3, Margin = new(5, 0, 3, 0) };
        bool current = today == day, outside = month.Month != day.Month;
        var label = Text(day.Day.ToString(), 13, current ? Brushes.White : outside || IsWeekend(day) ? Muted : Ink,
            current ? FontWeights.SemiBold : FontWeights.Normal);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        if (outside && !current) label.Opacity = .65;
        var date = Clickable(new Border
        {
            Width = 21, Height = 21, CornerRadius = new CornerRadius(11),
            Background = current ? Red : Brushes.Transparent, Child = label
        }, day.ToString("D", Dates.Chinese), () => ChangePeriod(Period.Day, day));
        date.ToolTip = "显示" + ShortDate(day);
        DockPanel.SetDock(date, Dock.Right);
        content.Children.Add(date);
        if (extra != 0)
        {
            var button = Clickable(Text($"+{extra}", 11, Blue, FontWeights.SemiBold),
                $"另有 {extra} 项，查看{ShortDate(day)}", () => ChangePeriod(Period.Day, day));
            button.ToolTip = $"另有 {extra} 项";
            button.Margin = new Thickness(0, 0, 2, 0);
            DockPanel.SetDock(button, Dock.Right);
            content.Children.Add(button);
        }
        var parts = Dates.Parts(day);
        var lunar = Text(parts.Day == "初一" ? parts.Month : parts.Day, 10.5, Muted);
        lunar.Opacity = outside ? .45 : .85;
        if (!compactMonth || extra == 0) content.Children.Add(lunar);
        return content;
    }

    private Button StripButton(Appointment item, DateTime day)
    {
        string color = ColorOf(item);
        var row = new DockPanel();
        if (item.AllDay)
        {
            var name = Text(item.Title, 11.5, TintedInk(color), FontWeights.Medium);
            row.Children.Add(name);
        }
        else
        {
            var dot = new Border
            {
                Background = Palette.Color(color), Width = 7, Height = 7, Margin = new(0, 0, 4, 0),
                CornerRadius = new CornerRadius(4)
            };
            row.Children.Add(dot);
            var at = Text(Start(item).Date < day ? "跨日" : $"{Start(item):HH:mm}", 10.5, Muted);
            if (compactMonth) at.Visibility = Visibility.Collapsed;
            at.Margin = new Thickness(2, 0, 0, 0);
            DockPanel.SetDock(at, Dock.Right);
            row.Children.Add(at);
            row.Children.Add(Text(item.Title, 11.5));
        }
        var button = EventButton(item, row);
        button.Height = StripHeight - 1;
        button.Padding = new Thickness(3, 0, 3, 0);
        if (item.AllDay) button.Background = Palette.Alpha(color, dark ? (byte)75 : (byte)50);
        return button;
    }

    private Brush TintedInk(string hex)
    {
        var accent = ((SolidColorBrush)Palette.Color(hex)).Color;
        byte Channel(byte shade) => (byte)Math.Round(dark ? shade * .38 + 158 : shade * .53);
        return Palette.Color($"#{Channel(accent.R):X2}{Channel(accent.G):X2}{Channel(accent.B):X2}");
    }
}
