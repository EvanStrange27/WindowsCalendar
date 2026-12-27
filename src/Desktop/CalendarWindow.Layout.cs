namespace WindowsCalendar.Desktop;

// Shared by the full calendar and the schedule in a single event's details.
// The caller chooses a local wall-clock window. An exclusive end at midnight
// must not create a phantom block on the following day.
internal static class CalendarTimeline
{
    internal readonly record struct Lane(Appointment Item, double Top, double Height,
        int Column, int Columns, int Span);

    internal static DateTime Start(Appointment e) => e.AllDay ? e.Start.Date : e.Start.LocalDateTime;
    internal static DateTime End(Appointment e) => e.AllDay ? e.End.Date : e.End.LocalDateTime;

    internal static bool Intersects(Appointment item, DateTime from, DateTime until)
    {
        var start = Start(item);
        var end = End(item);
        return start < until && (end <= start ? start >= from : end > from);
    }

    internal static IReadOnlyList<Lane> Arrange(IEnumerable<Appointment> events, DateTime from,
        DateTime until, double pixelsPerHour, double minimumHeight = 17)
    {
        if (until <= from || pixelsPerHour <= 0 || minimumHeight <= 0 ||
            !double.IsFinite(pixelsPerHour) || !double.IsFinite(minimumHeight)) return [];
        double height = (until - from).TotalHours * pixelsPerHour;
        minimumHeight = Math.Min(height, minimumHeight);
        var intervals = events.Where(e => !e.AllDay && Intersects(e, from, until)).Select(e =>
        {
            double top = Math.Clamp((Start(e) - from).TotalHours * pixelsPerHour, 0, height - minimumHeight);
            double bottom = Math.Min(height, Math.Max(top + minimumHeight, (End(e) - from).TotalHours * pixelsPerHour));
            return (Item: e, Top: top, Bottom: bottom);
        }).OrderBy(i => i.Top).ThenByDescending(i => i.Bottom).ThenBy(i => i.Item.Id, StringComparer.Ordinal);
        var blocks = new List<Lane>();
        var columns = new List<List<(double Start, double End)>>();
        int first = 0;
        double last = 0;

        // Disjoint clusters get their own column counts. A late event can use
        // adjacent free lanes after earlier simultaneous events have ended.
        void FinishCluster()
        {
            for (int i = first; i < blocks.Count; i++)
            {
                var block = blocks[i];
                int width = 1;
                while (block.Column + width < columns.Count &&
                    !Overlaps(columns[block.Column + width], block.Top, block.Top + block.Height)) width++;
                blocks[i] = block with { Columns = columns.Count, Span = width };
            }
            first = blocks.Count;
            columns.Clear();
        }

        foreach (var item in intervals)
        {
            if (item.Top >= last && columns.Count != 0) FinishCluster();
            int lane = columns.FindIndex(col => col[^1].End <= item.Top);
            if (lane == -1) { lane = columns.Count; columns.Add([]); }
            columns[lane].Add((item.Top, item.Bottom));
            blocks.Add(new(item.Item, item.Top, item.Bottom - item.Top, lane, 1, 1));
            last = Math.Max(last, item.Bottom);
        }
        FinishCluster();
        return blocks;
    }

    private static bool Overlaps(List<(double Start, double End)> sorted, double start, double end)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            int i = (lo + hi) / 2;
            if (sorted[i].End <= start) lo = i + 1;
            else hi = i;
        }
        return lo < sorted.Count && sorted[lo].Start < end;
    }

    // All-day strips and timed rows in the month view share the same lane
    // assignment. Long strips stay contiguous, even over a month boundary.
    internal readonly record struct Strip(Appointment Item, int Day, int Days, int Row);

    internal static List<Strip> Strips(IEnumerable<Appointment> events, DateTime from, int days)
    {
        if (days is < 1 or > 7) throw new ArgumentOutOfRangeException(nameof(days));
        var until = from.AddDays(days);
        var spans = new List<(Appointment Item, int First, int Last)>();
        foreach (var item in events.Where(e => Intersects(e, from, until)))
        {
            var start = Start(item);
            var end = End(item);
            int first = Math.Max(0, (start.Date - from).Days);
            int last = Math.Min(days - 1, ((end > start ? end.AddTicks(-1) : start).Date - from).Days);
            if (item.AllDay) spans.Add((item, first, last));
            else for (int d = first; d <= last; d++) spans.Add((item, d, d));
        }
        var rows = new int[days];
        var result = new List<Strip>();
        foreach (var stripe in spans.OrderByDescending(s => s.Item.AllDay).ThenBy(s => s.First)
            .ThenByDescending(s => s.Last).ThenBy(s => s.Item.Start).ThenBy(s => s.Item.Id, StringComparer.Ordinal))
        {
            int row = 0;
            for (int d = stripe.First; d <= stripe.Last; d++) row = Math.Max(row, rows[d]);
            for (int d = stripe.First; d <= stripe.Last; d++) rows[d] = row + 1;
            result.Add(new(stripe.Item, stripe.First, stripe.Last - stripe.First + 1, row));
        }
        return result;
    }
}
