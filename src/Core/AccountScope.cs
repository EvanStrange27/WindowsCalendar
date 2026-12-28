namespace WindowsCalendar.Core;

// Local IDs and display labels only. Never include a provider key, prior target or credential.
public sealed record AccessSource(string Id, string Name, SourceKind Kind, bool IsDefault, DateTimeOffset LastRead,
    int Pending = 0, int Uncertain = 0, bool CanWrite = false, bool Refreshing = false,
    bool RefreshFailed = false, bool HasDuplicateName = false, string? Label = null, bool SupportsDelete = false,
    string? AccountId = null, string? AccountLabel = null)
{
    // Only Name and the local binding are persisted. Labels can change as accounts reconnect.
    public string DisplayName => Label ?? Name;
    // Present only on a validated two-source delivery. Never part of saved permissions.
    public string? DestinationId { get; init; }
    // A live Reminders session allows a Notes grant before its first full catalog read.
    public DateTimeOffset? CatalogRead { get; init; }
}

public sealed partial class AccountScope(Func<IReadOnlyList<AccessSource>> current)
{
    private readonly Dictionary<string, AccessSource> grants = [];
    private readonly HashSet<string> writable = [];
    private readonly HashSet<string> deletable = [];
    public event Action? PermissionsChanged;
    public AppAccess App { get; private set; } = new();
    public bool HasWrite => writable.Count > 0 || App.Writable;
    public bool AutoApprove { get; private set; }
    public bool AutoApproveDeletes { get; private set; }
    public bool CanDelete(string id) => deletable.Contains(id) && CanWrite(id);
    public bool CanWrite(string id) => writable.Contains(id) && grants.TryGetValue(id, out var grant) && grant.CanWrite;
    public bool Notes { get; private set; }
    public bool Locations { get; private set; }
    public bool Attachments { get; private set; }
    public bool ReminderDetails { get; private set; }
    public bool CalendarLinks { get; private set; }
    public long Generation { get; private set; }

    private static bool ValidName(string value) => value.Length is > 0 and <= 256 && !value.Any(char.IsControl);
    public IReadOnlyList<AccessSource> Available => current().Where(s => ValidName(s.Name) && ValidName(s.DisplayName)).ToArray();
    public IReadOnlyList<AccessSource> Granted => grants.Values.Select(WithRefreshState).ToArray();

    private static bool SameTarget(AccessSource a, AccessSource b) =>
        a.Id == b.Id && a.Kind == b.Kind && a.Name == b.Name && a.AccountId == b.AccountId;

    public IReadOnlyDictionary<string, AccessSource> Grantable
    {
        get
        {
            var available = Available;
            // Calendar IDs bind an account and collection. Outlook still requires a unique list name.
            var lists = available.Where(s => s.Kind == SourceKind.Outlook).ToLookup(s => s.Name);
            return available.GroupBy(s => s.Id).Where(g => g.Count() == 1).Select(g => g.Single())
                .Where(s => s.Kind != SourceKind.Outlook || !s.HasDuplicateName && lists[s.Name].Count() == 1)
                .ToDictionary(s => s.Id);
        }
    }

    public void Grant(IReadOnlyList<AccessSource> chosen, bool notes, bool locations,
        IReadOnlyList<string>? write = null, bool autoApprove = false,
        IReadOnlyList<string>? delete = null, bool autoApproveDeletes = false, bool attachments = false, bool reminderDetails = false, bool calendarLinks = false, AppAccess? app = null)
    {
        var live = Grantable;
        if (chosen.Count == 0 && app?.Enabled != true || chosen.Select(s => s.Id).Distinct().Count() != chosen.Count ||
            chosen.Any(s => !live.TryGetValue(s.Id, out var item) || !SameTarget(s, item) || s.DisplayName != item.DisplayName) ||
            write?.Any(id => !chosen.Any(s => s.Id == id && s.CanWrite && live[id].CanWrite &&
                (s.Kind is not (SourceKind.Reminders or SourceKind.Notes) || s.AccountId != null) &&
                s.IsDefault == live[id].IsDefault)) == true ||
            delete?.Any(id => write?.Contains(id) != true || !live[id].SupportsDelete ||
                !chosen.Any(s => s.Id == id && s.SupportsDelete)) == true)
            throw new ChangeRejected("TARGET_REQUIRED");
        Revoke();
        App = app?.Enabled == true ? app : new();
        foreach (var item in chosen) grants.Add(item.Id, live[item.Id]);
        Notes = notes;
        Locations = locations;
        Attachments = attachments;
        ReminderDetails = reminderDetails;
        CalendarLinks = calendarLinks;
        if (write != null) writable.UnionWith(write);
        AutoApprove = autoApprove && writable.Count > 0;
        if (delete != null) deletable.UnionWith(delete);
        AutoApproveDeletes = autoApproveDeletes && deletable.Count > 0;
        Generation++;
        PermissionsChanged?.Invoke();
    }

    private void RemoveWrite(string id)
    {
        writable.Remove(id);
        deletable.Remove(id);
        if (writable.Count == 0) AutoApprove = false;
        if (deletable.Count == 0) AutoApproveDeletes = false;
    }

    public void Revoke(SourceKind? kind = null)
    {
        long before = Generation;
        if (kind == null && App.Enabled) { App = new(); Generation++; }
        foreach (var source in grants.Values.Where(s => kind == null || s.Kind == kind).ToArray())
        {
            RemoveWrite(source.Id);
            if (grants.Remove(source.Id)) Generation++;
        }
        if (grants.Count == 0 && !App.Subscriptions) Notes = Locations = Attachments = ReminderDetails = CalendarLinks = false;
        if (before != Generation) PermissionsChanged?.Invoke();
    }

    public void Reconcile()
    {
        if (grants.Count == 0) return;
        var live = Grantable;
        bool changed = false;
        foreach (var prior in grants.Values.ToArray())
        {
            if (!live.TryGetValue(prior.Id, out var item) || !SameTarget(prior, item))
            {
                grants.Remove(prior.Id);
                RemoveWrite(prior.Id);
                changed = true;
                Generation++;
            }
            else if (prior != item)
            {
                // An outstanding approval must not show an obsolete account number.
                if (prior.DisplayName != item.DisplayName) changed = true;
                if (!item.SupportsDelete && deletable.Remove(item.Id))
                {
                    if (deletable.Count == 0) AutoApproveDeletes = false;
                    changed = true;
                }
                if (prior.IsDefault != item.IsDefault || prior.CanWrite != item.CanWrite)
                {
                    RemoveWrite(item.Id);
                    changed = true;
                }
                grants[item.Id] = item;
                Generation++;
            }
        }
        if (grants.Count == 0 && !App.Subscriptions) Notes = Locations = Attachments = ReminderDetails = CalendarLinks = false;
        if (changed) PermissionsChanged?.Invoke();
    }

    internal bool Allows(SourceKind kind, string? id) => id != null && grants.TryGetValue(id, out var grant)
        && grant.Kind == kind;

    internal bool Supports(string tool)
    {
        if (tool == "system_status") return true;
        if (AppAccess.Area(tool) != null) return App.Supports(tool) &&
            (tool is not ("recovery_list" or "recovery_open") || grants.Count != 0) &&
            (tool != "recovery_discard" || grants.Keys.Any(CanDelete)) &&
            (tool is not ("source_preferences" or "source_configure") || grants.Values.Any(g => g.Kind != SourceKind.Notes)) &&
            (tool != "calendar_display" || grants.Values.Any(g => g.Kind == SourceKind.ICloud)) &&
            (tool is not ("task_order" or "task_reorder") || grants.Values.Any(g => g.Kind is SourceKind.Reminders or SourceKind.Outlook));
        if (tool is "change_apply" or "change_status") return HasWrite;
        if (tool == "file_download" && App.Subscriptions && Attachments) return true;
        if (grants.Count == 0) return false;
        return tool switch
        {
            "source_list" => true,
            "file_upload" => Attachments && grants.Values.Any(s => s.Kind is SourceKind.ICloud or SourceKind.Notes or SourceKind.Reminders && CanWrite(s.Id)),
            "file_download" => Attachments && grants.Values.Any(s => s.Kind is SourceKind.ICloud or SourceKind.Notes),
            "agenda_list" => grants.Values.Any(s => s.Kind != SourceKind.Notes),
            "sync_refresh" => pull != null,
            "note_list" or "note_get" or "note_folders" or "note_document" => grants.Values.Any(s => s.Kind == SourceKind.Notes),
            "note_create" or "note_update" or "note_move" or "note_restore" or "note_folder_create" => grants.Values.Any(s => s.Kind == SourceKind.Notes && CanWrite(s.Id)),
            "note_delete" => grants.Values.Any(s => s.Kind == SourceKind.Notes && CanDelete(s.Id)),
            "reminder_list_get" => grants.Values.Any(s => s.Kind == SourceKind.Reminders),
            "reminder_list_create" or "reminder_list_update" or "reminder_section_create" or
                "task_section" => grants.Values.Any(s => s.Kind == SourceKind.Reminders && CanWrite(s.Id)),
            "reminder_list_delete" => grants.Values.Any(s => s.Kind == SourceKind.Reminders && CanDelete(s.Id)),
            "task_list" or "task_get" => grants.Values.Any(s => s.Kind is SourceKind.Outlook or SourceKind.Reminders),
            "event_list" or "event_get" => grants.Values.Any(s => s.Kind == SourceKind.ICloud),
            "task_create" or "task_update" or "task_complete" or "task_reopen" =>
                grants.Values.Any(s => s.Kind is SourceKind.Outlook or SourceKind.Reminders && CanWrite(s.Id)),
            "event_move" => CanMoveBetween(SourceKind.ICloud),
            "task_move" => CanMoveBetween(SourceKind.Outlook) ||
                grants.Values.Any(s => s.Kind == SourceKind.Reminders && CanWrite(s.Id)),
            "event_create" or "event_update" or "event_duplicate" => grants.Values.Any(s => s.Kind == SourceKind.ICloud && CanWrite(s.Id)),
            "event_delete" => grants.Values.Any(s => s.Kind == SourceKind.ICloud && CanDelete(s.Id)),
            "task_delete" => grants.Values.Any(s => s.Kind is SourceKind.Outlook or SourceKind.Reminders && CanDelete(s.Id)),
            _ => false
        };
    }

    private bool CanMoveBetween(SourceKind kind) =>
        grants.Values.Any(s => s.Kind == kind && CanDelete(s.Id) &&
            grants.Values.Any(t => t.Kind == kind && t.Id != s.Id && CanWrite(t.Id)));

    internal IEnumerable<string> Capabilities(AccessSource source)
    {
        yield return "read";
        if (Notes && source.Kind != SourceKind.Notes) yield return "readNotes";
        if (CalendarLinks && source.Kind == SourceKind.ICloud) yield return "calendarLinks";
        if (Locations && source.Kind == SourceKind.ICloud) yield return "readLocation";
        if (Attachments && source.Kind is SourceKind.ICloud or SourceKind.Notes) yield return "attachments";
        if (source.Kind == SourceKind.Reminders && ReminderDetails) yield return "reminderDetails";
        if (source.Kind == SourceKind.Reminders && Attachments && CanWrite(source.Id)) yield return "addImage";
        if (!CanWrite(source.Id)) yield break;
        yield return "create";
        yield return "update";
        if (CanDelete(source.Id)) yield return "delete";
        if (source.Kind is SourceKind.Outlook or SourceKind.Reminders) { yield return "complete"; yield return "reopen"; }
    }
}
