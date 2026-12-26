using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed partial class AccountWorkspace
{
    private readonly Dictionary<string, SourceBinding> visible = [];
    private CalendarSelection? selection;
    private DateOnly from, until;
    private int unsupported;

    internal void DetachCalendars()
    {
        Access.Revoke(SourceKind.ICloud);
        ClearCalendars();
    }

    private void ClearCalendars()
    {
        foreach (var source in visible.Values) Queue.Suspend(source);
        visible.Clear();
        selection = null;
        book.ClearCalendarSnapshot();
    }

    internal void ReadCalendars(CalendarSelection selected, CalendarSnapshot snapshot, DateOnly start, DateOnly end)
    {
        ClearCalendars();
        try
        {
            if (start >= end || selected.Visible.Count == 0) throw new ChangeRejected("TARGET_REQUIRED");
            foreach (var calendar in selected.Visible)
                visible.Add(calendar.Id, Queue.Bind(SourceKind.ICloud, calendar.Id, calendar.Name));
            ImportCalendars(selected, snapshot, start, end);
            selection = selected;
            DisplayEvents();
            Access.Reconcile();
        }
        catch
        {
            DetachCalendars();
            throw;
        }
    }

    private void ImportCalendars(CalendarSelection fresh, CalendarSnapshot snapshot, DateOnly start, DateOnly end)
    {
        var now = DateTimeOffset.UtcNow;
        var incoming = fresh.Visible.Select(calendar => (calendar, source: visible[calendar.Id],
            items: snapshot.ForSync(visible[calendar.Id]))).ToArray();
        foreach (var (calendar, source, items) in incoming)
        {
            // A recovered creation must match the journaled path, UID and fields, never just the title.
            foreach (var pending in Queue.Outstanding.Where(o => o.Change.Data.SourceId == source.Id &&
                o.State == DispatchState.NeedsReview && o.Change.ExpectedRevision == 0))
            {
                var found = items.SingleOrDefault(item => ICloudClient.MatchesCreation(pending, item, calendar));
                if (found != null)
                    Queue.FinishDelivery(new(source, pending, null), new(Delivery.Verified, found), now);
            }
            Queue.Refresh(source, calendar.Id, items, now);
        }
        from = start;
        until = end;
        unsupported = snapshot.UnsupportedCount;
    }

    private void DisplayEvents()
    {
        if (selection == null) return;
        var selected = selection.Visible.ToDictionary(c => visible[c.Id].Id);
        var local = Queue.Items.Where(r => selected.ContainsKey(r.Value.Data.SourceId) && !r.Value.Deleted &&
            r.Value.Link?.Missing != true).Select(row =>
        {
            var item = row.Value.Data;
            var calendar = selected[item.SourceId];
            var when = item.When!;
            return new Appointment(row.Id.ToString("N"), item.Title, when.Start, when.End, item.SourceId,
                calendar.Name, when.AllDay, calendar.DisplayColor, checked((int)row.Revision),
                item.Location, item.Notes, item.ReminderMinutes, when.Zone);
        });
        book.DisplayCalendarSnapshot(local.OrderBy(e => e.Start), unsupported, from, until);
    }

    internal EditorSession CalendarEditor(ICloudClient client, CalendarSelection selected, Func<bool> enabled,
        Action refreshPanel)
    {
        if (!ReferenceEquals(selection, selected) || visible.Count == 0 || !visible.Values.All(Queue.IsCurrent))
            throw new ChangeRejected("TARGET_REQUIRED");
        var defaultId = selected.ConfirmedDefault is { } calendar && !selected.IsDefaultHidden
            ? visible[calendar.Id].Id : null;
        bool Active() => ReferenceEquals(selected, selection) && enabled();
        return new EditorSession(Queue, visible.Values, defaultId, Active, () =>
        {
            if (!Active()) return;
            DisplayEvents();
            refreshPanel();
        }, (attempt, ct) => client.SaveAsync(selected, attempt, ct), async ct =>
        {
            var fresh = selected.Rebind(await client.DiscoverAsync(ct));
            if (fresh.Visible.Any(c => c.Name != visible[c.Id].Name))
                throw new ChangeRejected("TARGET_REQUIRED");
            var start = DateTime.Today.AddDays(-30);
            var end = DateTime.Today.AddDays(181);
            var snapshot = await client.ReadForSyncAsync(fresh, start, end, ct);
            ct.ThrowIfCancellationRequested();
            if (!Active()) throw new ChangeRejected("FORBIDDEN");
            ImportCalendars(fresh, snapshot, DateOnly.FromDateTime(start), DateOnly.FromDateTime(end));
        });
    }
}
