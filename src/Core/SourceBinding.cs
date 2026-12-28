namespace WindowsCalendar.Core;

public enum SourceKind { Outlook, ICloud, Reminders, Notes }

// All source data, including physical identifiers, version tokens and originals, stays protected.
public sealed record SourceBinding(string Id, SourceKind Kind, string Identity, string Name,
    DateTimeOffset? LastFullRead = null);
public sealed record RemoteItem(string Id, string Version, ItemData Data, bool Editable,
    string? Original = null, string? UniqueId = null, bool Recurring = false, DateTime? CreatedAt = null,
    string? OccurrenceKey = null, ItemData? SeriesMaster = null, bool HasExceptions = false)
{
    // A digest of the original resource, including exceptions outside the read range.
    // It is stored only for series that can be safely copied in their entirety.
    public string? SeriesContentTag { get; init; }
    public DateOnly? CompletedDate { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanMoveSeries => Recurring && OccurrenceKey != null && SeriesMaster != null &&
        UniqueId is { Length: > 0 } && SeriesContentTag is { Length: 64 } && SeriesContentTag.All(char.IsAsciiHexDigit);

    public bool MatchesSeriesCopy(RemoteItem copy, string destination) =>
        CanMoveSeries && copy.CanMoveSeries && copy.SeriesContentTag == SeriesContentTag &&
        copy.UniqueId == UniqueId && copy.OccurrenceKey == OccurrenceKey && copy.HasExceptions == HasExceptions &&
        copy.Data == (Data with { SourceId = destination }) &&
        copy.SeriesMaster == (SeriesMaster! with { SourceId = destination });

    // Every editable occurrence must have a verified key inside its original WebDAV resource.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanEditHere => Editable || Recurring && OccurrenceKey != null;
}
public sealed record RemoteLink(RemoteItem Base, RemoteItem? Observed = null, bool Missing = false);

public sealed partial class ChangeQueue
{
    private readonly Dictionary<string, Stored<SourceBinding>> sources;
    private readonly HashSet<string> currentSources = [];

    public SourceBinding? Source(string sourceId) => sources.GetValueOrDefault(sourceId)?.Value;

    // Binding is explicit. A display name is never a replacement key or a grant to write.
    public SourceBinding Bind(SourceKind kind, string identity, string name)
    {
        if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(name))
            throw new ChangeRejected("TARGET_REQUIRED");
        var row = sources.Values.SingleOrDefault(r => r.Value.Kind == kind && r.Value.Identity == identity);
        var key = row?.Id ?? Guid.NewGuid();
        var source = new SourceBinding(key.ToString("N"), kind, identity, name, row?.Value.LastFullRead);
        currentSources.Remove(source.Id);
        if (source == row?.Value) return source;
        long revision = row?.Revision ?? 0;
        store.Commit(new StoreEdit(Section.Source, key, revision, source));
        sources[source.Id] = new(key, revision + 1, source);
        return source;
    }

    private bool Matches(SourceBinding binding) => Source(binding.Id) is { } source &&
        source.Kind == binding.Kind && source.Identity == binding.Identity;
    public bool IsCurrent(SourceBinding binding) => Matches(binding) && currentSources.Contains(binding.Id);
    public void Suspend(SourceBinding binding) => currentSources.Remove(binding.Id);

    // The caller verifies completeness before advancing a snapshot. Nothing here starts a remote write.
    public void Refresh(SourceBinding binding, string identity, IReadOnlyList<RemoteItem> snapshot,
        DateTimeOffset readAt, bool complete = true)
    {
        Suspend(binding);
        if (!Matches(binding) || binding.Identity != identity) throw new ChangeRejected("TARGET_REQUIRED");
        if (!complete) throw new ChangeRejected("SOURCE_UNAVAILABLE");
        var incoming = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        foreach (var remote in snapshot)
        {
            if (string.IsNullOrWhiteSpace(remote.Id) || string.IsNullOrWhiteSpace(remote.Version) ||
                remote.Data.SourceId != binding.Id || (remote.Data.When == null) != (binding.Kind == SourceKind.Outlook) ||
                !incoming.TryAdd(remote.Id, remote)) throw new ChangeRejected("CONFLICT");
            if (remote.Recurring && remote.Editable) throw new ChangeRejected("READ_ONLY");
            if (remote.OccurrenceKey is { } key && (binding.Kind != SourceKind.ICloud || !remote.Recurring ||
                key.Length is not (8 or 16) || !remote.Id.EndsWith("#" + key, StringComparison.Ordinal) ||
                remote.Data.Options?.Repeat == null)) throw new ChangeRejected("READ_ONLY");
            if (remote.SeriesMaster is { } master)
            {
                if (remote.OccurrenceKey == null || master.SourceId != binding.Id || master.When == null ||
                    master.Options?.Repeat != remote.Data.Options?.Repeat) throw new ChangeRejected("READ_ONLY");
                master.Validate();
            }
            if (remote.CanEditHere) remote.Data.Validate();
        }

        var previous = sources[binding.Id];
        var source = previous.Value with { LastFullRead = readAt };
        var pending = Outstanding.Select(o => o.Change.ItemId).ToHashSet();
        var changed = new List<Stored<LocalItem>>();
        foreach (var row in entries.Values.Where(r => r.Value.Data.SourceId == binding.Id))
        {
            var link = row.Value.Link;
            if (link == null) continue;
            LocalItem next;
            // The same CalDAV path may be reused or restored with a different version.
            // Keep the confirmed deletion receipt and assign the new resource a fresh local ID.
            if (row.Value.Deleted && binding.Kind == SourceKind.ICloud && !pending.Contains(row.Id) &&
                incoming.TryGetValue(link.Base.Id, out var replacement) &&
                !string.IsNullOrWhiteSpace(link.Base.UniqueId) && !string.IsNullOrWhiteSpace(replacement.UniqueId) &&
                (link.Base.UniqueId != replacement.UniqueId || link.Base.Version != replacement.Version) &&
                requests.Values.Any(r =>
                    r.Value.State == DispatchState.Confirmed && r.Value.Change.Delete && r.Value.Change.ItemId == row.Id))
                next = row.Value with { Link = null };
            else if (!incoming.Remove(link.Base.Id, out var update))
                next = row.Value with { Link = link with { Missing = true } };
            else
            {
                if (link.Base.UniqueId != update.UniqueId) throw new ChangeRejected("CONFLICT");
                if (pending.Contains(row.Id) || row.Value.Deleted)
                    next = row.Value with { Link = new(link.Base, update == link.Base ? null : update) };
                else next = row.Value.Confirmed(update);
            }
            if (row.Value != next) changed.Add(new(row.Id, row.Revision + 1, next));
        }
        foreach (var remote in incoming.Values)
            changed.Add(new(Guid.NewGuid(), 1, new LocalItem(remote.Data, false, new RemoteLink(remote))));
        var edits = changed.Select(row => new StoreEdit(Section.Entry, row.Id, row.Revision - 1, row.Value))
            .Append(new StoreEdit(Section.Source, previous.Id, previous.Revision, source)).ToArray();
        store.Commit(edits);
        foreach (var row in changed) entries[row.Id] = row;
        sources[source.Id] = new(previous.Id, previous.Revision + 1, source);
        currentSources.Add(binding.Id);
    }
}
