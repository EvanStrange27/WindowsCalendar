namespace WindowsCalendar.Core;

public sealed partial class ChangeQueue
{
    public bool SeriesPending(Guid itemId)
    {
        if (Item(itemId)?.Value.Link?.Base is not { Recurring: true, UniqueId: { } key } member) return false;
        return Outstanding.Any(op => op.Change.WholeSeries && op.Change.Data.SourceId == member.Data.SourceId &&
            Item(op.Change.ItemId)?.Value.Link?.Base.UniqueId == key);
    }

    public void CancelDesktopDelete(Guid requestId)
    {
        if (Find(requestId) is not { Desktop: true, State: DispatchState.Queued, Change.Delete: true, Attempts: 0 } op)
            throw new ChangeRejected("CONFLICT");
        Update(op with { State = DispatchState.Cancelled });
    }

    // A queued move, delete or series operation has already passed the checks
    // in BeginMove, BeginDeletion or BeginSeries. Revalidate the same immutable
    // original after leaving the UI and before changing the sent marker.
    public DeliveryAttempt? BeginDesktop(SourceBinding from, SourceBinding? to, Guid requestId, DateTimeOffset now)
    {
        if (Find(requestId) is not { Desktop: true, State: DispatchState.Queued } op || op.NotBefore > now ||
            !IsCurrent(from) || from.Id != op.Change.Data.SourceId || to?.Id != op.Change.MoveTo ||
            to != null && (!IsCurrent(to) || from.Kind != to.Kind)) return null;
        var edit = op.Change;
        if (to == null && !edit.Delete && !edit.WholeSeries) return BeginDelivery(from, requestId, now);
        if (Outstanding.Any(o => o.State == DispatchState.Sending &&
            (o.Change.Data.SourceId == from.Id || o.Change.MoveTo == from.Id || to != null &&
                (o.Change.Data.SourceId == to.Id || o.Change.MoveTo == to.Id)))) return null;
        if (!edit.StrictVersion || Item(edit.ItemId) is not { Value.Deleted: false, Value.Link:
                { Missing: false, Observed: null, Base: { CanEditHere: true } original } } row ||
            row.Revision != edit.ExpectedRevision || row.Value.Data != original.Data ||
            (edit.WholeSeries ? original.SeriesMaster ?? original.Data : original.Data) != edit.Baseline ||
            edit.Delete && (to != null || drafts.ContainsKey(edit.ItemId)) ||
            edit.WholeSeries && entries.Values.Any(s => s.Value.Data.SourceId == from.Id &&
                s.Value.Link?.Base.UniqueId == original.UniqueId && (drafts.ContainsKey(s.Id) ||
                    Outstanding.Any(o => o != op && o.Change.ItemId == s.Id))))
        {
            Update(op with { State = DispatchState.Conflict });
            return null;
        }
        var active = Update(op with { State = DispatchState.Sending, Attempts = op.Attempts + 1 });
        return new(from, active, original, to);
    }

    // These projections are for presentation only. They never replace provider
    // IDs, verified revisions, or the original document used for conditional I/O.
    public IEnumerable<Stored<LocalItem>> DesktopItems()
    {
        var pending = Outstanding.Where(o => o.Desktop && o.State is DispatchState.Queued or DispatchState.Sending &&
            (o.Change.Delete || o.Change.MoveTo != null || o.Change.WholeSeries)).Select(o => o.Change).ToArray();
        if (pending.Length == 0) return Items;
        var rows = entries.ToDictionary();
        foreach (var edit in pending)
        {
            if (!rows.TryGetValue(edit.ItemId, out var row)) continue;
            if (edit.Delete) { rows.Remove(edit.ItemId); continue; }
            if (!edit.WholeSeries)
            {
                var data = drafts.GetValueOrDefault(row.Id)?.Value.Data ?? edit.Data;
                rows[row.Id] = row with { Value = row.Value with { Data = data with { SourceId = edit.MoveTo! } } };
                continue;
            }
            var key = row.Value.Link?.Base.UniqueId;
            if (key == null) continue;
            foreach (var member in entries.Values.Where(r => r.Value.Data.SourceId == edit.Data.SourceId &&
                r.Value.Link?.Base.UniqueId == key))
            {
                var data = member.Value.Data;
                if (edit.MoveTo != null) data = data with { SourceId = edit.MoveTo };
                else if (edit.Baseline?.When is { } master && data.When is { } slot && edit.Data.When is { } next)
                {
                    // Keep the occurrence's calendar day, including exceptions.
                    try
                    {
                        var span = next with { Start = slot.Start + (next.Start - master.Start),
                            End = slot.End + (next.End - master.End) };
                        data = edit.Data with { When = span, Title = data.Title == edit.Baseline.Title ? edit.Data.Title : data.Title };
                    }
                    catch (ArgumentOutOfRangeException) { continue; }
                }
                rows[member.Id] = member with { Value = member.Value with { Data = data } };
            }
        }
        return rows.Values;
    }
}
