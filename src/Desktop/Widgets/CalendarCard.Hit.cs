using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace WindowsCalendar.Desktop.Widgets;

internal readonly record struct CalendarHit(DateTime Day, TimeOnly? Clock = null);

public sealed partial class CalendarCard
{
    private readonly DateTime shownMonth;
    private UniformGrid? monthCells;
    private StackPanel? rightSummary;
    private bool rightStartsToday;
    private readonly List<(FrameworkElement Heading, DateTime Day)> dayHeadings = [];
    private readonly List<(Canvas Canvas, DateTime Day, int Start, int End)> plots = [];

    // Translate the actual laid-out controls to the widget, including scroll offset,
    // month padding, the second column of today, and compressed future groups.
    internal CalendarHit Hit(Point point)
    {
        if (monthCells is { ActualWidth: > 0, ActualHeight: > 0 } cells)
        {
            var at = Root.TranslatePoint(point, cells);
            if (at.Y >= 0 && at.Y < cells.ActualHeight && at.X >= 0 && at.X < cells.ActualWidth)
            {
                int row = (int)(at.Y * cells.Rows / cells.ActualHeight);
                int col = (int)(at.X * 7 / cells.ActualWidth);
                return new(Dates.GridStart(shownMonth, mondayFirst).AddDays(row * 7 + col));
            }
            return new(now.Month == shownMonth.Month && now.Year == shownMonth.Year ? now.Date : shownMonth);
        }
        if (plots.Count > 0)
        {
            var slot = plots.MinBy(p =>
            {
                double x = Root.TranslatePoint(point, p.Canvas).X;
                return Math.Max(0, Math.Max(-x, x - p.Canvas.ActualWidth));
            });
            var position = Root.TranslatePoint(point, slot.Canvas);
            var step = Step(slot.Canvas, slot.Start, slot.End);
            if (position.Y < TickOffset || step <= 0 || position.Y > slot.Canvas.ActualHeight - 10) return new(slot.Day);
            int quarter = (int)Math.Floor((position.Y - TickOffset) / step * 4);
            return new(slot.Day, TimeOnly.MinValue.AddMinutes(Math.Clamp(slot.Start * 60 + quarter * 15, 0, 1425)));
        }
        var result = now.Date;
        if (rightSummary != null)
        {
            if (point.X < Root.ActualWidth / 2) return new(result);
            if (!rightStartsToday)
                result = dayHeadings.Count > 0 ? dayHeadings[0].Day.Date : now.Date.AddDays(1);
        }
        foreach (var (heading, day) in dayHeadings)
        {
            double top = heading.TranslatePoint(new Point(), Root).Y;
            if (top - heading.Margin.Top / 2 > point.Y) break;
            result = day.Date;
        }
        return new(result);
    }
}
