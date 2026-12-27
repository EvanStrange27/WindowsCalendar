using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow
{
    private const double StripHeight = 20;
    private const double WeekdaysHeight = 31;
    private const double DateHeight = 31;
    private string DayNames => Display.MondayFirst ? "一二三四五六日" : "日一二三四五六";
    private int monthLines, yearColumns;
    private enum MonthLayout { Compact, Regular, Wide }
    private MonthLayout monthWidth;
    private MonthLayout MonthWidth => Page.ActualWidth switch
    {
        < 572 => MonthLayout.Compact, < 780 => MonthLayout.Regular, _ => MonthLayout.Wide
    };
    private readonly Dictionary<DateTime, Border> selections = [];

    private int Weeks(DateTime month) =>
        ((month.AddMonths(1) - WeekStart(month)).Days + 6) / 7;

    private int MonthLines()
    {
        double height = Page.ActualHeight > 0 ? Page.ActualHeight : 500;
        return Math.Max(1, (int)Math.Floor(((height - WeekdaysHeight) /
            Weeks(MonthStart(SelectedDay)) - DateHeight - 1) / StripHeight));
    }

    private int YearColumns() => Page.ActualWidth switch { > 0 and < 548 => 2, < 724 => 3, _ => 4 };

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
        selections[date].BorderBrush = date == today ? Brushes.Transparent : Blue;
        if (View == Period.Week) Heading.Text = $"{SelectedDay:yyyy年M月}";
        RenderMini();
        if (listPinned) RenderSearch();
    }

    private Grid MiniCalendar(DateTime month, bool sidebar, IReadOnlyDictionary<DateTime, int>? activity)
    {
        var mini = Table(7, 7);
        KeyboardNavigation.SetTabNavigation(mini, KeyboardNavigationMode.Once);
        var gridStart = WeekStart(month);
        for (int column = 0; column < 7; column++)
        {
            var name = Text(DayNames[column].ToString(), 11, DayNames[column] is '六' or '日' ? Muted : Ink);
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
            var number = Text(date.Day.ToString(), sidebar ? 11.5 : 12,
                on ? Brushes.White : outside || IsWeekend(date) ? Muted : Ink,
                selected || current || marked.Contains(date) ? FontWeights.SemiBold : FontWeights.Normal);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            if (outside && !on) number.Opacity = .65;
            int busy = activity?.GetValueOrDefault(date) ?? 0;
            var mark = DayMark(date);
            var cell = new Border
            {
                Child = number, CornerRadius = new CornerRadius(11),
                MaxWidth = 21, MaxHeight = 21, Background = on ? current ? Red : Blue : Brushes.Transparent,
                BorderBrush = selected && !current && !sidebar ? Blue : Brushes.Transparent, BorderThickness = new Thickness(sidebar ? 0 : 1)
            };
            var content = new Grid();
            content.Children.Add(cell);
            if (mark != null)
            {
                cell.Margin = new Thickness(0, 0, 6, 0);
                var badge = DayBadge(mark, 8);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Top;
                content.Children.Add(badge);
            }
            if (Dates.Parts(date) is { Day: "初一" } lunar && !on)
                content.Children.Add(new Border
                {
                    Height = lunar.Month == "正月" ? 2 : 1, Width = 10, Background = Red,
                    VerticalAlignment = VerticalAlignment.Bottom, Margin = cell.Margin
                });
            var button = Clickable(content, date.ToString("D", Dates.Chinese) + MarkSuffix(date), () =>
            {
                if (sidebar) GoTo(date);
                else { SelectDate(date); Page.Focus(); }
            });
            button.VerticalContentAlignment = VerticalAlignment.Stretch;
            button.Padding = new Thickness(0);
            button.ToolTip = ShortDate(date) + MarkSuffix(date) + (busy > 0 ? $" · {busy} 项" : "");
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
        year.MinHeight = rows * 194;
        year.Margin = new Thickness(11, 0, 11, 10);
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
            var label = Text($"{month:M月}", 17, month == MonthStart(today) ? Red : Ink, FontWeights.SemiBold);
            var head = Clickable(label, $"查看{month:M月}", () => ChangePeriod(Period.Month, month));
            head.Padding = new Thickness(6, 0, 0, 8);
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
            var weekday = Text("周" + DayNames[i], 14.5, DayNames[i] is '六' or '日' ? Muted : Ink, FontWeights.Medium);
            weekday.Margin = new Thickness(0, 0, 10, 6);
            weekday.HorizontalAlignment = HorizontalAlignment.Right;
            Place(days, weekday, i);
        }
        display.Children.Add(days);
        int weeks = Weeks(month);
        var rows = Table(1, weeks);
        var first = WeekStart(month);
        monthLines = MonthLines();
        monthWidth = MonthWidth;
        for (int row = 0; row < weeks; row++)
        {
            var weekStart = first.AddDays(row * 7);
            var week = Table(7);
            week.ClipToBounds = true;
            var strips = Strips(events, weekStart, 7);
            var extras = new int[7];
            foreach (var strip in strips.Where(s => s.Row >= monthLines))
                for (int i = strip.Day; i < strip.Day + strip.Days; i++) extras[i]++;
            for (int i = 0; i < 7; i++)
            {
                var day = weekStart.AddDays(i);
                var cell = new Border
                {
                    Background = IsWeekend(day) ? Weekend : Brushes.Transparent,
                    BorderBrush = Rule, BorderThickness = new(i == 0 ? 0 : 1, 1, 0, 0),
                    ClipToBounds = true
                };
                var outline = new Border
                {
                    BorderBrush = day == SelectedDay && day != today ? Blue : Brushes.Transparent,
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
                var entry = StripButton(strip.Item, weekStart.AddDays(strip.Day));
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
        bool compactMonth = monthWidth == MonthLayout.Compact;
        var content = new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Top, Height = DateHeight - 3,
            LastChildFill = false, Margin = new(compactMonth ? 2 : 6, 0, compactMonth ? 1 : 4, 0)
        };
        bool current = today == day, outside = month.Month != day.Month;
        bool full = day.Day == 1 && !current && monthWidth == MonthLayout.Wide && extra == 0;
        var label = Text(full ? $"{day:M月d日}" : day.Day.ToString(), compactMonth ? 14 : 15,
            current ? Brushes.White : IsWeekend(day) ? Muted : Ink, current ? FontWeights.SemiBold : FontWeights.Normal);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        if (outside && !current && !full) label.Opacity = .70;
        var date = Clickable(new Border
        {
            MinWidth = compactMonth ? 22 : 25, Height = compactMonth ? 22 : 25, CornerRadius = new CornerRadius(13),
            Background = current ? Red : Brushes.Transparent, Child = label
        }, day.ToString("D", Dates.Chinese) + MarkSuffix(day), () => ChangePeriod(Period.Day, day));
        date.ToolTip = ShortDate(day) + "  " + Dates.LunarDate(day) + MarkSuffix(day);
        DockPanel.SetDock(date, Dock.Right);
        content.Children.Add(date);
        var mark = DayMark(day);
        if (mark != null)
        {
            var badge = DayBadge(mark, compactMonth ? 9 : 10.5);
            badge.VerticalAlignment = VerticalAlignment.Top;
            badge.Margin = new(0, 1, 1, 0);
            DockPanel.SetDock(badge, Dock.Right);
            content.Children.Add(badge);
        }
        if (extra != 0)
        {
            var button = Clickable(Text($"+{extra}", compactMonth ? 10 : 11, Blue, FontWeights.SemiBold),
                $"另有 {extra} 项，查看{ShortDate(day)}", () => ChangePeriod(Period.Day, day));
            button.ToolTip = $"另有 {extra} 项";
            button.Margin = new Thickness(0, 0, 1, 0);
            DockPanel.SetDock(button, Dock.Right);
            content.Children.Add(button);
        }
        var parts = Dates.Parts(day);
        var lunar = Text(parts.Day == "初一" ? parts.Month : parts.Day, 11, IsWeekend(day) ? Muted : Ink);
        lunar.Opacity = outside ? .6 : .9;
        if (extra == 0 && mark == null || monthWidth == MonthLayout.Wide ||
            !compactMonth && (extra == 0 || mark == null))
            content.Children.Add(new Border
            {
                Child = lunar, VerticalAlignment = VerticalAlignment.Center,
                BorderThickness = new(0, 0, 0, parts.Day == "初一" ? 1 : 0), BorderBrush = Red
            });
        return content;
    }

    private Button StripButton(Appointment item, DateTime day)
    {
        string color = ColorOf(item);
        var row = new DockPanel();
        bool reminder = item.SourceId == CalendarVisibility.Scheduled;
        bool completed = reminder && completedReminders.Contains(item.Id);
        if (reminder) row.Children.Add(ReminderMark(item, color));
        if (item.AllDay)
        {
            if (item.Holiday != HolidayKind.None)
            {
                var star = Text("★", 10, Brushes.White);
                star.HorizontalAlignment = HorizontalAlignment.Center;
                row.Children.Add(new Border
                {
                    Background = Palette.Color(color), CornerRadius = new(7), Height = 13, Width = 13,
                    Child = star, Margin = new(0, 0, 4, 0)
                });
            }
            row.Children.Add(Text(item.Title, 12, completed ? Muted : TintedInk(color), FontWeights.Medium));
        }
        else
        {
            if (!reminder)
                row.Children.Add(new Border
                {
                    Background = Palette.Color(color), Width = 3, Height = 11, Margin = new(0, 0, 4, 0),
                    CornerRadius = new CornerRadius(2)
                });
            var at = Text(Start(item).Date < day ? "跨日" : $"{Start(item):HH:mm}", 11, Muted);
            if (monthWidth == MonthLayout.Compact && View == Period.Month) at.Visibility = Visibility.Collapsed;
            at.Margin = new Thickness(3, 0, 0, 0);
            DockPanel.SetDock(at, Dock.Right);
            row.Children.Add(at);
            row.Children.Add(Text(item.Title, 12, completed ? Muted : Ink));
        }
        var button = EventButton(item, row);
        button.Height = StripHeight - 2;
        button.Padding = new Thickness(4, 0, 4, 0);
        if (item.AllDay || reminder)
            button.Background = completed ? (Brush)Resources["MacHover"] : Palette.Alpha(color, dark ? (byte)68 : (byte)43);
        TrackSelection(button, item, row);
        return button;
    }

    private FrameworkElement ReminderMark(Appointment item, string color)
    {
        var fill = Palette.Color(color);
        var circle = new Border
        {
            Width = 13, Height = 13, CornerRadius = new(7), BorderBrush = fill, BorderThickness = new(1.5),
            Margin = new(0, 0, 4, 0), Padding = new(1.5),
            Child = completedReminders.Contains(item.Id) ? new Border { Background = fill, CornerRadius = new(5) } : null
        };
        if (accounts?.Reminders?.Item(item.Id) is not { Recurring: false } original ||
            accounts.ReminderUI is not { } actions || !actions.CanEdit(original)) return circle;
        string action = original.Completed ? "标记为未完成" : "标记为完成";
        var button = Clickable(circle, action + " · " + item.Title, () =>
        {
            if (!Display.Visible(CalendarVisibility.Scheduled) || !events.Any(e => ReferenceEquals(e, item)) ||
                accounts.Reminders.Item(item.Id) != original || !actions.CanEdit(original)) return;
            actions.Complete(original);
        });
        button.ToolTip = action;
        return button;
    }

    private Brush TintedInk(string hex)
    {
        var accent = ((SolidColorBrush)Palette.Color(hex)).Color;
        byte Channel(byte shade) => (byte)Math.Round(dark ? shade * .38 + 158 : shade * .53);
        return Palette.Color($"#{Channel(accent.R):X2}{Channel(accent.G):X2}{Channel(accent.B):X2}");
    }
}
