using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow
{
    // Both rubber-band creation and rescheduling produce an editor preview.
    // No calendar, queue or draft is touched during a pointer gesture.
    private sealed record Gesture(Grid Host, Grid Overlay, DateTime Start, int Days, Point Point,
        DateTime Anchor, Appointment? Item, bool Resize, int DateRows, ScrollViewer? Viewport);

    private Gesture? gesture;
    private bool dragging;
    private DateTime? previewSlot;
    private readonly DispatcherTimer edgeScroll = new() { Interval = TimeSpan.FromMilliseconds(30) };

    internal static DateTime Slot(DateTime first, int days, Point point, double width, bool nearest)
    {
        int day = Math.Clamp((int)Math.Floor(days * point.X / Math.Max(width, 1)), 0, days - 1);
        int quarter = (int)Math.Floor(point.Y * 4 / Hour + (nearest ? .5 : 0));
        return first.Date.AddDays(day).AddMinutes(Math.Clamp(quarter, 0, nearest ? 96 : 95) * 15);
    }

    internal static DateTime DateAt(DateTime first, int days, int rows, Point point, Size size)
    {
        int day = Math.Clamp((int)Math.Floor(days * point.X / Math.Max(1, size.Width)), 0, days - 1);
        int week = Math.Clamp((int)Math.Floor(rows * point.Y / Math.Max(1, size.Height)), 0, rows - 1);
        return first.Date.AddDays(week * days + day);
    }

    internal static EditorRequest? RangeRequest(DateTime anchor, DateTime cursor, Appointment? item,
        bool resize, bool byDate = false)
    {
        var limit = MaxDay.AddDays(1);
        if (anchor < MinDay || cursor < MinDay || anchor >= limit || cursor > limit ||
            byDate && (resize || anchor != anchor.Date || cursor != cursor.Date || cursor == limit)) return null;
        var interval = TimeSpan.FromMinutes(15);
        if (item == null)
        {
            var from = anchor < cursor ? anchor : cursor;
            var until = anchor < cursor ? cursor : anchor;
            // Dragging through date cells includes both endpoints. The stored
            // all-day event, like an iCalendar interval, excludes its end date.
            if (byDate) until = until.AddDays(1);
            else if (until == from) until = from.Add(interval);
            if (until > limit) return null;
            return new(Day: from.Date, Clock: byDate ? null : TimeOnly.FromDateTime(from),
                NewEvent: true, AllDay: byDate, Duration: until - from);
        }
        DateTime start = Start(item), end = End(item);
        if (start < MinDay || end > limit || item.End < item.Start || end < start ||
            item.AllDay && (!byDate || start == end || item.Start.TimeOfDay != TimeSpan.Zero ||
                item.End.TimeOfDay != TimeSpan.Zero)) return null;
        if (resize)
        {
            if (cursor <= start) cursor = start.Add(interval);
            if (cursor == end) return null;
            end = cursor;
        }
        else
        {
            // Shift from the actual day/time grabbed, including a middle day
            // of a multi-day event or its continuation on a later week row.
            var shift = cursor - anchor;
            if (shift == TimeSpan.Zero || shift < MinDay - start || shift > limit - end) return null;
            start += shift;
            end += shift;
        }
        if (start >= limit || end > limit) return null;
        return new(Id: item.Id, Day: start.Date, Clock: item.AllDay ? null : TimeOnly.FromDateTime(start),
            AllDay: item.AllDay, Duration: end - start, Revision: item.Revision);
    }

    private bool CanDrag(Appointment item)
    {
        if (!Active || item.SourceId == CalendarVisibility.Scheduled || item.SourceId.StartsWith("ics:", StringComparison.Ordinal)) return false;
        return book.Demo ? !item.Recurring : accounts?.CanOpenCalendars == true && accounts.CalendarActions(item.Id).Edit;
    }

    internal void PreviewRange(DateTime anchor, DateTime cursor, Appointment? item, bool resize, bool byDate = false)
    {
        if (!Active || item != null && (!book.Events.Contains(item) || !Display.Visible(item.SourceId) || !CanDrag(item))) return;
        if (RangeRequest(anchor, cursor, item, resize, byDate) is { } request) edit(request);
    }

    private static bool ResizeHit(Appointment item, DateTime day, Button button, Point point) =>
        End(item) <= day.AddDays(1) && button.ActualHeight >= 28 && point.Y > button.ActualHeight - 5;

    // Round a move's distance only once. Snapping both ends separately can
    // change the time by 15 minutes on an almost horizontal drag to another day.
    internal static DateTime ShiftTarget(DateTime first, int days, Point origin, Point point, double width)
    {
        var anchor = Slot(first, days, origin, width, false);
        var date = Slot(first, days, point, width, false).Date;
        int quarters = (int)Math.Round((point.Y - origin.Y) * 4 / Hour, MidpointRounding.AwayFromZero);
        return date.Add(anchor.TimeOfDay).AddMinutes(Math.Clamp(quarters, -96, 96) * 15);
    }

    private static DateTime DragTarget(Gesture current, Point point) =>
        current.DateRows > 0 ? DateAt(current.Start, current.Days, current.DateRows, point, current.Host.RenderSize)
        : current.Item == null || current.Resize
            ? Slot(current.Start, current.Days, point, current.Host.ActualWidth, true)
            : ShiftTarget(current.Start, current.Days, current.Point, point, current.Host.ActualWidth);

    private void EnableDrag(Grid grid, DateTime start, int days, int dateRows = 0, ScrollViewer? viewport = null)
    {
        bool byDate = dateRows > 0;
        var overlay = Table(days, Math.Max(1, dateRows));
        overlay.IsHitTestVisible = false;
        overlay.ClipToBounds = true;
        Grid.SetRowSpan(overlay, Math.Max(1, dateRows));
        Place(grid, overlay, 0, columns: grid.ColumnDefinitions.Count);
        grid.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!Active || e.ClickCount != 1) return;
            if (gesture != null) StopDrag();
            var point = e.GetPosition(grid);
            var button = ButtonAt(e.OriginalSource);
            var item = button?.Tag as Appointment;
            // Preserve buttons such as a date number and the month overflow link.
            if (button != null && (item == null || !CanDrag(item))) return;
            if (item == null)
            {
                Page.Focus();
                if (!grid.CaptureMouse()) return;
                e.Handled = true;
            }
            var anchor = byDate ? DateAt(start, days, dateRows, point, grid.RenderSize)
                : Slot(start, days, point, grid.ActualWidth, false);
            bool resize = !byDate && item != null && button != null && ResizeHit(item, anchor.Date, button, e.GetPosition(button));
            gesture = new(grid, overlay, start, days, point, anchor, item, resize, dateRows, viewport);
        };
        grid.PreviewMouseMove += (_, e) =>
        {
            if (gesture is not { } current || current.Host != grid) return;
            if (!Active || e.LeftButton != MouseButtonState.Pressed) { StopDrag(); return; }
            var point = e.GetPosition(grid);
            if (!dragging)
            {
                if (Math.Abs(current.Point.X - point.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(current.Point.Y - point.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                if (!grid.IsMouseCaptured && !grid.CaptureMouse()) { StopDrag(); return; }
                dragging = true;
                grid.Cursor = current.Item == null ? Cursors.Cross : current.Resize ? Cursors.SizeNS : Cursors.SizeAll;
                if (viewport is { ScrollableHeight: > 0 }) edgeScroll.Start();
            }
            e.Handled = true;
            PaintDrag(current, point);
        };
        grid.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (gesture is not { } current || current.Host != grid) return;
            var pos = e.GetPosition(grid);
            if (!dragging)
            {
                StopDrag(allowClick: true);
                if (current.Item == null && Active) SelectDate(current.Anchor.Date);
                return;
            }
            e.Handled = true;
            var cursor = DragTarget(current, pos);
            StopDrag();
            if (pos.X < 0 || pos.X >= grid.ActualWidth || pos.Y < 0 || pos.Y >= grid.ActualHeight) return;
            if (viewport != null)
            {
                var local = e.GetPosition(viewport);
                if (local.Y < 0 || local.Y >= viewport.ActualHeight) return;
            }
            PreviewRange(current.Anchor, cursor, current.Item, current.Resize, byDate);
        };
        grid.LostMouseCapture += (_, e) =>
        {
            if (e.OriginalSource == grid && gesture?.Host == grid) StopDrag();
        };
    }

    private void AutoScroll(object? sender, EventArgs e)
    {
        if (!dragging || gesture?.Viewport is not { } view || !Active || Mouse.LeftButton != MouseButtonState.Pressed)
        {
            StopDrag();
            return;
        }
        double y = Mouse.GetPosition(view).Y;
        double delta = y < 24 ? -Math.Clamp((24 - y) * .5, 1, 16) :
            y > view.ActualHeight - 24 ? Math.Clamp((y - view.ActualHeight + 24) * .5, 1, 16) : 0;
        if (delta == 0) return;
        view.ScrollToVerticalOffset(view.VerticalOffset + delta);
        PaintDrag(gesture, Mouse.GetPosition(gesture.Host));
    }

    private void StopDrag(bool allowClick = false)
    {
        var active = gesture;
        gesture = null;
        dragging = false;
        previewSlot = null;
        edgeScroll.Stop();
        if (active == null) return;
        active.Overlay.Children.Clear();
        active.Host.ClearValue(CursorProperty);
        if (active.Host.IsMouseCaptured) active.Host.ReleaseMouseCapture();
        else if (!allowClick && Mouse.Captured is Button button && ReferenceEquals(button.Tag, active.Item) &&
            active.Host.IsAncestorOf(button)) button.ReleaseMouseCapture();
    }

    private void PaintDrag(Gesture current, Point point)
    {
        if (point.X < 0 || point.X >= current.Host.ActualWidth || point.Y < 0 || point.Y >= current.Host.ActualHeight)
        {
            current.Overlay.Children.Clear();
            previewSlot = null;
            return;
        }
        var target = DragTarget(current, point);
        if (target == previewSlot) return;
        previewSlot = target;
        current.Overlay.Children.Clear();
        var request = RangeRequest(current.Anchor, target, current.Item, current.Resize, current.DateRows > 0);
        if (request is not { Day: { } day, Duration: { } duration }) return;
        var start = day.Add(request.Clock?.ToTimeSpan() ?? TimeSpan.Zero);
        var end = start.Add(duration);
        string color = current.Item == null ? "#007AFF" : ColorOf(current.Item);
        if (current.DateRows > 0)
        {
            PaintDates(current, start, end, color);
            return;
        }
        string caption = start.Date == end.Date ? $"{start:HH:mm}–{end:HH:mm}" :
            $"{start:M/d HH:mm} – {end:M/d HH:mm}";
        for (int i = 0; i < current.Days; i++)
        {
            var date = current.Start.AddDays(i);
            if (start >= date.AddDays(1) || (duration == TimeSpan.Zero ? start < date : end <= date)) continue;
            double top = Math.Clamp((start - date).TotalHours * Hour, 0, TimelineHeight - 20);
            double bottom = Math.Min(TimelineHeight, Math.Max(top + 20, (end - date).TotalHours * Hour));
            var marker = new Border
            {
                VerticalAlignment = VerticalAlignment.Top, Height = bottom - top,
                Background = Palette.Alpha(color, 210), BorderBrush = Palette.Color(color),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                Margin = new Thickness(2, top, 2, 0), Padding = new Thickness(4, 0, 3, 0)
            };
            var label = Text(caption, 12, Brushes.White, FontWeights.SemiBold);
            label.VerticalAlignment = VerticalAlignment.Top;
            marker.Child = label;
            Place(current.Overlay, marker, i);
        }
    }

    internal static IEnumerable<(int Row, int Column, int Count)> DateSegments(DateTime first,
        int days, int rows, DateTime start, DateTime last)
    {
        for (int row = 0; row < rows; row++)
        {
            var current = first.AddDays(row * days);
            int left = Math.Max(0, (start - current).Days);
            int right = Math.Min(days - 1, (last - current).Days);
            if (left <= right) yield return (row, left, right - left + 1);
        }
    }

    private void PaintDates(Gesture current, DateTime start, DateTime end, string color)
    {
        var last = end > start ? end.AddTicks(-1).Date : start.Date;
        string caption = current.Item?.Title ?? (last == start.Date ? $"{start:M月d日} 全天" : $"{start:M月d日} – {last:M月d日}");
        foreach (var (row, column, count) in DateSegments(current.Start, current.Days, current.DateRows, start.Date, last))
        {
            var label = Text(caption, 11.5, TintedInk(color), FontWeights.SemiBold);
            label.Margin = new Thickness(4, 0, 4, 0);
            var bar = new Border
            {
                Child = label, CornerRadius = new(4), Background = (Brush)Resources["MacMain"],
                Height = StripHeight, Margin = new Thickness(2, 0, 2, 0)
            };
            var marker = new Border
            {
                BorderThickness = new(1.5), BorderBrush = Palette.Color(color), Background = Palette.Alpha(color, 55),
                CornerRadius = new(5), Child = bar, ClipToBounds = true
            };
            Place(current.Overlay, marker, column, row, count);
        }
    }
}
