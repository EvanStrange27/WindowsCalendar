using WindowsCalendar.ICloud;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

// Demo storage and the automation queue own one local row per series. Expand
// only for display, never re-expand actual server occurrences or subscriptions.
internal static class DemoSeries
{
    internal static IReadOnlyList<Appointment> DisplayEvents(this CalendarBook book, DateTime focus)
    {
        if (!book.Demo || !book.Events.Any(e => e.Options?.Repeat != null)) return book.Events;
        var year = Math.Clamp(focus.Year, 2, 9998);
        var from = new DateTime(year, 1, 1).AddDays(-42);
        var until = new DateTime(year + 1, 1, 1).AddDays(42);
        return book.Events.SelectMany(e => Instances(e, from, until)).OrderBy(e => e.Start).ToArray();
    }

    private static IEnumerable<Appointment> Instances(Appointment item, DateTime from, DateTime until)
    {
        if (item.Recurring || item.Options?.Repeat is not { } rule)
        {
            yield return item;
            yield break;
        }

        var master = item with { Recurring = true, SeriesId = item.Id };
        yield return master;
        var zone = TimeZoneInfo.Local;
        if (!item.AllDay && item.Zone != null && !TimeZoneInfo.TryFindSystemTimeZoneById(item.Zone, out zone)) yield break;
        var start = item.Start.DateTime;
        var duration = item.AllDay ? item.End.Date - item.Start.Date : item.End - item.Start;
        if (duration < TimeSpan.Zero || start >= until) yield break;
        var first = from.Ticks > duration.Ticks ? from - duration : DateTime.MinValue;
        var days = RecurrenceRule.Generate(rule, start, first, until, item.AllDay, zone, 10000);
        if (days == null) yield break;
        foreach (var day in days)
        {
            if (day == start || DateTime.MaxValue - day < duration) continue;
            var begin = new DateTimeOffset(day, zone.GetUtcOffset(day));
            DateTimeOffset end;
            if (item.AllDay)
            {
                var last = day.Add(duration);
                end = new DateTimeOffset(last, zone.GetUtcOffset(last));
            }
            else
            {
                if (DateTimeOffset.MaxValue - begin < duration) continue;
                end = TimeZoneInfo.ConvertTime(begin.Add(duration), zone);
            }
            yield return master with { Start = begin, End = end };
        }
    }

    internal static Appointment? Resolve(IReadOnlyList<Appointment> events, EditorRequest request) =>
        events.FirstOrDefault(e => e.Id == request.Id && (request.Occurrence == null ||
            !e.Recurring || Start(e) == request.Occurrence));
}
