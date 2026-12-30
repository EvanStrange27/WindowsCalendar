namespace WindowsCalendar.Core;

public sealed partial class ChangeQueue
{
    // A refused creation has no remote baseline to merge. The provider must first
    // verify the original collection and either the exact member or its absence.
    public bool ResolveCreationConflict(SourceBinding source, Operation op, RemoteItem? verified)
    {
        var change = op.Change;
        if (source.Kind != SourceKind.ICloud || Source(source.Id) != source || change.Data.SourceId != source.Id ||
            op.State != DispatchState.Conflict || op.Attempts == 0 || Find(change.RequestId) != op ||
            change is not { ExpectedRevision: 0, Data.When: not null, Delete: false, MoveTo: null, WholeSeries: false } ||
            Item(change.ItemId) is not { Revision: 1, Value: { Link: null, Deleted: false } } row ||
            row.Value.Data != change.Data || drafts.ContainsKey(row.Id) ||
            Outstanding.Any(other => other.Change.ItemId == row.Id && other != op)) return false;

        var original = requests[change.RequestId];
        var aliases = entries.Values.Where(e => e.Value.Data.SourceId == source.Id &&
            e.Value.Link?.Base.UniqueId == op.CreationUid).ToArray();
        if (verified == null)
        {
            if (aliases.Length != 0) return false;
            var draft = new ItemChange(Guid.NewGuid(), row.Id, 0, change.Data) { RetryOf = change.RequestId };
            var failed = op with { State = DispatchState.Failed };
            store.Commit(new(Section.Operation, original.Id, original.Revision, failed),
                new(Section.Entry, row.Id, row.Revision, null), new(Section.Draft, row.Id, 0, draft));
            requests[change.RequestId] = new(original.Id, original.Revision + 1, failed);
            entries.Remove(row.Id);
            drafts[row.Id] = new(row.Id, 1, draft);
            return true;
        }

        if (verified.UniqueId != op.CreationUid || verified.Data != change.Data || !verified.CanEditHere ||
            string.IsNullOrEmpty(verified.Version) || string.IsNullOrEmpty(verified.Id) ||
            entries.Values.Any(e => e.Value.Data.SourceId == source.Id && e.Value.Link?.Base.Id == verified.Id &&
                e.Value.Link.Base.UniqueId != verified.UniqueId)) return false;
        // Older versions could already have imported the server's copy. Coalesce
        // only an untouched cache row, never someone else's draft or history.
        var same = aliases.Where(e => e.Value.Link!.Base.Id == verified.Id).ToArray();
        var next = row.Value.Confirmed(verified);
        if (same.Length != 0 && (same is not [var cached] || cached.Value != next || drafts.ContainsKey(cached.Id) ||
            requests.Values.Any(r => r.Value.Change.ItemId == cached.Id))) return false;
        var result = op with { State = DispatchState.Confirmed, ConfirmedRevision = row.Revision + 1 };
        var edits = new List<StoreEdit>
        {
            new(Section.Operation, original.Id, original.Revision, result), new(Section.Entry, row.Id, row.Revision, next)
        };
        foreach (var alias in same) edits.Add(new(Section.Entry, alias.Id, alias.Revision, null));
        store.Commit(edits.ToArray());
        foreach (var alias in same) entries.Remove(alias.Id);
        requests[change.RequestId] = new(original.Id, original.Revision + 1, result);
        entries[row.Id] = new(row.Id, row.Revision + 1, next);
        return true;
    }
}
