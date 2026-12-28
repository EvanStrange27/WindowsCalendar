namespace WindowsCalendar.Desktop;

// The saved selection is independent of the live grant. Only a local user action
// edits the file. Closing a picker or cancelling an approval never rewrites it.
internal sealed class AccountPermissions
{
    private readonly SavedConnections? store;
    private SavedAccess? saved;
    internal AccountScope Scope { get; }
    internal string? Problem { get; private set; }
    internal int SavedCount => saved?.Sources.Length ?? 0;
    internal bool CanRevoke => saved != null || Problem != null || Scope.Granted.Count > 0 || Scope.App.Enabled;

    internal AccountPermissions(AccountScope scope, SavedConnections? store = null)
    {
        Scope = scope;
        this.store = store;
        try { saved = store?.LoadAccess(); }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Problem = "无法读取本机授权，已停止共享。请重新应用选择或撤销全部。";
        }
    }

    internal void Apply(AccessSource[] chosen, bool notes, bool locations, string[] writable, bool autoApprove = false,
        string[]? deletable = null, bool autoApproveDeletes = false, SavedGrant[]? accountRules = null, bool attachments = false, bool reminderDetails = false, bool calendarLinks = false, AppAccess? app = null)
    {
        if (chosen.Length == 0 && app?.Enabled != true) { Revoke(); return; }
        // Validate the dialog against current bindings on the desktop dispatcher.
        Scope.Grant(chosen, notes, locations, writable, autoApprove, deletable, autoApproveDeletes, attachments, reminderDetails, calendarLinks, app);
        if (store == null)
        {
            transientAccounts.Clear();
            if (accountRules != null) transientAccounts.UnionWith(accountRules.Where(s => s.WholeAccount).Select(s => s.Id));
            return;
        }
        var selection = new SavedAccess(accountRules ?? Scope.Granted.Select(s =>
            new SavedGrant(s.Id, s.Kind, s.Name, s.IsDefault, Scope.CanWrite(s.Id), Scope.CanDelete(s.Id))).ToArray(),
            notes, locations, Scope.AutoApprove, Scope.AutoApproveDeletes, attachments, reminderDetails, calendarLinks, app);
        try
        {
            store.SaveAccess(selection);
            saved = selection;
            Problem = null;
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Revoke();
            Problem ??= "无法保存本机授权，已停止共享。请检查目录权限和磁盘空间后重试。";
        }
    }

    // The picker uses one row per app/account. The live scope still authorizes
    // concrete targets, so every operation must resolve the selected list or folder.
    internal AccessSource[] Groups()
    {
        var available = Scope.Available;
        var eligible = Scope.Grantable;
        return available.GroupBy(s => (s.Kind, Key: s.AccountId ?? s.Id))
            .Select(g =>
            {
                var first = g.First();
                if (first.AccountId == null) return first;
                var members = g.Where(s => eligible.ContainsKey(s.Id)).ToArray();
                var account = first.AccountLabel ?? first.DisplayName;
                string label = g.Key.Kind switch
                {
                    SourceKind.ICloud => $"{account} · {members.Length} 个日历",
                    SourceKind.Notes => account,
                    _ => $"{account} · {members.Length} 个清单"
                };
                return first with { Id = g.Key.Key, Name = account, Label = label,
                    IsDefault = members.Any(s => s.IsDefault), CanWrite = members.Any(s => s.CanWrite),
                    SupportsDelete = members.Any(s => s.SupportsDelete && s.CanWrite), HasDuplicateName = members.Length == 0 };
            }).ToArray();
    }

    internal static bool Member(AccessSource group, AccessSource source) =>
        group.Kind == source.Kind && group.Id == (source.AccountId ?? source.Id);

    private readonly HashSet<string> transientAccounts = [];
    internal bool Legacy(AccessSource group) => group.AccountId != null && !transientAccounts.Contains(group.Id) &&
        Scope.Granted.Any(s => Member(group, s)) &&
        saved?.Sources.Any(s => s.WholeAccount && s.Id == group.Id && s.Kind == group.Kind) != true;

    internal void ApplyGroups(AccessSource[] groups, bool notes, bool locations, string[] writes, bool automatic,
        string[] deletes, bool automaticDeletes, string[] preserve, bool attachments = false, bool reminderDetails = false, bool calendarLinks = false, AppAccess? app = null)
    {
        var current = Groups();
        var chosen = new List<AccessSource>();
        var write = new List<string>();
        var delete = new List<string>();
        var rules = new List<SavedGrant>();
        var live = Scope.Grantable.Values;
        foreach (var group in groups)
        {
            if (!current.Any(s => s.Kind == group.Kind && s.Id == group.Id && s.AccountId == group.AccountId &&
                s.DisplayName == group.DisplayName && s.IsDefault == group.IsDefault && s.CanWrite == group.CanWrite &&
                s.SupportsDelete == group.SupportsDelete)) throw new ChangeRejected("TARGET_REQUIRED");
            bool partial = preserve.Contains(group.Id);
            var members = (partial ? Scope.Granted : live).Where(s => Member(group, s)).ToArray();
            if (members.Length == 0) throw new ChangeRejected("TARGET_REQUIRED");
            foreach (var s in members)
            {
                chosen.Add(s);
                bool modify = partial ? Scope.CanWrite(s.Id) : writes.Contains(group.Id) && s.CanWrite;
                bool remove = partial ? Scope.CanDelete(s.Id) : deletes.Contains(group.Id) && modify && s.SupportsDelete;
                if (modify) write.Add(s.Id);
                if (remove) delete.Add(s.Id);
                if (partial || group.AccountId == null)
                    rules.Add(new(s.Id, s.Kind, s.Name, s.IsDefault, modify, remove));
            }
            if (!partial && group.AccountId != null)
                rules.Add(new(group.Id, group.Kind, group.Kind.ToString(), false, writes.Contains(group.Id),
                    deletes.Contains(group.Id), WholeAccount: true));
        }
        Apply(chosen.ToArray(), notes, locations, write.ToArray(), automatic, delete.ToArray(), automaticDeletes, rules.ToArray(), attachments, reminderDetails, calendarLinks, app);
    }

    internal void Revoke()
    {
        Scope.Revoke();
        transientAccounts.Clear();
        saved = null;
        try
        {
            store?.ForgetAccess();
            Problem = null;
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Problem = "本次已停止共享，但无法清除本机授权。重启后旧授权可能恢复，请重试撤销。";
        }
    }

    // At startup or resume, a cached account snapshot is not proof of a live binding.
    internal void RestoreApp()
    {
        if (saved?.App?.Enabled != true || Scope.Granted.Count != 0 || Scope.App.Enabled) return;
        Scope.Grant([], saved.Notes, saved.Locations, attachments: saved.Attachments,
            reminderDetails: saved.ReminderDetails, calendarLinks: saved.CalendarLinks, app: saved.App);
    }

    // Called only after a complete tracked read. Providers may finish in either order.
    internal void Restore()
    {
        Scope.Reconcile();
        if (saved == null) return;
        var live = Scope.Grantable;
        var chosen = new List<AccessSource>();
        var writable = new HashSet<string>();
        var deletable = new HashSet<string>();
        foreach (var prior in saved.Sources)
        {
            if (prior.WholeAccount)
            {
                foreach (var member in live.Values.Where(s => s.AccountId == prior.Id && s.Kind == prior.Kind))
                {
                    chosen.Add(member);
                    if (!prior.Write || !member.CanWrite) continue;
                    writable.Add(member.Id);
                    if (prior.Delete && member.SupportsDelete) deletable.Add(member.Id);
                }
                continue;
            }
            if (!live.TryGetValue(prior.Id, out var source) || source.Kind != prior.Kind ||
                source.Name != prior.Name) continue;
            chosen.Add(source);
            if (prior.Write && source.CanWrite && source.IsDefault == prior.IsDefault)
            {
                writable.Add(source.Id);
                if (prior.Delete && source.SupportsDelete) deletable.Add(source.Id);
            }
        }
        // Regranting on a regular rescan would cancel pending approvals and refreshes.
        var current = Scope.Granted.Select(s => s.Id).ToHashSet();
        bool autoApprove = saved.AutoApprove && writable.Count > 0;
        bool autoApproveDeletes = saved.AutoApproveDeletes && deletable.Count > 0;
        if (Scope.AutoApprove == autoApprove && Scope.AutoApproveDeletes == autoApproveDeletes &&
            Scope.Notes == saved.Notes && Scope.Locations == saved.Locations && Scope.Attachments == saved.Attachments &&
            Scope.ReminderDetails == saved.ReminderDetails && Scope.CalendarLinks == saved.CalendarLinks &&
            Scope.App == (saved.App ?? new()) &&
            chosen.Count == current.Count && chosen.All(s => current.Contains(s.Id) &&
            Scope.CanWrite(s.Id) == writable.Contains(s.Id) && Scope.CanDelete(s.Id) == deletable.Contains(s.Id))) return;
        if (chosen.Count == 0 && saved.App?.Enabled != true) Scope.Revoke();
        else Scope.Grant(chosen, saved.Notes, saved.Locations, writable.ToArray(), autoApprove,
            deletable.ToArray(), autoApproveDeletes, saved.Attachments, saved.ReminderDetails, saved.CalendarLinks, saved.App);
    }
}
