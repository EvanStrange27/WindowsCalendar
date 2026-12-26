namespace WindowsCalendar.Core;

// Local IDs and display labels only. Never include a provider key, prior target or credential.
public sealed record AccessSource(string Id, string Name, SourceKind Kind, bool IsDefault, DateTimeOffset LastRead,
    int Pending = 0, int Uncertain = 0, bool CanWrite = false, bool Refreshing = false);

public sealed class AccountScope(Func<IReadOnlyList<AccessSource>> current)
{
    private readonly Dictionary<string, AccessSource> grants = [];
    public bool Notes { get; private set; }
    public bool Locations { get; private set; }
    public long Generation { get; private set; }

    public IReadOnlyList<AccessSource> Available => current().Where(s => s.Name.Length is > 0 and <= 256 &&
        !s.Name.Any(char.IsControl)).ToArray();
    public IReadOnlyList<AccessSource> Granted => grants.Values.ToArray();

    private static bool SameTarget(AccessSource a, AccessSource b) =>
        a.Id == b.Id && a.Kind == b.Kind && a.Name == b.Name;

    private Dictionary<string, AccessSource> Unique() => Available.GroupBy(s => (s.Kind, s.Name))
        .Where(g => g.Count() == 1).Select(g => g.Single()).ToDictionary(s => s.Id);

    public void Grant(IReadOnlyList<AccessSource> chosen, bool notes, bool locations)
    {
        var live = Unique();
        if (chosen.Count == 0 || chosen.Select(s => s.Id).Distinct().Count() != chosen.Count ||
            chosen.Any(s => !live.TryGetValue(s.Id, out var item) || !SameTarget(s, item)))
            throw new ChangeRejected("TARGET_REQUIRED");
        Revoke();
        foreach (var item in chosen) grants.Add(item.Id, live[item.Id]);
        Notes = notes;
        Locations = locations;
        Generation++;
    }

    public void Revoke(SourceKind? kind = null)
    {
        foreach (var source in Granted.Where(s => kind == null || s.Kind == kind))
            if (grants.Remove(source.Id)) Generation++;
        if (grants.Count == 0) Notes = Locations = false;
    }

    public void Reconcile()
    {
        if (grants.Count == 0) return;
        var live = Unique();
        foreach (var prior in Granted)
        {
            if (!live.TryGetValue(prior.Id, out var item) || !SameTarget(prior, item))
            {
                grants.Remove(prior.Id);
                Generation++;
            }
            else if (prior != item)
            {
                grants[item.Id] = item;
                Generation++;
            }
        }
        if (grants.Count == 0) Notes = Locations = false;
    }

    internal bool Allows(SourceKind kind, string? id) => id != null && grants.TryGetValue(id, out var grant)
        && grant.Kind == kind;

    internal bool Supports(string tool)
    {
        if (tool == "system_status") return true;
        if (grants.Count == 0) return false;
        return tool switch
        {
            "agenda_list" or "source_list" => true,
            "task_list" or "task_get" => grants.Values.Any(s => s.Kind == SourceKind.Outlook),
            "event_list" or "event_get" => grants.Values.Any(s => s.Kind == SourceKind.ICloud),
            _ => false
        };
    }

    internal IEnumerable<string> Capabilities(AccessSource source)
    {
        yield return "read";
        if (Notes) yield return "readNotes";
        if (Locations && source.Kind == SourceKind.ICloud) yield return "readLocation";
    }
}
