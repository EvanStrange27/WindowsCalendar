using WindowsCalendar.OutlookTasks;

namespace WindowsCalendar.Desktop;

// Keep the exact verified folder objects for COM calls. Only opaque identities
// are persisted, and a multi-list selection never implies a default target.
internal sealed record OutlookSelection(OutlookTaskFolder[] Folders, string? DefaultIdentity)
{
    // Older single-list files have no Additional field, and their sole folder
    // was the default. An explicit empty array keeps a sole remaining folder
    // readable without silently making it the target for new tasks.
    private static string? SavedDefault(SavedOutlook saved) =>
        saved.Additional == null ? saved.Identity : saved.DefaultIdentity;

    private static SavedOutlook Save(string[] ids, bool track, string? target) =>
        ids.Length == 1 && target == ids[0] ? new(ids[0], track) : new(ids[0], track, ids[1..], target);

    internal SavedOutlook Remember(bool track) => Save(Folders.Select(f => f.Identity).ToArray(), track, DefaultIdentity);

    // Dropping a list or changing the default must revoke the old choice even
    // if the picker closes without another read. Never add an unverified list.
    internal static SavedOutlook? Restrict(SavedOutlook saved, IEnumerable<OutlookTaskFolder> removed,
        string? defaultIdentity)
    {
        var ids = (saved.Additional ?? []).Prepend(saved.Identity).Except(removed.Select(f => f.Identity)).ToArray();
        if (ids.Length == 0) return null;
        var target = defaultIdentity == SavedDefault(saved) ? defaultIdentity : null;
        return Save(ids, saved.Track, target);
    }

    internal bool SameLists(SavedOutlook saved) =>
        Folders.Select(f => f.Identity).ToHashSet().SetEquals([saved.Identity, .. saved.Additional ?? []]);

    internal static OutlookSelection? Restore(IReadOnlyList<OutlookTaskFolder> catalog, SavedOutlook saved)
    {
        string[] identities = [saved.Identity, .. saved.Additional ?? []];
        var byId = catalog.ToLookup(f => f.Identity);
        var folders = new List<OutlookTaskFolder>();
        foreach (var id in identities)
        {
            if (byId[id].ToArray() is not [var folder]) return null;
            folders.Add(folder);
        }
        if (Ambiguous(catalog, folders)) return null;
        return new(folders.ToArray(), SavedDefault(saved));
    }

    internal static bool Ambiguous(IEnumerable<OutlookTaskFolder> catalog, IEnumerable<OutlookTaskFolder> chosen)
    {
        var byName = catalog.ToLookup(f => f.DisplayName);
        return chosen.Any(f => byName[f.DisplayName].Count() != 1);
    }
}

internal sealed record OutlookBatch(OutlookSelection Selection, OutlookSnapshot[] Snapshots);
