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
    internal bool CanRevoke => saved != null || Problem != null || Scope.Granted.Count > 0;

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
        string[]? deletable = null, bool autoApproveDeletes = false)
    {
        if (chosen.Length == 0) { Revoke(); return; }
        // Validate the dialog against current bindings on the desktop dispatcher.
        Scope.Grant(chosen, notes, locations, writable, autoApprove, deletable, autoApproveDeletes);
        if (store == null) return;
        var selection = new SavedAccess(Scope.Granted.Select(s =>
            new SavedGrant(s.Id, s.Kind, s.Name, s.IsDefault, Scope.CanWrite(s.Id), Scope.CanDelete(s.Id))).ToArray(),
            notes, locations, Scope.AutoApprove, Scope.AutoApproveDeletes);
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

    internal void Revoke()
    {
        Scope.Revoke();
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
            chosen.Count == current.Count && chosen.All(s => current.Contains(s.Id) &&
            Scope.CanWrite(s.Id) == writable.Contains(s.Id) && Scope.CanDelete(s.Id) == deletable.Contains(s.Id))) return;
        if (chosen.Count == 0) Scope.Revoke();
        else Scope.Grant(chosen, saved.Notes, saved.Locations, writable.ToArray(), autoApprove,
            deletable.ToArray(), autoApproveDeletes);
    }
}
