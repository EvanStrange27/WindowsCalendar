namespace WindowsCalendar.Core;

public sealed class ChangeRejected(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// All-day boundaries represent local dates. A timed span carries the original named zone.
public sealed record EventSpan(DateTimeOffset Start, DateTimeOffset End, string Zone, bool AllDay = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPoint => !AllDay && Start == End;

    public static bool Intersects(DateTimeOffset start, DateTimeOffset end, DateTimeOffset from, DateTimeOffset until) =>
        start < until && (start == end ? start >= from : end > from);
}

// The first timed alarm keeps the original single-alarm projection used by v1 intact.
// Additional display alarms are stored by value so that immutable draft comparisons work.
public sealed record CalendarOptions(string? Url = null, int? TravelMinutes = null, string? Repeat = null,
    int? First = null, int? Second = null, int? Third = null, EventFiles? Attachments = null)
{
    public CalendarOptions? Compact() => this == new CalendarOptions() ? null : this;
}

public sealed record ItemData(string SourceId, string Title, string? Notes = null,
    DateOnly? DueDate = null, bool Completed = false, DateTimeOffset? RemindAt = null,
    EventSpan? When = null, string? Location = null, int? ReminderMinutes = null, bool UnresolvedReminder = false,
    TaskPriority? Priority = null, CalendarOptions? Options = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<EventFile> Files => Options?.Attachments?.Items ?? [];

    public ItemData WithFiles(IEnumerable<EventFile> files) =>
        this with { Options = ((Options ?? new()) with { Attachments = EventFiles.From(files) }).Compact() };

    public int[] Alarms() => new[] { ReminderMinutes ?? Options?.First, Options?.Second, Options?.Third }
        .OfType<int>().ToArray();

    public ItemData WithAlarms(params int[] minutes)
    {
        if (minutes.Length > 3) throw new ChangeRejected("INVALID_INPUT");
        bool single = minutes.Length == 1 && When?.AllDay == false;
        var options = (Options ?? new()) with
        {
            First = single || minutes.Length == 0 ? null : minutes[0],
            Second = minutes.Length < 2 ? null : minutes[1],
            Third = minutes.Length < 3 ? null : minutes[2]
        };
        return this with { ReminderMinutes = single ? minutes[0] : null,
            UnresolvedReminder = !single && minutes.Length != 0, Options = options.Compact() };
    }

    // Outlook stores a date and a separate, zone-less local clock. Validate before preview
    // and again at delivery, including after a local time zone change.
    public void ValidateOutlook()
    {
        Validate();
        if (When != null || Notes != null || UnresolvedReminder || Title.Length > 255 ||
            DueDate is { Year: < 1601 or > 4500 }) throw new ChangeRejected("INVALID_INPUT");
        if (RemindAt is not { } instant) return;
        var wall = DateTime.SpecifyKind(instant.LocalDateTime, DateTimeKind.Unspecified);
        if (wall.Year is < 1601 or > 4500 || wall.Ticks % TimeSpan.TicksPerSecond != 0 ||
            TimeZoneInfo.Local.IsInvalidTime(wall) || TimeZoneInfo.Local.IsAmbiguousTime(wall))
            throw new ChangeRejected("INVALID_INPUT");
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(SourceId) || string.IsNullOrWhiteSpace(Title) || Title.Length > 256 ||
            Title.Any(char.IsControl) || Notes?.Length > 4096 || Location?.Length > 256 ||
            Location?.Any(char.IsControl) == true || ReminderMinutes is < 0 or > 40320 ||
            Priority != null && (!Enum.IsDefined(Priority.Value) || When != null) ||
            UnresolvedReminder && (ReminderMinutes.HasValue || RemindAt.HasValue))
            throw new ChangeRejected("INVALID_INPUT");
        if (When is null)
        {
            if (Location != null || ReminderMinutes != null || Options != null) throw new ChangeRejected("INVALID_INPUT");
            return;
        }
        Options?.Attachments?.Validate();
        if (Options is { } options &&
            (options.TravelMinutes is < 1 or > 10080 || options.Repeat is { } rule &&
                (rule.Length > 2048 || rule.Any(char.IsControl)) ||
            options.Url is { } url && (url.Length > 2048 || url.Any(char.IsControl) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https") ||
                link.UserInfo.Length != 0) ||
            Alarms().Any(a => a is < 0 or > 40320) ||
            options.First != null && (!UnresolvedReminder || options.Second == null && !When.AllDay) ||
            options.First == null && options.Second != null || options.Second == null && options.Third != null))
            throw new ChangeRejected("INVALID_INPUT");
        if (Completed || DueDate.HasValue || RemindAt.HasValue || When.End < When.Start ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(When.Zone, out var zone))
            throw new ChangeRejected("INVALID_INPUT");
        if (When.AllDay)
        {
            if (When.Start.TimeOfDay != TimeSpan.Zero || When.End.TimeOfDay != TimeSpan.Zero ||
                When.Start.Date >= When.End.Date) throw new ChangeRejected("INVALID_INPUT");
        }
        else if (zone.GetUtcOffset(When.Start) != When.Start.Offset || zone.GetUtcOffset(When.End) != When.End.Offset)
            throw new ChangeRejected("INVALID_INPUT");
    }
}

public sealed record ItemChange(Guid RequestId, Guid ItemId, long ExpectedRevision, ItemData Data,
    bool Delete = false, ItemData? Baseline = null, bool StrictVersion = false, string? MoveTo = null, bool WholeSeries = false)
{
    public Guid? RetryOf { get; init; }
}
public sealed record EditReview(ItemChange Draft, long LatestRevision, ItemMerge Comparison);
public sealed record LocalItem(ItemData Data, bool Deleted, RemoteLink? Link = null, DateTime? CreatedAt = null)
{
    // Local observation, separate from writable fields and the remote conflict baseline.
    public DateTimeOffset? CompletedAt { get; init; }

    internal LocalItem Confirmed(RemoteItem item) => this with
    {
        Data = item.Data, Link = new RemoteLink(item),
        CompletedAt = item.Data.Completed && CompletedAt is { } at &&
            item.CompletedDate == DateOnly.FromDateTime(at.LocalDateTime) ? at : null
    };
}
public enum DispatchState { Queued, Sending, NeedsReview, Confirmed, Conflict, Cancelled, LocalOnly, Failed }
public enum Delivery { Verified, NotSent, Uncertain, Conflict }
public sealed record Operation(Guid Id, ItemChange Change, DispatchState State,
    DateTimeOffset NotBefore, int Attempts = 0)
{
    // Explicit desktop edits only. Older queues, drafts and automation approvals
    // must never be adopted by the background desktop dispatcher.
    public bool Desktop { get; init; }
    // A new approval gets its own receipt but keeps the original conditional creation path.
    public Guid? CreationId { get; init; }
    public int? RefusalStatus { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string CreationUid => $"wcal-{CreationId ?? Id:N}";
    // Re-reading an uncertain edit can advance the local revision more than once.
    public long? ConfirmedRevision { get; init; }
    // The encrypted receipt keeps the original name when a server retains the transfer name.
    public Dictionary<string, string>? OriginalUploadNames { get; init; }
}

/// <summary>Owned by the desktop dispatcher. No network or user interaction occurs inside a transaction.</summary>
public sealed partial class ChangeQueue
{
    internal IWorkspaceStore Store => store;
    private readonly IWorkspaceStore store;
    private readonly Dictionary<Guid, Stored<LocalItem>> entries;
    private readonly Dictionary<Guid, Stored<ItemChange>> drafts;
    private readonly Dictionary<Guid, Stored<Operation>> requests;
    public IReadOnlyCollection<Stored<LocalItem>> Items => entries.Values;
    public long? DraftRevision(Guid id) => drafts.GetValueOrDefault(id)?.Revision;
    public IReadOnlyList<ItemChange> Drafts => drafts.Values.Select(r => r.Value).ToArray();
    public Operation? Find(Guid requestId) => requests.GetValueOrDefault(requestId)?.Value;
    public Stored<LocalItem>? Item(Guid id) => entries.GetValueOrDefault(id);
    public IReadOnlyList<Operation> Undoable(DateTimeOffset now) => requests.Values.Select(r => r.Value)
        .Where(o => o.Change.Delete && o.State is DispatchState.Queued or DispatchState.LocalOnly &&
            o.NotBefore > now).OrderByDescending(o => o.NotBefore).ToArray();

    public ChangeQueue(IWorkspaceStore store)
    {
        this.store = store;
        sources = store.List<SourceBinding>(Section.Source).ToDictionary(row => row.Value.Id);
        entries = store.List<LocalItem>(Section.Entry).ToDictionary(i => i.Id);
        drafts = store.List<ItemChange>(Section.Draft).ToDictionary(i => i.Id);
        requests = store.List<Operation>(Section.Operation).ToDictionary(o => o.Value.Change.RequestId);
        // A crash between sending and persisting the result leaves the remote outcome unknown.
        foreach (var op in requests.Values.Select(o => o.Value).Where(o => o.State == DispatchState.Sending).ToArray())
            Update(op with { State = DispatchState.NeedsReview });
    }

    public IReadOnlyList<Operation> Outstanding => requests.Values.Select(row => row.Value)
        .Where(op => op.State is DispatchState.Queued or DispatchState.Sending or DispatchState.NeedsReview ||
            op.State == DispatchState.Conflict && !op.Change.Delete && !op.Change.WholeSeries).ToArray();

    private Operation Update(Operation next)
    {
        var key = next.Change.RequestId;
        var revision = requests[key].Revision;
        store.Commit(new StoreEdit(Section.Operation, next.Id, revision, next));
        requests[key] = new(next.Id, revision + 1, next);
        return next;
    }

    // The caller must independently validate the original provider identity before dispatch.
    public Operation? BeginNext(string sourceId, DateTimeOffset now, bool paused = false)
    {
        if (paused || (sources.ContainsKey(sourceId) && !currentSources.Contains(sourceId))) return null;
        var outstanding = Outstanding.Where(o => o.Change.Data.SourceId == sourceId).ToArray();
        if (outstanding.Any(o => o.State == DispatchState.Sending)) return null;
        Operation? next = null;
        foreach (var group in outstanding.GroupBy(o => o.Change.ItemId))
        {
            var head = group.MinBy(o => o.Change.ExpectedRevision)!;
            if (head.Desktop || head.State != DispatchState.Queued || head.NotBefore > now) continue;
            if (head.Change.ExpectedRevision == 0 && group.All(o => o is { State: DispatchState.Queued, Attempts: 0 })
                && group.SingleOrDefault(o => o.Change.Delete) is { } deletion)
            {
                if (now >= deletion.NotBefore) CancelUnsent(group);
                continue;
            }
            if (next == null || next.NotBefore > head.NotBefore) next = head;
        }
        return next == null ? null : Update(next with { State = DispatchState.Sending, Attempts = next.Attempts + 1 });
    }

    private void CancelUnsent(IEnumerable<Operation> operations)
    {
        var cancelled = operations.Select(o => o with { State = DispatchState.Cancelled }).ToArray();
        store.Commit(cancelled.Select(o => new StoreEdit(Section.Operation, o.Id,
            requests[o.Change.RequestId].Revision, o)).ToArray());
        foreach (var op in cancelled)
        {
            var key = op.Change.RequestId;
            requests[key] = new(op.Id, requests[key].Revision + 1, op);
        }
    }

    public void UndoDelete(Guid requestId, DateTimeOffset now)
    {
        if (!requests.TryGetValue(requestId, out var row) || !row.Value.Change.Delete ||
            row.Value.State is not (DispatchState.Queued or DispatchState.LocalOnly) || now >= row.Value.NotBefore ||
            Item(row.Value.Change.ItemId) is not { Value.Deleted: true } entry ||
            entry.Revision != row.Value.Change.ExpectedRevision + 1)
            throw new ChangeRejected("CONFLICT");
        var restored = entry.Value with { Deleted = false };
        var cancelled = row.Value with { State = DispatchState.Cancelled };
        store.Commit(new(Section.Operation, row.Id, row.Revision, cancelled),
            new(Section.Entry, entry.Id, entry.Revision, restored));
        requests[requestId] = new(row.Id, row.Revision + 1, cancelled);
        entries[entry.Id] = new(entry.Id, entry.Revision + 1, restored);
    }

    public Operation Complete(Operation attempt, Delivery result, DateTimeOffset now, TimeSpan? retryAfter = null)
    {
        if (Find(attempt.Change.RequestId) != attempt ||
            attempt.State is not (DispatchState.Sending or DispatchState.NeedsReview))
            throw new ChangeRejected("CONFLICT");
        if (attempt.State == DispatchState.NeedsReview && result == Delivery.NotSent)
            throw new ChangeRejected("NEEDS_REVIEW");
        var state = result switch
        {
            Delivery.Verified => DispatchState.Confirmed,
            Delivery.NotSent => DispatchState.Queued,
            Delivery.Conflict => DispatchState.Conflict,
            _ => DispatchState.NeedsReview
        };
        if (state != DispatchState.Queued) return Update(attempt with { State = state });
        var delay = TimeSpan.FromSeconds(attempt.Attempts switch { 1 => 5, 2 => 15, _ => 60 })
            + TimeSpan.FromMilliseconds(Random.Shared.Next(1000));
        if (retryAfter > delay) delay = retryAfter.Value;
        return Update(attempt with { State = state, NotBefore = now + delay });
    }

    public void SaveDraft(ItemChange draft)
    {
        if (draft.RequestId == Guid.Empty || draft.ItemId == Guid.Empty || requests.ContainsKey(draft.RequestId))
            throw new ChangeRejected("CONFLICT");
        var stored = drafts.GetValueOrDefault(draft.ItemId);
        if (stored != null && stored.Value.RequestId != draft.RequestId)
            throw new ChangeRejected("CONFLICT");
        var revision = stored?.Revision ?? 0;
        store.Commit(new StoreEdit(Section.Draft, draft.ItemId, revision, draft));
        drafts[draft.ItemId] = new(draft.ItemId, revision + 1, draft);
    }

    public EditReview? Review(ItemChange draft)
    {
        if (draft.ExpectedRevision == 0) return null;
        var row = Item(draft.ItemId) ?? throw new ChangeRejected("NOT_FOUND");
        if (row.Revision == draft.ExpectedRevision && !row.Value.Deleted) return null;
        if (draft.Baseline == null || draft.ExpectedRevision >= row.Revision)
            throw new ChangeRejected("CONFLICT");
        return new EditReview(draft, row.Revision, ItemMerge.Compare(draft.Baseline,
            draft.Delete ? null : draft.Data, row.Value.Deleted ? null : row.Value.Data));
    }

    // This is a desktop reconciliation step. A previously approved automation preview cannot be rebased.
    public ItemChange Resolve(EditReview review, ConflictChoice? choice = null)
    {
        var row = Item(review.Draft.ItemId);
        if (row == null || row.Value.Deleted || row.Revision != review.LatestRevision || review.Draft.Delete)
            throw new ChangeRejected("CONFLICT");
        var value = review.Comparison.Resolve(choice) ?? throw new ChangeRejected("CONFLICT");
        return review.Draft with { ExpectedRevision = row.Revision, Baseline = row.Value.Data, Data = value };
    }

    public ItemChange CopyDeletedDraft(EditReview review)
    {
        var original = review.Draft;
        var row = Item(original.ItemId);
        if (row == null || !row.Value.Deleted || row.Revision != review.LatestRevision || original.Delete ||
            !drafts.TryGetValue(original.ItemId, out var saved) || saved.Value != original)
            throw new ChangeRejected("CONFLICT");
        var copy = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, original.Data);
        store.Commit(new(Section.Draft, original.ItemId, saved.Revision, null),
            new(Section.Draft, copy.ItemId, 0, copy));
        drafts.Remove(original.ItemId);
        drafts[copy.ItemId] = new(copy.ItemId, 1, copy);
        return copy;
    }

    public void DiscardDraft(Guid itemId)
    {
        if (!drafts.TryGetValue(itemId, out var draft)) return;
        store.Commit(new StoreEdit(Section.Draft, itemId, draft.Revision, null));
        drafts.Remove(itemId);
    }

    public Operation Submit(ItemChange change, DateTimeOffset now, bool localOnly = false, bool desktop = false)
    {
        if (change.WholeSeries || change.MoveTo != null && !localOnly || desktop && change.Delete) throw new ChangeRejected("TARGET_REQUIRED");
        if (Find(change.RequestId) is { } previous)
            return previous.Change == change ? previous : throw new ChangeRejected("IDEMPOTENCY_MISMATCH");
        if (change.RequestId == Guid.Empty || change.ItemId == Guid.Empty || change.ExpectedRevision < 0)
            throw new ChangeRejected("INVALID_INPUT");
        change.Data.Validate();
        var before = Item(change.ItemId);
        if ((before?.Revision ?? 0) != change.ExpectedRevision || before?.Value.Deleted == true)
            throw new ChangeRejected("CONFLICT");
        if (before?.Value.Data is { } old && (old.SourceId != change.Data.SourceId ||
            (old.When == null) != (change.Data.When == null))) throw new ChangeRejected("TARGET_REQUIRED");
        if (change.Delete && before?.Value.Data != change.Data) throw new ChangeRejected("INVALID_INPUT");
        var data = change.Data;
        if (change.MoveTo is { } destination)
        {
            if (change.Delete || before is not { Value.Link: null } || data.When == null ||
                data.SourceId is not (DemoWorkspace.Work or DemoWorkspace.Life) ||
                destination is not (DemoWorkspace.Work or DemoWorkspace.Life) || destination == data.SourceId)
                throw new ChangeRejected("TARGET_REQUIRED");
            data = data with { SourceId = destination };
        }
        var item = new LocalItem(data, change.Delete, before?.Value.Link,
            before?.Value.CreatedAt ?? (localOnly && before == null && data.When == null ? now.LocalDateTime : null))
        {
            CompletedAt = !data.Completed ? null : before?.Value.Data.Completed == true ? before.Value.CompletedAt : now
        };
        var op = new Operation(Guid.NewGuid(), change, localOnly ? DispatchState.LocalOnly : DispatchState.Queued,
            change.Delete ? now.AddSeconds(10) : now) { Desktop = desktop && !localOnly };
        var draft = drafts.GetValueOrDefault(change.ItemId);
        if (change.RetryOf is { } failed)
        {
            if (localOnly || change.ExpectedRevision != 0 || change.Delete || change.MoveTo != null ||
                Find(failed) is not { State: DispatchState.Failed, Change.ExpectedRevision: 0, Change.Data.When: not null } original ||
                original.Change.ItemId != change.ItemId || draft?.Value.RetryOf != failed ||
                (desktop ? draft.Value.RequestId != change.RequestId :
                    draft.Revision != 1 || original.Change.Data != data || draft.Value.Data != data))
                throw new ChangeRejected("CONFLICT");
            if (original.Change.Data.SourceId == data.SourceId)
                op = op with { CreationId = original.CreationId ?? original.Id };
        }
        List<StoreEdit> edits = [
            new(Section.Entry, change.ItemId, change.ExpectedRevision, item),
            new(Section.Operation, op.Id, 0, op)
        ];
        // The user can type again between autosave and Save. Never clear another editor's work.
        bool release = change.RetryOf != null || draft?.Value.RequestId == change.RequestId &&
            draft.Value.ExpectedRevision <= change.ExpectedRevision;
        if (release) edits.Add(new(Section.Draft, change.ItemId, draft!.Revision, null));
        store.Commit(edits.ToArray());
        entries[change.ItemId] = new(change.ItemId, change.ExpectedRevision + 1, item);
        requests.Add(change.RequestId, new(op.Id, 1, op));
        if (release) drafts.Remove(change.ItemId);
        return op;
    }
}
