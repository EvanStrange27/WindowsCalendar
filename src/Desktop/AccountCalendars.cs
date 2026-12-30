using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed partial class AccountWorkspace
{
    private readonly Dictionary<string, SourceBinding> visible = [];
    private CalendarSelection? selection;
    private DateOnly from, until;
    private int unsupported;

    internal void TrackCalendarChanges(ICloudWindow cloud, SyncWarnings warnings)
    {
        if (!CanOpenCalendars || cloud.Applied == null) return;
        var changes = PendingCalendarChanges().ToArray();
        cloud.TrackReceipts(changes.Where(o => o.State == DispatchState.NeedsReview ||
            o is { Desktop: true, State: DispatchState.Queued, Attempts: >= 3 } ||
            o.State == DispatchState.Conflict &&
            Queue.Item(o.Change.ItemId)?.Value.Link?.Observed == null).Select(o => o.Change.RequestId));
        warnings.CalendarConflicts(changes.Where(o => EditorSession.CanReviewCalendar(Queue, o))
            .Select(o => o.Change.RequestId));
        if (restoredCreation)
        {
            restoredCreation = false;
            warnings.CreationRestored();
        }
    }

    internal IEnumerable<Operation> PendingCalendarChanges()
    {
        if (selection == null) yield break;
        var connected = visible.Values.Select(s => s.Id).ToHashSet();
        foreach (var op in Queue.Outstanding)
            if (op.Change.Data.When != null && connected.Contains(op.Change.Data.SourceId) &&
                (op.Change.MoveTo == null || connected.Contains(op.Change.MoveTo)))
                yield return op;
    }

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
            Permissions.Restore();
        }
        catch
        {
            DetachCalendars();
            throw;
        }
    }

    internal async Task VerifyPendingAsync(ICloudSession session, CalendarSelection selected,
        CalendarSnapshot snapshot, CancellationToken ct)
    {
        await VerifyCreationsAsync(session, selected, snapshot, ct);
        await VerifyFilesAsync(session, selected, snapshot, ct);
        foreach (var op in Queue.Outstanding.Where(o => o.State == DispatchState.NeedsReview &&
            o.Change.MoveTo != null && !o.Change.WholeSeries))
        {
            ct.ThrowIfCancellationRequested();
            var change = op.Change;
            if (Queue.Source(change.Data.SourceId) is not { Kind: SourceKind.ICloud } from ||
                Queue.Source(change.MoveTo!) is not { Kind: SourceKind.ICloud } to ||
                selected.Visible.SingleOrDefault(c => c.Id == from.Identity && c.Name == from.Name) is not { } origin ||
                selected.Visible.SingleOrDefault(c => c.Id == to.Identity && c.Name == to.Name) is not { } target ||
                !origin.CanMoveTo(target) || origin.AccessAccountId == null || origin.AccessAccountId != target.AccessAccountId ||
                Queue.Item(change.ItemId)?.Value.Link?.Base is not { UniqueId.Length: > 0 } prior ||
                snapshot.ForSync(from).Any(i => i.Id == prior.Id || i.UniqueId == prior.UniqueId) ||
                snapshot.ForSync(to).Where(i => i.UniqueId == prior.UniqueId).Take(2).ToArray() is not [var observed] ||
                observed.Id.Split('/')[^1] != prior.Id.Split('/')[^1] ||
                observed.Data != (change.Data with { SourceId = to.Id })) continue;

            var attempt = new DeliveryAttempt(from, op, prior, to);
            RemoteItem? verified;
            try { verified = await session.ReadRetainedMoveAsync(selected, attempt, ct); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException) && !App.IsStorageError(ex))
            {
                ct.ThrowIfCancellationRequested();
                continue; // Do not replay a MOVE or let an unavailable receipt block other calendars.
            }
            ct.ThrowIfCancellationRequested();
            if (verified == null || verified.Id != observed.Id || verified.Version != observed.Version ||
                verified.UniqueId != observed.UniqueId || verified.Data != observed.Data || !observed.Editable ||
                Queue.Source(from.Id) != from || Queue.Source(to.Id) != to || Queue.Find(change.RequestId) != op) continue;
            Queue.FinishMove(attempt, new(Delivery.Verified, observed));
        }
    }

    private bool restoredCreation;

    private async Task VerifyCreationsAsync(ICloudSession session, CalendarSelection selected,
        CalendarSnapshot snapshot, CancellationToken ct)
    {
        foreach (var op in Queue.Outstanding.Where(o => o is { State: DispatchState.Conflict,
            Change: { ExpectedRevision: 0, Data.When: not null } }))
        {
            ct.ThrowIfCancellationRequested();
            if (Queue.Source(op.Change.Data.SourceId) is not { Kind: SourceKind.ICloud } source ||
                selected.Visible.SingleOrDefault(c => c.Id == source.Identity && c.Name == source.Name &&
                    c.CanWrite) is not { } calendar) continue;
            var items = snapshot.ForSync(source);
            var found = items.FirstOrDefault(i => ICloudClient.MatchesCreation(op, i, calendar));
            if (found != null)
            {
                Queue.ResolveCreationConflict(source, op, found);
                continue;
            }
            // Never infer absence from the date range, a different occurrence,
            // the same UID at another path, or a failed network request.
            if (items.Any(i => i.UniqueId == op.CreationUid ||
                i.Id.Split('#')[0].EndsWith("/" + op.CreationUid + ".ics", StringComparison.Ordinal))) continue;
            try
            {
                if (!await session.CreationMissingAsync(selected, source, op, ct)) continue;
                ct.ThrowIfCancellationRequested();
                if (Queue.ResolveCreationConflict(source, op, null)) restoredCreation = true;
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException) && !App.IsStorageError(error))
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private void ImportCalendars(CalendarSelection fresh, CalendarSnapshot snapshot, DateOnly start, DateOnly end)
    {
        var now = DateTimeOffset.UtcNow;
        var incoming = fresh.Visible.Select(calendar => (calendar, source: visible[calendar.Id],
            items: snapshot.ForSync(visible[calendar.Id]))).ToArray();
        // Resolve a lost MOVE response only when both original calendars are included.
        foreach (var pending in Queue.Outstanding.Where(o => o.State == DispatchState.NeedsReview && o.Change.MoveTo != null))
        {
            var old = incoming.SingleOrDefault(set => set.source.Id == pending.Change.Data.SourceId);
            var next = incoming.SingleOrDefault(set => set.source.Id == pending.Change.MoveTo);
            if (old.source == null || next.source == null || !old.calendar.CanMoveTo(next.calendar) ||
                Queue.Item(pending.Change.ItemId)?.Value.Link?.Base is not { } prior ||
                old.items.Any(item => item.Id == prior.Id || item.UniqueId == prior.UniqueId)) continue;
            var verified = next.items.SingleOrDefault(item => ICloudClient.MatchesMove(next.calendar, pending, prior, item));
            if (verified == null) continue;
            var attempt = new DeliveryAttempt(old.source, pending, prior, next.source);
            if (pending.Change.WholeSeries)
            {
                if (snapshot.UnsupportedCount == 0) Queue.FinishSeries(attempt, new(Delivery.Verified, verified));
            }
            else Queue.FinishMove(attempt, new(Delivery.Verified, verified));
        }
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
            // A rule change can move the initiating slot out of the read window.
            // Require a matching master in the same resource before resolving a lost reply.
            foreach (var pending in Queue.Outstanding.Where(o => o.Change.Data.SourceId == source.Id &&
                o.State == DispatchState.NeedsReview && o.Change.WholeSeries && o.Change.MoveTo == null))
            {
                if (Queue.Item(pending.Change.ItemId)?.Value.Link?.Base is not { UniqueId: { } uid } prior) continue;
                var path = prior.Id.Split('#')[0];
                var match = items.FirstOrDefault(i => i.UniqueId == uid && i.Id.StartsWith(path + "#", StringComparison.Ordinal)
                    && i.SeriesMaster == pending.Change.Data && i.Version != prior.Version);
                if (match != null) Queue.FinishSeries(new(source, pending, prior),
                    new(Delivery.Verified, Series: new(path, uid, match.Version, pending.Change.Data)));
            }
            // Until a new resource with uploads has a verified receipt, its
            // optimistic row is its only local identity. Do not import it twice.
            var waiting = Queue.Outstanding.Where(o => o.Change.Data.SourceId == source.Id &&
                o.State == DispatchState.NeedsReview && o.Change.ExpectedRevision == 0 &&
                o.Change.Data.Files.Any(f => f.Kind == EventFileKind.Upload)).ToArray();
            Queue.Refresh(source, calendar.Id, waiting.Length == 0 ? items :
                items.Where(i => !waiting.Any(o => ICloudClient.IsCreationTarget(o, i, calendar))).ToArray(), now);
            // The connection picker and background reads do not go through
            // EditorSession.RefreshAsync. Reconcile ordinary edits here too.
            foreach (var pending in Queue.Outstanding.Where(o => o.State == DispatchState.NeedsReview &&
                o.Change.Data.SourceId == source.Id))
                Queue.ConfirmObserved(source, pending.Change.RequestId, now);
        }
        from = start;
        until = end;
        unsupported = snapshot.UnsupportedCount;
    }

    private void DisplayEvents()
    {
        if (selection == null) return;
        var selected = selection.Visible.ToDictionary(c => visible[c.Id].Id);
        var local = Queue.DesktopItems().Where(r => selected.ContainsKey(r.Value.Data.SourceId) && !r.Value.Deleted &&
            r.Value.Link?.Missing != true).Select(row =>
        {
            var item = row.Value.Data;
            var calendar = selected[item.SourceId];
            var when = item.When!;
            return new Appointment(row.Id.ToString("N"), item.Title, when.Start, when.End, item.SourceId,
                calendar.DisplayName, when.AllDay, calendar.DisplayColor, checked((int)row.Revision),
                item.Location, item.Notes, item.ReminderMinutes, when.Zone, item.UnresolvedReminder,
                row.Value.Link?.Base.Recurring == true,
                row.Value.Link?.Base.Recurring == true ? row.Value.Link.Base.UniqueId : null)
            {
                Options = item.Options, SeriesMaster = row.Value.Link?.Base.SeriesMaster,
                HasExceptions = row.Value.Link?.Base.HasExceptions == true
            };
        });
        book.DisplayCalendarSnapshot(local.OrderBy(e => e.Start), unsupported, from, until, StatusFor(visible.Values));
    }

    internal EditorSession CalendarEditor(ICloudSession client, CalendarSelection selected, Func<bool> enabled,
        Action refreshPanel, string? onlySource = null, string? destination = null)
    {
        var targets = visible.Values.Where(s => onlySource == null || s.Id == onlySource || s.Id == destination).ToArray();
        if (destination != null && (onlySource == null || targets.Length != 2)) throw new ChangeRejected("TARGET_REQUIRED");
        if (!ReferenceEquals(selection, selected) || targets.Length == 0 || !targets.All(Queue.IsCurrent))
            throw new ChangeRejected("TARGET_REQUIRED");
        if (onlySource != null && destination == null && client is ICloudAccounts group) client = group.ForCalendar(targets.Single().Identity);
        var scoped = onlySource == null ? selected : new CalendarSelection(
            selected.Visible.Where(c => visible[c.Id].Id == onlySource || visible[c.Id].Id == destination),
            selected.ConfirmedDefault is { } original && !selected.IsDefaultHidden && visible[original.Id].Id == onlySource
                ? original : null);
        var defaultId = scoped.ConfirmedDefault is { } calendar && !scoped.IsDefaultHidden
            ? visible[calendar.Id].Id : null;
        bool Active() => ReferenceEquals(selected, selection) && enabled();
        return new EditorSession(Queue, targets, defaultId, Active, () =>
        {
            if (!Active()) return;
            DisplayEvents();
            refreshPanel();
        }, (attempt, ct) => client.SaveAsync(scoped, attempt, ct), async ct =>
        {
            var available = client is ICloudAccounts accounts
                ? await accounts.DiscoverAsync(scoped, ct) : await client.DiscoverAsync(ct);
            var fresh = scoped.Rebind(available);
            if (fresh.Visible.Any(c => c.Name != visible[c.Id].Name || onlySource != null &&
                    scoped.Visible.Single(prior => prior.Id == c.Id).CanWrite != c.CanWrite))
                throw new ChangeRejected("TARGET_REQUIRED");
            var start = DateTime.Today.AddDays(-30);
            var end = DateTime.Today.AddDays(181);
            var snapshot = await client.ReadForSyncAsync(fresh, start, end, ct);
            ct.ThrowIfCancellationRequested();
            if (!Active()) throw new ChangeRejected("FORBIDDEN");
            await VerifyPendingAsync(client, fresh, snapshot, ct);
            ct.ThrowIfCancellationRequested();
            if (!Active()) throw new ChangeRejected("FORBIDDEN");
            int oldSkipped = unsupported;
            var previousFrom = from;
            var previousUntil = until;
            ImportCalendars(fresh, snapshot, DateOnly.FromDateTime(start), DateOnly.FromDateTime(end));
            if (fresh.Visible.Count < selected.Visible.Count)
            {
                unsupported = Math.Max(unsupported, oldSkipped);
                if (previousFrom > from) from = previousFrom;
                if (previousUntil < until) until = previousUntil;
            }
        })
        {
            LoadEventFile = (source, item, file, ct) => client.FileAsync(scoped, source, item, file, ct),
            MoveTargets = scoped.Visible.ToDictionary(c => visible[c.Id].Id,
                c => scoped.Visible.Where(c.CanMoveTo).Select(t => visible[t.Id].Id).ToArray()),
            Deletable = scoped.Visible.Where(c => c.CanDelete).Select(c => visible[c.Id].Id).ToArray(),
            WritableCalendars = scoped.Visible.Where(c => c.CanWrite).Select(c => visible[c.Id].Id).ToArray(),
            CalendarOwners = scoped.Visible.ToDictionary(c => visible[c.Id].Id, c => c.AccountLabel),
            CalendarColors = scoped.Visible.ToDictionary(c => visible[c.Id].Id, c => c.DisplayColor),
            DisplayNames = scoped.Visible.ToDictionary(c => visible[c.Id].Id, c => c.DisplayName)
        };
    }
}
