using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud.Reminders;
using Change = WindowsCalendar.Desktop.NotesArchive.Change;

namespace WindowsCalendar.Desktop;

// This object belongs to the running application, not a window. All requests
// still pass through the same account gate as reminders and automation.
internal sealed class NotesSync(ReminderManager manager, NotesArchive archive, SyncWarnings warnings)
{
    private readonly Dictionary<string, string> handles = [];
    private readonly Dictionary<string, Task> writing = [];
    private readonly Dictionary<string, Task<bool>> deleting = [];
    private readonly Dictionary<string, Task<CloudNotesResult>> browsing = [];
    private readonly Dictionary<string, DateTimeOffset> unavailable = [];
    private CancellationTokenSource lifetime = new();
    internal NotesArchive Archive => archive;
    internal Func<string, CancellationToken, Task<bool>>? Undo { get; init; }
    internal Func<int, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal event Action<string>? Refreshed;
    internal event Action<string, Change, CloudNotesResult?, string?, NotesArchive.Draft?>? Completed;

    internal string? Handle(string owner) => handles.GetValueOrDefault(owner);
    private bool Live(ReminderAccount account, string owner) => manager.CanReadNotes && account.Live &&
        account.Saved?.Account == owner && account.Batch?.Account == owner && manager.Accounts.Contains(account);

    internal void Suspend()
    {
        var previous = lifetime;
        lifetime = new();
        previous.Cancel();
        previous.Dispose();
        handles.Clear();
        browsing.Clear();
        writing.Clear();
        deleting.Clear();
        unavailable.Clear();
        archive.ForgetMemory();
    }

    internal async Task<CloudNotesResult> BrowseAsync(ReminderAccount account, string owner, CancellationToken cancel = default)
    {
        if (!Live(account, owner)) throw new OperationCanceledException();
        cancel.ThrowIfCancellationRequested();
        if (browsing.TryGetValue(owner, out var busy)) return await busy.WaitAsync(cancel);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancel);
        var token = stop.Token;
        var read = manager.NotesAsync(account, owner, new("browse"), token);
        browsing[owner] = read;
        try
        {
            var result = await read;
            token.ThrowIfCancellationRequested();
            if (!Live(account, owner)) throw new OperationCanceledException();
            archive.Store(owner, result.Folders, result.Rows.ToList(), checkedCatalog: true);
            account.CatalogRead = DateTimeOffset.UtcNow;
            handles[owner] = result.Handle;
            unavailable.Remove(owner);
            warnings.Success("notes:read:" + owner);
            warnings.Success("notes:storage:" + owner);
            return result;
        }
        catch (ReminderException ex)
        {
            if (ex.Code == "notesUnavailable") unavailable[owner] = DateTimeOffset.UtcNow.AddHours(1);
            else if (!token.IsCancellationRequested) warnings.Failed("notes:read:" + owner, "备忘录");
            throw;
        }
        finally { if (browsing.GetValueOrDefault(owner) == read) browsing.Remove(owner); }
    }

    // A scoped read is never a request to drain drafts or resume a suspended writer.
    internal async Task RefreshCatalogAsync(ReminderAccount account, CancellationToken token)
    {
        if (account.Saved?.Account is not { } owner) throw new OperationCanceledException();
        await BrowseAsync(account, owner, token);
        token.ThrowIfCancellationRequested();
        if (!Live(account, owner)) throw new OperationCanceledException();
        Refreshed?.Invoke(owner);
    }

    internal async Task RefreshAsync(ReminderAccount account, bool manual = false)
    {
        if (account.Saved?.Account is not { } owner || !Live(account, owner) ||
            !manual && unavailable.GetValueOrDefault(owner) > DateTimeOffset.UtcNow) return;
        try
        {
            await RefreshCatalogAsync(account, default);
            await DrainAsync(account, owner);
        }
        catch (Exception ex) when (ex is ReminderException or OperationCanceledException) { }
        catch (Exception ex) when (App.IsStorageError(ex)) { warnings.Failed("notes:storage:" + owner, "备忘录存档"); }
    }

    // Offer the undo as soon as the row disappears, even offline or when an
    // earlier edit still owns the transport. Never start a new undo on retry.
    private async Task<bool> DecideAsync(string owner, Change change, CancellationToken token)
    {
        try
        {
            if (await Undo!("备忘录", token)) return true;
            token.ThrowIfCancellationRequested();
            if (archive.Load(owner).Outbox.FirstOrDefault(c => c.Key == change.Key && !c.Sent) is { } current)
            {
                archive.Withdraw(owner, current, false, undo: true);
                deleting.Remove(current.Key);
                Completed?.Invoke(owner, current, null, null, null);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (App.IsStorageError(ex)) { warnings.Failed("notes:storage:" + owner, "备忘录存档"); }
        return false;
    }

    // One drain per owner also covers edits arriving after the window closes.
    internal Task DrainAsync(ReminderAccount account, string owner)
    {
        if (!manager.Active || account.Saved?.Account != owner) return Task.CompletedTask;
        try
        {
            if (Undo != null)
                foreach (var change in archive.Load(owner).Outbox.Where(c => !c.Sent && c.Action == "trash" &&
                    !deleting.ContainsKey(c.Key) && c.Modified > DateTimeOffset.UtcNow.AddSeconds(-10)))
                {
                    var decision = DecideAsync(owner, change, lifetime.Token);
                    if (archive.Load(owner).Outbox.Any(c => c.Key == change.Key)) deleting[change.Key] = decision;
                }
        }
        catch (Exception ex) when (App.IsStorageError(ex))
        {
            warnings.Failed("notes:storage:" + owner, "备忘录存档");
            return Task.CompletedTask;
        }
        if (!Live(account, owner)) return Task.CompletedTask;
        if (writing.TryGetValue(owner, out var running)) return running;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writing.Add(owner, done.Task);
        _ = RunAsync(account, owner, done, lifetime.Token);
        return done.Task;
    }

    private async Task RunAsync(ReminderAccount account, string owner, TaskCompletionSource done, CancellationToken token)
    {
        try
        {
            var skipped = new HashSet<string>();
            while (!token.IsCancellationRequested && Live(account, owner) &&
                archive.Load(owner).Outbox.FirstOrDefault(c => !skipped.Contains(c.Id) &&
                    (c.Folder == null || !skipped.Contains(c.Folder))) is { } next)
            {
                if (Handle(owner) == null)
                {
                    await BrowseAsync(account, owner);
                    Refreshed?.Invoke(owner);
                    continue;
                }
                if (deleting.TryGetValue(next.Key, out var decision) && !await decision)
                {
                    if (!token.IsCancellationRequested && archive.Load(owner).Outbox.Any(c => c.Key == next.Key))
                        skipped.Add(next.Id);
                    continue;
                }
                if (!await DeliverAsync(account, owner, next, token)) skipped.Add(next.Id);
                else deleting.Remove(next.Key);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ReminderException) { }
        catch (Exception ex) when (App.IsStorageError(ex)) { warnings.Failed("notes:storage:" + owner, "备忘录存档"); }
        finally
        {
            if (writing.GetValueOrDefault(owner) == done.Task) writing.Remove(owner);
            done.TrySetResult();
        }
    }

    private async Task<bool> DeliverAsync(ReminderAccount account, string owner, Change first, CancellationToken token)
    {
        var key = "notes:write:" + first.Key;
        string? problem = first.Sent ? "uncertain" : null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Delay(problem == "rate" ? 60000 : attempt * 2500, token);
            token.ThrowIfCancellationRequested();
            if (!Live(account, owner)) return false;
            var change = archive.Load(owner).Outbox.FirstOrDefault(c => c.Key == first.Key);
            if (change == null) return true;
            CloudNotesResult? result = null;
            bool verify = change.Sent || problem is "conflict" or "complex" or "readonly" or "target" or "input";
            try
            {
                if (verify)
                    result = await CheckAsync(account, owner, change, token);
                else
                {
                    // Commit the sent marker before handing the operation to the worker.
                    // On interruption only read this identity. Never recreate by title.
                    var query = change.Query(handles[owner]);
                    archive.MarkSent(owner, change, true);
                    result = await manager.NotesAsync(account, owner, query, token);
                }
            }
            catch (ReminderException error)
            {
                if (!verify && !token.IsCancellationRequested)
                {
                    problem = error.Code;
                    if (problem != "uncertain") archive.MarkSent(owner, change, false);
                }
            }
            token.ThrowIfCancellationRequested();
            if (!Live(account, owner)) return false;
            if (result != null)
            {
                handles[owner] = result.Handle;
                archive.Acknowledge(owner, change, result);
                warnings.Success(key);
                Completed?.Invoke(owner, change, result, null, null);
                return true;
            }
            warnings.Failed(key, "备忘录");
        }
        if (problem is "network" or "rate" or "cloud" or "busy" or "expired" or "consent")
            return false; // known not sent, resume on the next successful pull
        var draft = archive.Withdraw(owner, first, problem == "uncertain");
        Completed?.Invoke(owner, first, null, problem ?? "uncertain", draft);
        return true;
    }

    private async Task<CloudNotesResult?> CheckAsync(ReminderAccount account, string owner, Change change, CancellationToken token)
    {
        if (change.Original == null)
        {
            await BrowseAsync(account, owner);
            return null;
        }
        var structured = change.Paper != null || change.Action is "move" or "trash" or "restore";
        var result = await manager.NotesAsync(account, owner, new("open", handles[owner], change.Id, Structured: structured), token);
        if (result.Selected is not { Locked: false, IsPrivate: true, Version: not null } found ||
            found.Id != change.Id || found.Version == change.Original.Version ||
            found.Trash != (change.Action == "trash") ||
            found.Folder != (change.Action == "update" ? change.Original.Folder : change.Folder)) return null;
        if (change.Paper is { } paper)
        {
            if (!paper.Same(found.Paper, receipt: true)) return null;
            // After a lost receipt, name and size alone cannot prove that the
            // upload belongs to this change. Only read, never repeat the write.
            foreach (var (expected, actual) in paper.Objects.Zip(found.Paper!.Objects))
            {
                if (expected.Data == null) continue;
                if (!Live(account, owner)) return null;
                var data = await manager.NotesAsync(account, owner,
                    new("asset", result.Handle, found.Id, found.Version, Structured: true,
                        Piece: actual.Key, PieceVersion: actual.Version), token);
                if (data.Asset == null || !expected.Data.AsSpan().SequenceEqual(data.Asset)) return null;
            }
        }
        return found.Title == change.Title && (found.Body == change.Body ||
            change.Action == "trash" && change.Original.Body == null) ? result : null;
    }
}
