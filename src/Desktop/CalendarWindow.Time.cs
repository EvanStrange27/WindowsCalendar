using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow
{
    private const double Gutter = 54;
    private const double Hour = 56;
    private const double TimelineHeight = 24 * Hour;
    private ScrollViewer? timeline;
    private double? scrolledTo;
    private bool compactHeaders;
    private bool CompactHeaders => Page.ActualWidth < (View == Period.Week ? 600 : 530);

    // Round down, including a hit in the last pixel before midnight.
    internal static TimeOnly TimeAt(double y) => TimeOnly.MinValue.AddMinutes(Math.Clamp((int)(y * 4 / Hour), 0, 95) * 15);

    private void RenderTime(DateTime start, int days)
    {
        var body = new DockPanel();
        var board = new DockPanel();
        var headers = TimeHeaders(start, days);
        DockPanel.SetDock(headers, Dock.Top);
        body.Children.Add(headers);
        if (days == 1 && Page.ActualWidth >= InspectorThreshold)
        {
            var detail = DayInspector(start);
            DockPanel.SetDock(detail, Dock.Right);
            body.Children.Add(detail);
        }
        body.Children.Add(board);
        Page.Children.Add(body);

        var strips = Strips(events.Where(e => e.AllDay), start, days);
        int rows = strips.Count == 0 ? 1 : strips.Max(s => s.Row) + 1;
        var allDay = Table(days);
        allDay.Height = rows * StripHeight + 6;
        allDay.HorizontalAlignment = HorizontalAlignment.Left;
        var line = new Border { BorderThickness = new Thickness(0, 1, 0, 1), BorderBrush = Rule };
        var band = new DockPanel();
        var allDayLabel = Text("全天", 11.5, Muted);
        allDayLabel.Width = Gutter;
        allDayLabel.TextAlignment = TextAlignment.Center;
        band.Children.Add(allDayLabel);
        var allDayScroll = new ScrollViewer
        {
            Content = allDay, MaxHeight = StripHeight * 4 + 6,
            VerticalScrollBarVisibility = rows > 4 ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        band.Children.Add(allDayScroll);
        line.Child = band;
        DockPanel.SetDock(line, Dock.Top);
        board.Children.Add(line);
        var grid = Table(days);
        // The Windows scrollbar width varies with theme and display scaling.
        // Track the actual time columns so clicks and all-day events stay aligned.
        grid.SizeChanged += (_, e) =>
        {
            allDay.Width = e.NewSize.Width;
            if (days == 7) headers.Width = e.NewSize.Width;
        };
        grid.Height = TimelineHeight;
        grid.Margin = new Thickness(Gutter, 10, 0, 10);
        var panel = new Grid { Height = TimelineHeight + 20 };
        panel.Children.Add(grid);
        var marks = new Grid { IsHitTestVisible = false };
        for (int i = 0; i <= 24; i++)
        {
            var label = Text($"{i:00}:00", 11, Muted);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            var labelBox = new Border
            {
                Width = Gutter - 7, Height = 20, Child = label,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, i * Hour, 0, 0)
            };
            marks.Children.Add(labelBox);
        }
        panel.Children.Add(marks);

        var displayed = events.Where(e => !e.AllDay && Intersects(e, start, start.AddDays(days))).ToArray();
        for (int i = 0; i < days; i++)
        {
            var day = start.AddDays(i);
            var top = new Border
            {
                BorderThickness = new Thickness(1, 0, 0, 0), BorderBrush = Rule,
                Background = IsWeekend(day) ? Weekend : Brushes.Transparent
            };
            BindCreation(top, day, allDay: true);
            Place(allDay, top, i);
            var column = TimeColumn(day, displayed);
            Place(grid, column, i);
            if (day == today) ShowCurrentTime(column, marks);
        }

        foreach (var strip in strips)
        {
            var button = StripButton(strip.Item, start.AddDays(strip.Day));
            button.VerticalAlignment = VerticalAlignment.Top;
            button.Margin = new Thickness(3, 3 + strip.Row * StripHeight, 3, 0);
            Place(allDay, button, strip.Day, columns: strip.Days);
        }

        EnableDrag(allDay, start, days, 1, allDayScroll);
        timeline = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Content = panel
        };
        timeline.ScrollChanged += (sender, e) =>
        {
            // Initial layout can rebuild the grid before its first scroll request is applied.
            if (sender == timeline && e.VerticalChange != 0) scrolledTo = e.VerticalOffset;
        };
        EnableDrag(grid, start, days, viewport: timeline);
        board.Children.Add(timeline);
        int first = displayed.Where(e => Start(e) >= start).Select(e => Start(e).Hour).DefaultIfEmpty(8).Min();
        timeline.ScrollToVerticalOffset(scrolledTo ?? Math.Max(0, first - 2) * Hour);
    }

    private Grid TimeHeaders(DateTime start, int days)
    {
        var headers = Table(7);
        headers.Height = 54;
        headers.Margin = new Thickness(days == 7 ? Gutter : 4, 0, 0, 0);
        if (days == 7) headers.HorizontalAlignment = HorizontalAlignment.Left;
        var first = WeekStart(start);
        bool narrow = compactHeaders = CompactHeaders;
        for (int i = 0; i < 7; i++)
        {
            var day = first.AddDays(i);
            var title = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var rest = IsWeekend(day);
            var label = Text(day.Day.ToString(), narrow ? 13 : 15.5, day == today ? Brushes.White : rest ? Muted : Ink,
                day == today ? FontWeights.SemiBold : FontWeights.Normal);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            var ring = new Border
            {
                Child = label, Width = narrow ? 23 : 28, Height = narrow ? 23 : 28, CornerRadius = new CornerRadius(14),
                BorderBrush = day == SelectedDay && day != today ? Blue : Brushes.Transparent,
                BorderThickness = new Thickness(1), Background = day == today ? Red : Brushes.Transparent
            };
            if (DayMark(day) is { } mark)
            {
                var badge = DayBadge(mark, narrow ? 9 : 10.5);
                badge.VerticalAlignment = VerticalAlignment.Top;
                row.Children.Add(badge);
            }
            if (days == 7) selections[day] = ring;
            row.Children.Add(ring);
            row.Children.Add(Text(narrow ? DayNames[i].ToString() : Dates.Weekday(day), narrow ? 12 : 14.5, rest ? Muted : Ink));
            title.Children.Add(row);
            var parts = Dates.Parts(day);
            var lunar = Text(parts.Day == "初一" ? parts.Month : parts.Day, 11, rest ? Muted : Ink);
            lunar.HorizontalAlignment = HorizontalAlignment.Center;
            title.Children.Add(lunar);
            var button = Clickable(title, ShortDate(day) + MarkSuffix(day), () => ChangePeriod(Period.Day, day));
            button.ToolTip = ShortDate(day) + "  " + Dates.LunarDate(day) + MarkSuffix(day);
            BindCreation(button, day);
            Place(headers, button, i);
        }
        return headers;
    }

    private Grid TimeColumn(DateTime day, Appointment[] items)
    {
        var column = new Grid { Background = IsWeekend(day) ? Weekend : Brushes.Transparent, ClipToBounds = true };
        BindCreation(column, day, time: TimeAt);
        var lines = Table(1, 24);
        lines.IsHitTestVisible = false;
        for (int h = 0; h < 24; h++)
        {
            var hour = new Border
            {
                BorderBrush = Rule, BorderThickness = new Thickness(1, 1, 0, h == 23 ? 1 : 0),
                Child = new Border
                {
                    Background = Rule, Opacity = .38, Height = 1, VerticalAlignment = VerticalAlignment.Center
                }
            };
            Place(lines, hour, 0, h);
        }
        column.Children.Add(lines);
        var lanes = CalendarTimeline.Arrange(items, day, day.AddDays(1), Hour);
        foreach (var group in lanes.GroupBy(l => l.Columns))
        {
            var layer = Table(group.Key);
            layer.Margin = new Thickness(2, 0, 2, 0);
            foreach (var lane in group)
            {
                var item = lane.Item;
                string color = ColorOf(item);
                var ink = TintedInk(color);
                var card = new DockPanel
                {
                    Margin = new Thickness(5, 0, 3, 0), VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true
                };
                bool reminder = item.SourceId == CalendarVisibility.Scheduled;
                if (reminder) card.Children.Add(ReminderMark(item, color));
                var prefix = item.Recurring ? "↻ " : "";
                var subject = Text(prefix + item.Title, 12, reminder && completedReminders.Contains(item.Id) ? Muted : ink, FontWeights.SemiBold);
                subject.Height = 16;
                DockPanel.SetDock(subject, Dock.Top);
                card.Children.Add(subject);
                if (lane.Height >= 34)
                {
                    var at = Text(TimeLabel(item), 11.5, ink);
                    at.Height = 16;
                    DockPanel.SetDock(at, Dock.Top);
                    card.Children.Add(at);
                }
                if (lane.Height >= 50 && !string.IsNullOrWhiteSpace(item.Location))
                {
                    var place = Text(item.Location, 11.5, ink);
                    place.VerticalAlignment = VerticalAlignment.Top;
                    card.Children.Add(place);
                }
                var button = EventButton(item, card);
                button.VerticalContentAlignment = VerticalAlignment.Top;
                button.Padding = new Thickness(0, lane.Height >= 36 ? 2 : 0, 0, 0);
                button.Margin = new Thickness(0, lane.Top, 1, 0);
                button.Height = Math.Max(1, lane.Height - 1);
                button.VerticalAlignment = VerticalAlignment.Top;
                button.Background = Palette.Alpha(color, dark ? (byte)80 : (byte)49);
                button.BorderBrush = Palette.Color(color);
                button.BorderThickness = new Thickness(3, 0, 0, 0);
                button.ClipToBounds = true;
                TrackSelection(button, item, card);
                bool canResize = false;
                button.MouseEnter += (_, _) => canResize = button.ActualHeight >= 28 && CanDrag(item);
                button.MouseMove += (_, e) =>
                {
                    if (!dragging && e.LeftButton != MouseButtonState.Pressed)
                        button.Cursor = canResize && ResizeHit(item, day, button, e.GetPosition(button))
                            ? Cursors.SizeNS : Cursors.Hand;
                };
                Place(layer, button, lane.Column, columns: lane.Span);
            }
            column.Children.Add(layer);
        }
        return column;
    }

    internal static bool TickObscured(double hourPosition, double nowPosition) =>
        Math.Abs(hourPosition - nowPosition) < 21; // two 20-DIP line boxes plus a pixel of clearance

    private void ShowCurrentTime(Grid column, Grid labels)
    {
        var ticks = labels.Children.OfType<Border>().ToArray();
        var now = new Grid { IsHitTestVisible = false, Height = 8, VerticalAlignment = VerticalAlignment.Top };
        now.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center, Background = Red });
        now.Children.Add(new Border { Background = Red, Height = 7, Width = 7, CornerRadius = new(4), HorizontalAlignment = HorizontalAlignment.Left });
        column.Children.Add(now);
        var text = Text("", 11, Red, FontWeights.SemiBold);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var box = new Border
        {
            Height = 20, Width = Gutter - 2, Child = text,
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left
        };
        labels.Children.Add(box);
        updateNow = () =>
        {
            var instant = DateTime.Now;
            double position = instant.TimeOfDay.TotalHours * Hour;
            now.Margin = new Thickness(0, Math.Clamp(position - 4, 0, TimelineHeight - 8), 0, 0);
            box.Margin = new Thickness(0, position, 0, 0);
            foreach (var tick in ticks)
                tick.Visibility = TickObscured(tick.Margin.Top, position) ? Visibility.Hidden : Visibility.Visible;
            text.Text = instant.ToString("HH:mm");
        };
        updateNow();
    }
}
