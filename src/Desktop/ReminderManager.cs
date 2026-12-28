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
    internal ReminderBatch? Projected { get; set; }
    internal ReminderBatch? View => Projected ?? Batch;
    internal bool VisibleInView(string id) => Visible(id) ||
        Saved is { HideAll: false } && Projected != null && !Batch!.Lists.Any(l => l.Id == id) &&
        Projected.Lists.Any(l => l.Id == id);
    internal DateTimeOffset? LastRead { get; set; }
    internal DateTimeOffset? CatalogRead { get; set; }
    internal string? Error { get; set; }
    internal string? DavIssue { get; set; }
    internal string? LoginName => Saved?.LoginName;
    internal bool Busy { get; set; }
    internal bool Writing { get; set; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal bool Live => Batch != null && Saved != null && Error == null;
    internal bool CanStage => Batch != null && Saved != null && Batch.Account == Saved.Account &&
        Error is null or "network" or "cloud" or "service" or "rate";
    internal bool CanManage => CanStage && Batch!.Backend == "cloudkit" && !Saved!.HideAll;
    internal bool Visible(string id) => Saved?.Visible.Contains(id) == true;
    internal string Label(ReminderList list) => $"{ListName(list)} · iCloud {Name}";

    internal string ListName(ReminderList list)
    {
        var same = View?.Lists.Where(l => l.Name == list.Name).ToArray() ?? [];
        var suffix = same.Length > 1 ? $" ({Array.IndexOf(same, list) + 1})" : "";
        return list.Name + suffix;
    }
}

internal sealed record ReminderTarget(ReminderAccount Account, ReminderList List)
{
    public string Name => List.Name;
    internal string Label => Account.Label(List);
    internal bool Writable => Account.CanStage && Account.Batch!.Backend is "cloudkit" or "caldav" && List.Writable && Account.VisibleInView(List.Id);
    public override string ToString() => Name;
}

// All state changes run on the desktop dispatcher. Keep the two sessions independent.
// A complete snapshot replaces one account; a failed refresh never erases the other one.
internal sealed partial class ReminderManager : IDisposable
{
    private readonly CalendarBook book;
    private readonly SavedConnections store;
    private readonly AccountPermissions permissions;
    private readonly IRemindersClient client;
    private readonly LegacyReminderClient legacy;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMinutes(3) };
    private CancellationTokenSource? lifetime;
    private Dictionary<string, ReminderItem> displayed = [];
    internal ReminderAccount[] Accounts { get; } = [new("US"), new("CN")];
    internal bool Installed => client.Installed;
    internal NotesSync? Notes { get; set; }
    internal SyncWarnings? Warnings { get; set; }
    internal ReminderDelivery? Delivery { get; private set; }

    internal ReminderDelivery EnableDelivery(SemaphoreSlim gate, Func<string, CancellationToken, Task<bool>> undo) =>
        Delivery ??= new(this, store, gate, undo);
    internal bool CanReadNotes => client is INotesClient && Installed && Active;

    internal async Task<CloudNotesResult> NotesAsync(ReminderAccount account, string identity, NotesQuery query,
        CancellationToken token)
    {
        if (client is not INotesClient notes || !Accounts.Contains(account)) throw new ReminderException("target");
        var owner = lifetime ?? throw new OperationCanceledException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, owner.Token);
        await account.Gate.WaitAsync(stop.Token);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (!account.Live || account.Saved is not { } saved || saved.Account != identity ||
                account.Batch?.Account != identity) throw new ReminderException("identity");
            account.Busy = true;
            account.Writing = query.Mutation;
            StatusChanged?.Invoke();
            var result = await notes.RunNotesAsync(account.Region, identity, saved.Session, query, stop.Token);
            if (stop.IsCancellationRequested || lifetime != owner || account.Saved?.Account != identity ||
                result.Account != identity)
                throw new ReminderException(query.Mutation ? "uncertain" : "identity");
            return result;
        }
        finally
        {
            account.Busy = account.Writing = false;
            account.Gate.Release();
            StatusChanged?.Invoke();
        }
    }
    internal bool Active => lifetime != null;
    internal bool Writing => Accounts.Any(a => a.Writing);
    internal event Action? Changed;
    internal event Action? StatusChanged;
    internal ReminderAccount Account(string region) => Accounts.Single(s => s.Region == region);
    internal bool Saved(ReminderAccount account) => store.HasReminders(account.Region);

    internal ReminderManager(CalendarBook book, SavedConnections store, AccountPermissions permissions,
        IRemindersClient client, LegacyReminderClient? legacy = null)
    {
        this.book = book;
        this.store = store;
        this.permissions = permissions;
        this.client = client;
        this.legacy = legacy ?? new();
        refresh.Tick += async (_, _) => await RefreshSavedAsync(false);
    }

    internal IEnumerable<ReminderTarget> Targets => Accounts.SelectMany(a =>
        (a.View?.Lists ?? []).Where(l => a.VisibleInView(l.Id)).Select(l => new ReminderTarget(a, l)));

    internal bool MultipleAccounts => Accounts.Count(a => a.Saved?.Visible.Length > 0) > 1;
    internal string DisplayList(string sourceId, string fallback) => Target(sourceId) is { } target
        ? target.Account.ListName(target.List) + (MultipleAccounts ? target.Account.Region == "CN" ? " · 大陆" : " · 美国" : "")
        : fallback;

    internal ReminderTarget? Target(string? sourceId) => Targets.FirstOrDefault(t => t.List.Id == sourceId);

    internal ReminderItem? Item(string id) => displayed.GetValueOrDefault(id);

    internal ReminderItem[] Children(ReminderItem parent) =>
        Target(parent.SourceId)?.Account.View?.Tasks.Where(t => t.ParentId == parent.Id &&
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
            Notes?.Suspend();
            Delivery?.Suspend();
            previous!.Cancel();
            previous.Dispose();
            foreach (var a in Accounts)
            {
                a.Batch = null;
                a.Saved = null;
                a.Error = a.DavIssue = null;
                a.CatalogRead = a.LastRead = null;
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

    internal Task RefreshAllAsync() => Active ? RefreshSavedAsync(false, manual: true) : Task.CompletedTask;

    private Task RefreshSavedAsync(bool startup, bool manual = false)
    {
        async Task Pull(ReminderAccount account)
        {
            try { await RefreshAsync(account); }
            catch (Exception e) when (e is OperationCanceledException or ReminderException) { }
        }
        async Task RefreshOwner(ReminderAccount account)
        {
            if (startup || manual || !account.Busy && account.Saved?.Refresh == true &&
                account.Error is not ("expired" or "identity" or "region" or "storage" or "terms" or "locked" or "version" or "consent" or "blocked"))
                await Pull(account);
            var pending = Delivery?.DrainAsync(account) ?? Task.CompletedTask;
            if (Notes != null) await Notes.RefreshAsync(account, manual);
            await pending;
        }
        return Task.WhenAll(Accounts.Where(a => a.Saved != null).Select(RefreshOwner));
    }

    internal Task RefreshSourceAsync(AccessSource source, CancellationToken token)
    {
        if (source.Kind == SourceKind.Notes)
        {
            if (Notes == null || !CanReadNotes ||
                !permissions.Scope.Granted.Any(s => s.Kind == source.Kind && s.Id == source.Id) ||
                Accounts.SingleOrDefault(a => a.Live && NotesAutomation.SourceId(a) == source.Id) is not { } owner)
                throw new ChangeRejected("FORBIDDEN");
            return Notes.RefreshCatalogAsync(owner, token);
        }
        var account = VerifyAccess(source, write: false);
        // A single request refreshes every list for this owner.
        return account.LastRead > source.LastRead ? Task.CompletedTask :
            ExchangeAsync(account, null, null, null, token, authorize: () =>
            {
                if (VerifyAccess(source, write: false) != account) throw new ChangeRejected("FORBIDDEN");
            });
    }

    internal Task RefreshAsync(ReminderAccount a, CancellationToken token = default) =>
        ExchangeAsync(a, null, null, null, token);

    internal Task ConnectAsync(ReminderRequest login, Func<bool, string?>? challenge, CancellationToken token) =>
        login.Mode is "import" or "login"
            ? ExchangeAsync(Account(login.Region), login, null, challenge, token)
            : throw new ReminderException("input");

    // Match for presentation and a one-time copy on enrollment of a legacy account. A
    // calendar connection never owns, refreshes or revokes a Reminders session.
    private SavedICloud[] Calendars()
    {
        try { return store.LoadAccounts(); }
        catch (Exception e) when (App.IsStorageError(e)) { return []; }
    }

    private static bool SameName(ReminderAccount a, SavedICloud c) =>
        !string.IsNullOrWhiteSpace(a.LoginName) &&
        string.Equals(a.LoginName.Trim(), c.Account.Trim(), StringComparison.OrdinalIgnoreCase);

    internal ReminderAccount? DefaultNotesAccount =>
        DisplayOrder().FirstOrDefault(a => a.Account.Saved != null).Account;

    internal (ReminderAccount Account, int Number, string? Login)[] DisplayOrder()
    {
        var calendars = Calendars();
        var numbers = new Dictionary<ReminderAccount, int>();
        foreach (var a in Accounts)
        {
            int i = Array.FindIndex(calendars, c => SameName(a, c));
            if (i >= 0) numbers[a] = i + 1;
        }
        int next = calendars.Length + 1;
        foreach (var a in Accounts.Where(a => !numbers.ContainsKey(a))) numbers[a] = next++;
        return Accounts.Select(a => (Account: a, Number: numbers[a],
                Login: numbers[a] <= calendars.Length ? calendars[numbers[a] - 1].Account.Trim() : a.LoginName))
            .OrderBy(pair => pair.Number).ToArray();
    }

    private SavedICloud? MatchingLogin(ReminderAccount a) =>
        Calendars().FirstOrDefault(c => SameName(a, c) && c.Mainland == (a.Region == "CN"));

    internal bool CanUseCalendarLogin(ReminderAccount a) => MatchingLogin(a) != null;

    internal Task EnableEditingAsync(ReminderAccount a, string? appPassword, CancellationToken token)
    {
        if (!a.Live || a.Batch?.Backend is not ("legacy" or "caldav") || a.LoginName == null)
            throw new ReminderException("target");
        var password = appPassword ?? MatchingLogin(a)?.Password;
        if (string.IsNullOrWhiteSpace(password)) throw new ReminderException("davPassword");
        return ExchangeAsync(a, null, null, null, token, new ReminderLogin(a.LoginName, password));
    }

    private ReminderTarget? VerifiedTarget(string id) => Accounts.SelectMany(a =>
        (a.Batch?.Lists ?? []).Where(l => l.Id == id && a.Visible(id)).Select(l => new ReminderTarget(a, l))).SingleOrDefault();

    internal Task<ReminderBatch> SaveAsync(ReminderChange change, CancellationToken token) =>
        SendAsync(change, token, null);

    internal Task<ReminderBatch> SendAsync(ReminderChange change, CancellationToken token, ReminderAccount? expected)
    {
        if (change.Action == "createList")
        {
            var owner = Accounts.SingleOrDefault(a => a.Saved?.Account == change.SourceId);
            if (owner?.CanManage != true || !owner.Live) throw new ReminderException("readonly");
            if (expected != null && owner != expected) throw new ReminderException("identity");
            return ExchangeAsync(owner, null, change, null, token, deferDisplay: expected != null);
        }
        var target = VerifiedTarget(change.SourceId);
        if (target?.Writable != true || !target.Account.Live) throw new ReminderException("readonly");
        if (expected != null && target.Account != expected) throw new ReminderException("identity");
        return ExchangeAsync(target.Account, null, change, null, token, deferDisplay: expected != null);
    }

    internal void CheckChange(ReminderAccount a, ReminderChange change, bool preview = false)
    {
        if (!preview && !a.Live) throw new ReminderException("readonly");
        ReminderTarget? Target(string id) => preview ? this.Target(id) : VerifiedTarget(id);
        ReminderItem? Item(string id) => preview ? this.Item(id) : a.Batch?.Tasks.SingleOrDefault(t => t.Id == id);
        if (change.IsCatalog)
        {
            if (!a.CanManage) throw new ReminderException("readonly");
            if (change.Action == "createList")
            {
                if (change.SourceId != a.Saved!.Account) throw new ReminderException("identity");
                return;
            }
            if (Target(change.SourceId) is not { Writable: true } selected || selected.Account != a ||
                change.Version == null || change.Version != selected.List.Version) throw new ReminderException("conflict");
            if (change.Action == "createSection" && !selected.List.SectionsLoaded) throw new ReminderException("sections");
            if (change.Action == "deleteList" && (preview ? a.View : a.Batch)!.Lists.Length < 2) throw new ReminderException("lastList");
            return;
        }
        if (Target(change.SourceId) is not { Writable: true } target || target.Account != a)
            throw new ReminderException("readonly");
        if (change.Action != "create")
        {
            if (change.Id == null || Item(change.Id) is not { Editable: true } item ||
                item.SourceId != change.SourceId || item.Version != change.Version)
                throw new ReminderException("conflict");
        }
        if (a.Batch?.Backend == "caldav" && (change.ParentId != null || change.Patch?.ContainsKey("destination") == true))
            throw new ReminderException("target");
        if (change.ParentId is { } parent && (Item(parent) is not { Editable: true } p ||
            p.SourceId != change.SourceId || p.Version != change.ParentVersion))
            throw new ReminderException("conflict");
        if (change.Patch?.TryGetValue("destination", out var other) == true &&
            (other is not string id || Target(id) is not { Writable: true } destination || destination.Account != a))
            throw new ReminderException("target");
    }

    private async Task<ReminderBatch> ExchangeAsync(ReminderAccount a, ReminderRequest? login, ReminderChange? change,
        Func<bool, string?>? challenge, CancellationToken token, ReminderLogin? enable = null,
        Action? authorize = null, Action<ReminderBatch>? verifyResult = null, bool deferDisplay = false)
    {
        var owner = lifetime ?? throw new OperationCanceledException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, token);
        var ct = linked.Token;
        await a.Gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (authorize != null) authorize();
            else if (change != null) CheckChange(a, change);
            if (a.Saved == null && Saved(a)) throw new ReminderException("storage");
            if (a.Saved == null && login == null) throw new ReminderException("missing");
            bool davWrite = change != null && a.Batch?.Backend == "caldav";
            // The Python worker can only read legacy reminders. The App-specific
            // password remains in this process and is never part of its request.
            var cloudChange = davWrite ? null : change;
            var request = login ?? new ReminderRequest(cloudChange == null ? "read" : "write", a.Region,
                a.Saved!.Account, a.Saved.Session, Change: cloudChange);
            a.Busy = true;
            a.Writing = change != null;
            StatusChanged?.Invoke();
            try
            {
                authorize?.Invoke();
                var result = await client.RunAsync(request, challenge, ct);
                ct.ThrowIfCancellationRequested();
                if (a.Saved != null && a.Saved.Account != result.Account) throw new ReminderException("identity");
                var davLogin = enable ?? (a.Saved is { LoginName: { } name, DavPassword: { } secret }
                    ? new ReminderLogin(name, secret) : null);
                if (login != null && result.Backend == "legacy" && davLogin == null && result.LoginName is { } verified &&
                    Calendars().FirstOrDefault(c => c.Mainland == (a.Region == "CN") &&
                        string.Equals(c.Account.Trim(), verified.Trim(), StringComparison.OrdinalIgnoreCase)) is { } match)
                    davLogin = new ReminderLogin(verified, match.Password);
                if ((davWrite || enable != null) && (result.Backend != "legacy" || davLogin == null))
                    throw new ReminderException("conflict");
                string? davIssue = null;
                if (result.Backend == "legacy" && davLogin != null)
                {
                    try
                    {
                        if (a.DavIssue == "davPassword" && enable == null && login == null && !davWrite)
                            throw new ReminderException("davPassword");
                        authorize?.Invoke();
                        result = await legacy.RunAsync(result, a.Region, davLogin, change, ct);
                        if (enable != null && !result.Lists.Any(l => l.Writable)) throw new ReminderException("readonly");
                    }
                    catch (ReminderException ex) when (change == null && enable == null)
                    {
                        // Keep read-only access to the verified legacy service when CalDAV is unavailable.
                        davIssue = ex.Code;
                    }
                }
                ct.ThrowIfCancellationRequested();
                verifyResult?.Invoke(result);
                var ids = result.Lists.Select(l => l.Id).ToHashSet();
                var tasks = result.Tasks.Where(t => t.SectionId == null).Select(t => t.Id).ToHashSet();
                if (change?.Id is { } id && (change.Patch?.ContainsKey("section") == true ||
                    change.Patch?.ContainsKey("destination") == true)) tasks.Remove(id);
                // Preserve old visibility choices on migration. Future lists follow the account,
                // even with exceptions, unless the user has explicitly hidden the whole account.
                var hideAll = a.Saved is { HideAll: true } or { Hidden: null, Visible.Length: 0 };
                var hidden = a.Saved == null ? [] : a.Saved.Hidden ?? ids.Except(a.Saved.Visible).ToArray();
                if (change?.Action == "createList") hidden = hidden.Where(id => id != result.ChangedId).ToArray();
                var settings = new SavedReminders(a.Region, result.Account, result.Session,
                    hideAll ? [] : ids.Except(hidden).ToArray(), a.Saved?.Refresh ?? true,
                    a.Saved?.Sections.Where(p => tasks.Contains(p.Key)).ToDictionary() ?? [],
                    result.LoginName?.Trim(), result.Backend == "cloudkit" || davIssue == "identity" || davIssue == "davPassword" && login != null ? null : davLogin?.Password,
                    hidden, hideAll);
                try { store.SaveReminders(settings); }
                catch (Exception ex) when (App.IsStorageError(ex))
                {
                    throw new ReminderException(change != null ? "uncertain" : "storage");
                }
                if (a.Saved?.Account != result.Account) a.CatalogRead = null;
                a.Saved = settings;
                a.Batch = result;
                a.LastRead = DateTimeOffset.UtcNow;
                a.Error = null;
                a.DavIssue = davIssue;
                if (change == null) Warnings?.Success("reminders:read:" + a.Region);
                if (!deferDisplay) Publish();
                return result;
            }
            catch (ReminderException ex)
            {
                if (owner != lifetime) throw new OperationCanceledException();
                // A rejected replacement login cannot detach a working account. An
                // uncertain write blocks further edits and sharing until a fresh read.
                if (login == null && enable == null && (change == null || ex.Code is "uncertain" or "conflict" or "expired"
                    or "identity" or "region" or "storage" or "network" or "davPassword" or "davList" or "incomplete" or "version" or "consent" or "blocked"))
                {
                    if (change == null) Warnings?.Failed("reminders:read:" + a.Region, "提醒事项");
                    a.Error = ex.Code;
                    if (ex.Code is "expired" or "identity" or "region" or "locked")
                    {
                        a.Batch = null;
                        a.CatalogRead = a.LastRead = null;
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
        Update(account, account.Saved with { Visible = visible, Refresh = autoRefresh,
            Hidden = account.Batch.Lists.Select(l => l.Id).Except(visible).ToArray(), HideAll = visible.Length == 0 });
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
        Delivery?.Disconnect(account);
        try { store.ForgetReminders(account.Region); }
        catch (Exception ex) when (App.IsStorageError(ex)) { throw new ReminderException("storage"); }
        account.Saved = null;
        account.Batch = null;
        account.CatalogRead = account.LastRead = null;
        account.Error = account.DavIssue = null;
        Publish();
    }

    internal void Publish(bool preview = false)
    {
        foreach (var a in Accounts) a.Projected = Delivery?.Preview(a);
        var lists = Targets.ToDictionary(t => t.List.Id, t => t.Label);
        displayed = Accounts.SelectMany(a => a.View?.Tasks ?? []).Where(t => lists.ContainsKey(t.SourceId))
            .ToDictionary(t => t.Id);
        var tasks = displayed.Values.Select(t => Project(t, lists[t.SourceId]));
        if (!preview) IndexAutomation();
        book.DisplayReminders(tasks, lists, Accounts.Min(a => a.LastRead));
        if (!preview && Active) permissions.Restore();
        else if (!Active)
        {
            permissions.Scope.Revoke(SourceKind.Reminders);
            permissions.Scope.Revoke(SourceKind.Notes);
        }
        Changed?.Invoke();
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        refresh.Stop();
        Notes?.Suspend();
        Delivery?.Suspend();
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
    }
}
