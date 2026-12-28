using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// UI edits are committed to the encrypted outbox before becoming visible.
// A read of the account never acknowledges a create by text or by list name.
internal sealed class ReminderDelivery(ReminderManager manager, SavedConnections store,
    SemaphoreSlim desktop, Func<string, CancellationToken, Task<bool>> undo)
{
    private readonly Dictionary<string, PendingReminder[]> queues = [];
    private readonly Dictionary<string, Task> running = [];
    private readonly Dictionary<string, Task<bool>> decisions = [];
    private readonly HashSet<string> badStorage = [];
    private readonly Dictionary<string, string> resolved = [];
    internal string? Resolve(string? key) => key != null && resolved.TryGetValue(key, out var id) ? id : key;
    private CancellationTokenSource lifetime = new();
    internal Func<int, CancellationToken, Task> Delay { get; set; } = Task.Delay;
    internal event Action<PendingReminder, ReminderBatch>? Accepted;
    internal string? Revision(string? key) => key == null ? null : resolved.GetValueOrDefault(key + ":v", key);
    internal string? Pending => running.Keys.FirstOrDefault();
    internal IEnumerable<PendingReminder> Reviews => queues.Values.SelectMany(q => q).Where(q => q.Problem != null);

    internal bool HasUnsent(string owner) => Read(owner).Length > 0 || badStorage.Contains(owner);

    private PendingReminder[] Read(string owner)
    {
        if (queues.TryGetValue(owner, out var cached)) return cached;
        try
        {
            var records = store.LoadReminderQueue(owner);
            badStorage.Remove(owner);
            return queues[owner] = records;
        }
        catch (Exception ex) when (App.IsStorageError(ex))
        {
            badStorage.Add(owner);
            manager.Warnings?.Failed("reminder:store:" + owner, "提醒事项存档");
            return [];
        }
    }

    private void Put(string owner, PendingReminder[] next)
    {
        if (badStorage.Contains(owner)) throw new ReminderException("storage");
        try
        {
            store.SaveReminderQueue(owner, next);
            queues[owner] = next;
            manager.Warnings?.Success("reminder:store:" + owner);
        }
        catch (Exception ex) when (App.IsStorageError(ex)) { throw new ReminderException("storage"); }
    }

    internal void Suspend()
    {
        var previous = lifetime;
        lifetime = new();
        previous.Cancel();
        previous.Dispose();
        queues.Clear();
        decisions.Clear();
        running.Clear();
        badStorage.Clear();
        resolved.Clear();
    }

    internal void Disconnect(ReminderAccount account)
    {
        if (account.Saved?.Account is not { } owner) return;
        var queue = Read(owner);
        if (badStorage.Contains(owner)) throw new ReminderException("storage");
        if (queue.Length > 0)
            Put(owner, queue.Select(q => q with { Problem = q.Problem ?? "identity" }).ToArray());
        queues.Remove(owner);
    }

    internal void Dismiss(PendingReminder entry)
    {
        if (entry.Problem == null || !Reviews.Contains(entry)) return;
        Put(entry.Account, Read(entry.Account).Where(c => c.Key != entry.Key).ToArray());
        manager.Publish(preview: true);
    }

    internal ReminderBatch? Preview(ReminderAccount account)
    {
        if (account.Saved is not { } saved || account.Batch is not { } verified || saved.Account != verified.Account)
            return null;
        var edits = Read(saved.Account).Where(e => e.Problem == null && e.Backend == verified.Backend &&
            e.Region == account.Region).ToArray();
        if (edits.Length == 0) return null;
        var lists = verified.Lists.ToDictionary(l => l.Id);
        var tasks = verified.Tasks.ToDictionary(t => t.Id);
        foreach (var edit in edits) edit.Apply(lists, tasks, verified.CanUrgent);
        var last = edits[^1];
        return new()
        {
            Account = saved.Account, Session = verified.Session, Backend = verified.Backend, CanUrgent = verified.CanUrgent,
            Lists = [.. lists.Values], Tasks = [.. tasks.Values],
            ChangedId = last.Change.Action is "renameList" or "deleteList" ? last.Change.SourceId : last.ItemId
        };
    }

    internal ReminderBatch Stage(ReminderChange change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var account = change.Action == "createList" ? manager.Accounts.SingleOrDefault(a => a.Saved?.Account == change.SourceId) :
            manager.Target(change.SourceId)?.Account;
        if (!manager.Active || account is not { CanStage: true, Saved.Account: { } owner, Batch: { } batch } || batch.Account != owner)
            throw new ReminderException("readonly");
        manager.CheckChange(account, change, preview: true);
        var entry = new PendingReminder(Guid.NewGuid().ToString("N"), account.Region, owner, batch.Backend, change,
            DateTimeOffset.Now, change.Id == null ? null : manager.Item(change.Id));
        if (!entry.Valid) throw new ReminderException("input");
        Put(owner, [.. Read(owner), entry]);
        if (entry.Removing)
        {
            var decision = DecideAsync(entry, lifetime.Token);
            if (Read(owner).Contains(entry)) decisions[entry.Key] = decision;
        }
        manager.Publish(preview: true);
        var result = account.View!;
        _ = DrainAsync(account);
        return result;
    }

    private async Task<bool> DecideAsync(PendingReminder entry, CancellationToken token)
    {
        try
        {
            if (await undo("提醒事项", token)) return true;
            token.ThrowIfCancellationRequested();
            if (Read(entry.Account).Any(c => c.Key == entry.Key && c.Problem == null && !c.Sent))
            {
                Put(entry.Account, Read(entry.Account).Where(c => c.Key != entry.Key).ToArray());
                manager.Publish(preview: true);
            }
        }
        catch (OperationCanceledException) { }
        catch (ReminderException) { manager.Warnings?.Failed("reminder:store:" + entry.Account, "提醒事项存档"); }
        return false;
    }

    internal Task DrainAsync(ReminderAccount account)
    {
        if (!manager.Active || account.Saved?.Account is not { } owner || account.Batch?.Account != owner)
            return Task.CompletedTask;
        if (running.TryGetValue(owner, out var busy)) return busy;
        if (!Read(owner).Any(c => c.Problem == null)) return Task.CompletedTask;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running.Add(owner, done.Task);
        _ = RunAsync(account, owner, done, lifetime.Token);
        return done.Task;
    }

    private bool Same(ReminderAccount account, string owner) =>
        manager.Active && account.Saved?.Account == owner && account.Batch?.Account == owner;

    private async Task RunAsync(ReminderAccount account, string owner, TaskCompletionSource done, CancellationToken token)
    {
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            while (!token.IsCancellationRequested && Same(account, owner) &&
                Read(owner).FirstOrDefault(c => c.Problem == null) is { } first)
            {
                if (first.Removing && !first.Sent)
                {
                    if (!decisions.TryGetValue(first.Key, out var decision) && first.Created > DateTimeOffset.UtcNow.AddSeconds(-10))
                        decisions[first.Key] = decision = DecideAsync(first, token);
                    bool proceed = decision == null || await decision;
                    token.ThrowIfCancellationRequested();
                    if (!Read(owner).Contains(first)) { decisions.Remove(first.Key); continue; }
                    if (!proceed) break;
                }
                if (!await DeliverAsync(account, first, token)) break;
                decisions.Remove(first.Key);
            }
        }
        catch (OperationCanceledException) { }
        catch (ReminderException) { manager.Warnings?.Failed("reminder:store:" + owner, "提醒事项存档"); }
        finally
        {
            if (running.GetValueOrDefault(owner) == done.Task) running.Remove(owner);
            done.TrySetResult();
        }
    }

    private static bool Retryable(string? code) => code is null or "busy" or "network" or "cloud" or "service" or "rate";

    private async Task<bool> DeliverAsync(ReminderAccount account, PendingReminder first, CancellationToken token)
    {
        var owner = first.Account;
        var key = "reminder:write:" + first.Key;
        string? reason = first.Sent ? "uncertain" : null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Delay(reason == "rate" ? 60000 : 2500 * attempt, token);
            token.ThrowIfCancellationRequested();
            if (!Same(account, owner)) return false;
            var entry = Read(owner).FirstOrDefault(c => c.Key == first.Key && c.Problem == null);
            if (entry == null) return true;
            bool verify = entry.Sent || !Retryable(reason);
            ReminderBatch? result = null;
            try
            {
                if (entry.Backend != account.Batch!.Backend || entry.Region != account.Region)
                    throw new ReminderException("identity");
                if (verify || !account.Live || attempt > 0)
                {
                    await manager.RefreshAsync(account, token);
                    token.ThrowIfCancellationRequested();
                    if (!Same(account, owner)) return false;
                    if (entry.ProvenBy(account.Batch!))
                    {
                        // The authoritative refresh has no ChangedId. Supply
                        // the exact ID for dependent edits only after proof.
                        var current = account.Batch!;
                        result = new() { Account = owner, Session = current.Session, Backend = current.Backend,
                            Lists = current.Lists, Tasks = current.Tasks, ChangedId = entry.Change.Id ?? entry.Change.SourceId };
                    }
                }
                if (!verify && result == null)
                {
                    await desktop.WaitAsync(token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Same(account, owner) || account.Batch!.Backend != entry.Backend ||
                            !Read(owner).Contains(entry)) return false;
                        manager.CheckChange(account, entry.Change);
                        Mark(entry, true);
                        result = await manager.SendAsync(entry.Change, token, account);
                    }
                    finally { desktop.Release(); }
                }
            }
            catch (ReminderException ex)
            {
                token.ThrowIfCancellationRequested();
                if (ex.Code == "storage") throw;
                if (!verify)
                {
                    reason = ex.Code;
                    if (reason != "uncertain") Mark(entry, false);
                }
            }
            token.ThrowIfCancellationRequested();
            if (result != null)
            {
                Put(owner, Read(owner).Where(c => c.Key != first.Key).Select(c => c.Rebase(entry, result)).ToArray());
                if (result.ChangedId is { } actual)
                {
                    if (entry.Change.Action is "create" or "createList") resolved[entry.Key] = actual;
                    if (result.Tasks.SingleOrDefault(t => t.Id == actual) is { } item) resolved[entry.Key + ":v"] = item.Version;
                    while (resolved.Count > 1024) resolved.Remove(resolved.Keys.First());
                }
                manager.Warnings?.Success(key);
                Accepted?.Invoke(entry, result);
                manager.Publish();
                return true;
            }
            manager.Warnings?.Failed(key, "提醒事项");
        }
        if (Retryable(reason) || reason is "expired" or "consent") return false;
        var blocked = new List<PendingReminder> { first };
        var queue = Read(owner).Select(entry =>
        {
            if (entry.Key == first.Key) return entry with { Problem = reason ?? "uncertain" };
            if (!blocked.Any(entry.DependsOn)) return entry;
            blocked.Add(entry);
            return entry with { Problem = "conflict" };
        }).ToArray();
        Put(owner, queue);
        manager.Publish();
        return true;
    }

    private void Mark(PendingReminder entry, bool sent) =>
        Put(entry.Account, Read(entry.Account).Select(c => c.Key == entry.Key ? c with { Sent = sent } : c).ToArray());
}
