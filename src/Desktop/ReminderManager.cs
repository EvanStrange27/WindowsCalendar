using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed class ReminderAccount(string region)
{
    internal string Region { get; } = region;
    internal string Name => Region == "CN" ? "中国大陆" : "美国";
    internal SavedReminders? Saved { get; set; }
    internal ReminderBatch? Batch { get; set; }
    internal DateTimeOffset? LastRead { get; set; }
    internal string? Error { get; set; }
    internal bool Busy { get; set; }
    internal bool Writing { get; set; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal bool Live => Batch != null && Saved != null && Error == null;
    internal bool Visible(string id) => Saved?.Visible.Contains(id) == true;
    internal string Label(ReminderList list)
    {
        var same = Batch?.Lists.Where(l => l.Name == list.Name).ToArray() ?? [];
        var suffix = same.Length > 1 ? $" ({Array.IndexOf(same, list) + 1})" : "";
        return $"{list.Name}{suffix} · iCloud {Name}";
    }
}

internal sealed record ReminderTarget(ReminderAccount Account, ReminderList List)
{
    public string Name => List.Name;
    internal string Label => Account.Label(List);
    internal bool Writable => Account.Live && Account.Batch!.Backend == "cloudkit" && List.Writable && Account.Visible(List.Id);
    public override string ToString() => Name;
}

// All state changes run on the desktop dispatcher. Keep the two sessions independent.
// A complete snapshot replaces one account; a failed refresh never erases the other one.
internal sealed class ReminderManager : IDisposable
{
    private readonly CalendarBook book;
    private readonly SavedConnections store;
    private readonly AccountPermissions permissions;
    private readonly IRemindersClient client;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMinutes(3) };
    private CancellationTokenSource? lifetime;
    private Dictionary<string, ReminderItem> displayed = [];
    internal ReminderAccount[] Accounts { get; } = [new("CN"), new("US")];
    internal bool Installed => client.Installed;
    internal bool Active => lifetime != null;
    internal bool Writing => Accounts.Any(a => a.Writing);
    internal event Action? Changed;
    internal event Action? StatusChanged;
    internal ReminderAccount Account(string region) => Accounts.Single(s => s.Region == region);
    internal bool Saved(ReminderAccount account) => store.HasReminders(account.Region);

    internal ReminderManager(CalendarBook book, SavedConnections store, AccountPermissions permissions,
        IRemindersClient client)
    {
        this.book = book;
        this.store = store;
        this.permissions = permissions;
        this.client = client;
        refresh.Tick += async (_, _) => await RefreshSavedAsync(false);
    }

    internal IEnumerable<ReminderTarget> Targets => Accounts.SelectMany(a =>
        (a.Batch?.Lists ?? []).Where(l => a.Visible(l.Id)).Select(l => new ReminderTarget(a, l)));

    internal ReminderTarget? Target(string? sourceId) => Targets.FirstOrDefault(t => t.List.Id == sourceId);

    internal IEnumerable<AccessSource> AccessSources() =>
        Targets.Where(t => t.Account.Live).Select(t =>
            new AccessSource(t.List.Id, t.List.Name, SourceKind.Reminders, false, t.Account.LastRead!.Value,
                Label: t.Label, CanWrite: false));

    internal ReminderItem? Item(string id) => displayed.GetValueOrDefault(id);

    internal ReminderItem[] Children(ReminderItem parent) =>
        Target(parent.SourceId)?.Account.Batch?.Tasks.Where(t => t.ParentId == parent.Id &&
            t.SourceId == parent.SourceId).ToArray() ?? [];

    internal string? Section(ReminderItem item)
    {
        if (Target(item.SourceId) is not { } target) return null;
        return item.SectionId != null ? target.List.Sections.FirstOrDefault(s => s.Id == item.SectionId)?.Name :
            target.Account.Saved?.Sections.GetValueOrDefault(item.Id);
    }

    internal async Task SetActiveAsync(bool active)
    {
        if (Active == active) return;
        if (!active)
        {
            var previous = lifetime;
            lifetime = null;
            refresh.Stop();
            previous!.Cancel();
            previous.Dispose();
            foreach (var a in Accounts)
            {
                a.Batch = null;
                a.Saved = null;
                a.Error = null;
                a.LastRead = null;
            }
            Publish();
            return;
        }
        lifetime = new();
        foreach (var a in Accounts)
        {
            try { a.Saved = store.LoadReminders(a.Region); }
            catch (Exception ex) when (App.IsStorageError(ex)) { a.Error = "storage"; }
        }
        refresh.Start();
        await RefreshSavedAsync(true);
    }

    private Task RefreshSavedAsync(bool startup)
    {
        async Task Pull(ReminderAccount account)
        {
            try { await RefreshAsync(account); }
            catch (Exception e) when (e is OperationCanceledException or ReminderException) { }
        }
        return Task.WhenAll(Accounts.Where(a => a.Saved != null && (startup || !a.Busy && a.Saved.Refresh &&
            a.Error is not ("expired" or "identity" or "region" or "storage" or "terms" or "locked" or "version" or "consent" or "blocked")))
            .Select(Pull));
    }

    internal Task RefreshSourceAsync(AccessSource source, CancellationToken token)
    {
        var account = Target(source.Id)?.Account;
        if (account?.Live != true) throw new ChangeRejected("FORBIDDEN");
        // A single request refreshes every list for this owner.
        return account.LastRead > source.LastRead ? Task.CompletedTask : RefreshAsync(account, token);
    }

    internal Task RefreshAsync(ReminderAccount a, CancellationToken token = default) =>
        ExchangeAsync(a, null, null, null, token);

    internal Task ConnectAsync(ReminderRequest login, Func<bool, string?>? challenge, CancellationToken token) =>
        login.Mode is "import" or "login"
            ? ExchangeAsync(Account(login.Region), login, null, challenge, token)
            : throw new ReminderException("input");

    internal Task<ReminderBatch> SaveAsync(ReminderChange change, CancellationToken token)
    {
        var target = Target(change.SourceId);
        if (target?.Writable != true) throw new ReminderException("readonly");
        return ExchangeAsync(target.Account, null, change, null, token);
    }

    private void CheckChange(ReminderAccount a, ReminderChange change)
    {
        if (Target(change.SourceId) is not { Writable: true } target || target.Account != a)
            throw new ReminderException("readonly");
        if (change.Action != "create")
        {
            if (change.Id == null || Item(change.Id) is not { Editable: true } item ||
                item.SourceId != change.SourceId || item.Version != change.Version)
                throw new ReminderException("conflict");
        }
        if (change.ParentId is { } parent && (Item(parent) is not { Editable: true } p ||
            p.SourceId != change.SourceId || p.Version != change.ParentVersion))
            throw new ReminderException("conflict");
        if (change.Patch?.TryGetValue("destination", out var other) == true &&
            (other is not string id || Target(id) is not { Writable: true } destination || destination.Account != a))
            throw new ReminderException("target");
    }

    private async Task<ReminderBatch> ExchangeAsync(ReminderAccount a, ReminderRequest? login, ReminderChange? change,
        Func<bool, string?>? challenge, CancellationToken token)
    {
        var owner = lifetime ?? throw new OperationCanceledException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, token);
        var ct = linked.Token;
        await a.Gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (change != null) CheckChange(a, change);
            if (a.Saved == null && Saved(a)) throw new ReminderException("storage");
            if (a.Saved == null && login == null) throw new ReminderException("missing");
            var request = login ?? new ReminderRequest(change == null ? "read" : "write", a.Region,
                a.Saved!.Account, a.Saved.Session, Change: change);
            a.Busy = true;
            a.Writing = change != null;
            StatusChanged?.Invoke();
            try
            {
                var result = await client.RunAsync(request, challenge, ct);
                ct.ThrowIfCancellationRequested();
                if (a.Saved != null && a.Saved.Account != result.Account) throw new ReminderException("identity");
                var ids = result.Lists.Select(l => l.Id).ToHashSet();
                var tasks = result.Tasks.Where(t => t.SectionId == null).Select(t => t.Id).ToHashSet();
                if (change?.Id is { } id && (change.Patch?.ContainsKey("section") == true ||
                    change.Patch?.ContainsKey("destination") == true)) tasks.Remove(id);
                var settings = new SavedReminders(a.Region, result.Account, result.Session,
                    a.Saved?.Visible.Where(ids.Contains).ToArray() ?? ids.ToArray(), a.Saved?.Refresh ?? true,
                    a.Saved?.Sections.Where(p => tasks.Contains(p.Key)).ToDictionary() ?? []);
                try { store.SaveReminders(settings); }
                catch (Exception ex) when (App.IsStorageError(ex))
                {
                    throw new ReminderException(change != null ? "uncertain" : "storage");
                }
                a.Saved = settings;
                a.Batch = result;
                a.LastRead = DateTimeOffset.UtcNow;
                a.Error = null;
                Publish();
                return result;
            }
            catch (ReminderException ex)
            {
                if (owner != lifetime) throw new OperationCanceledException();
                // A rejected replacement login cannot detach a working account. An
                // uncertain write blocks further edits and sharing until a fresh read.
                if (login == null && (change == null || ex.Code is "uncertain" or "conflict" or "expired"
                    or "identity" or "region" or "storage" or "network" or "incomplete" or "version" or "consent" or "blocked"))
                {
                    a.Error = ex.Code;
                    if (ex.Code is "expired" or "identity" or "region" or "locked")
                    {
                        a.Batch = null;
                        a.LastRead = null;
                    }
                    Publish();
                }
                throw;
            }
        }
        finally
        {
            a.Busy = a.Writing = false;
            a.Gate.Release();
            StatusChanged?.Invoke();
        }
    }

    internal void Select(ReminderAccount account, string[] visible, bool autoRefresh)
    {
        if (!Active || account.Busy || account.Saved == null || account.Batch == null ||
            visible.Any(id => !account.Batch.Lists.Any(l => l.Id == id))) throw new ReminderException("target");
        Update(account, account.Saved with { Visible = visible, Refresh = autoRefresh });
    }

    // Compatibility for existing local sections. Never silently upload those names.
    internal void SetLocalSection(ReminderItem item, string? name)
    {
        var a = Target(item.SourceId)?.Account;
        if (a?.Saved == null || a.Busy || Item(item.Id)?.SourceId != item.SourceId) throw new ReminderException("target");
        var sections = new Dictionary<string, string>(a.Saved.Sections);
        if (string.IsNullOrWhiteSpace(name)) sections.Remove(item.Id);
        else sections[item.Id] = name.Trim();
        Update(a, a.Saved with { Sections = sections });
    }

    private void Update(ReminderAccount account, SavedReminders changed)
    {
        try { store.SaveReminders(changed); }
        catch (Exception ex) when (App.IsStorageError(ex)) { throw new ReminderException("storage"); }
        account.Saved = changed;
        Publish();
    }

    internal void Forget(ReminderAccount account)
    {
        if (account.Busy || !Active) throw new ReminderException("busy");
        try { store.ForgetReminders(account.Region); }
        catch (Exception ex) when (App.IsStorageError(ex)) { throw new ReminderException("storage"); }
        account.Saved = null;
        account.Batch = null;
        account.LastRead = null;
        account.Error = null;
        Publish();
    }

    private void Publish()
    {
        var lists = Targets.ToDictionary(t => t.List.Id, t => t.Label);
        displayed = Accounts.SelectMany(a => a.Batch?.Tasks ?? []).Where(t => lists.ContainsKey(t.SourceId))
            .ToDictionary(t => t.Id);
        var tasks = displayed.Values.Select(t => new Todo(t.Id, t.Title, t.DueDate, t.Completed,
                List: lists[t.SourceId], Notes: t.Notes, RemindAt: t.Time, SourceId: t.SourceId,
                Priority: t.Priority switch { 1 => TaskPriority.High, 5 => TaskPriority.Normal, 9 => TaskPriority.Low, _ => null },
                CreatedAt: t.CreatedAt?.LocalDateTime, Flagged: t.Flagged, Urgent: t.Urgent, IsReminder: true)
                { ReminderVersion = t.Version });
        book.DisplayReminders(tasks, lists, Accounts.Min(a => a.LastRead));
        if (Active) permissions.Restore();
        else permissions.Scope.Revoke(SourceKind.Reminders);
        Changed?.Invoke();
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        refresh.Stop();
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
    }
}
