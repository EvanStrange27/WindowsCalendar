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
    private readonly Dictionary<string, Task<CloudNotesResult>> browsing = [];
    private readonly HashSet<string> unavailable = [];
    private CancellationTokenSource lifetime = new();
    internal NotesArchive Archive => archive;
    internal Func<string, CancellationToken, Task<bool>>? Undo { get; init; }
    internal Func<int, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal event Action<string>? Refreshed;
    internal event Action<string, Change, CloudNotesResult?, string?, NotesArchive.Draft?>? Completed;

    internal string? Handle(string owner) => handles.GetValueOrDefault(owner);
    internal bool HasChanges(string owner) => archive.Load(owner).Outbox.Length != 0;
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
        unavailable.Clear();
        archive.ForgetMemory();
    }

    internal async Task<CloudNotesResult> BrowseAsync(ReminderAccount account, string owner)
    {
        if (!Live(account, owner)) throw new OperationCanceledException();
        if (browsing.TryGetValue(owner, out var busy)) return await busy;
        var token = lifetime.Token;
        var read = manager.NotesAsync(account, owner, new("browse"), token);
        browsing[owner] = read;
        try
        {
            var result = await read;
            token.ThrowIfCancellationRequested();
            if (!Live(account, owner)) throw new OperationCanceledException();
            archive.Store(owner, result.Folders, result.Rows.ToList(), checkedCatalog: true);
            handles[owner] = result.Handle;
            unavailable.Remove(owner);
            warnings.Success("notes:read:" + owner);
            warnings.Success("notes:storage:" + owner);
            return result;
        }
        catch (ReminderException ex)
        {
            if (ex.Code == "notesUnavailable") unavailable.Add(owner);
            else if (!token.IsCancellationRequested) warnings.Failed("notes:read:" + owner, "备忘录");
            throw;
        }
        finally { if (browsing.GetValueOrDefault(owner) == read) browsing.Remove(owner); }
    }

    internal async Task RefreshAsync(ReminderAccount account, bool manual = false)
    {
        if (account.Saved?.Account is not { } owner || !Live(account, owner) ||
            !manual && unavailable.Contains(owner)) return;
        try
        {
            await BrowseAsync(account, owner);
            Refreshed?.Invoke(owner);
            await DrainAsync(account, owner);
        }
        catch (Exception ex) when (ex is ReminderException or OperationCanceledException) { }
        catch (Exception ex) when (App.IsStorageError(ex)) { warnings.Failed("notes:storage:" + owner, "备忘录存档"); }
    }

    // One drain per owner also covers edits arriving after the window closes.
    internal Task DrainAsync(ReminderAccount account, string owner)
    {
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
                if (next.Action == "trash" && !next.Sent && Undo != null &&
                    !await Undo("备忘录", token))
                {
                    token.ThrowIfCancellationRequested();
                    archive.Withdraw(owner, next, false, undo: true);
                    Completed?.Invoke(owner, next, null, null, null);
                    continue;
                }
                if (!await DeliverAsync(account, owner, next, token)) skipped.Add(next.Id);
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
        var result = await manager.NotesAsync(account, owner, new("open", handles[owner], change.Id), token);
        if (result.Selected is not { Locked: false, IsPrivate: true, Version: not null } found ||
            found.Id != change.Id || found.Version == change.Original.Version ||
            found.Trash != (change.Action == "trash") ||
            found.Folder != (change.Action == "update" ? change.Original.Folder : change.Folder)) return null;
        return found.Title == change.Title && (found.Body == change.Body ||
            change.Action == "trash" && change.Original.Body == null) ? result : null;
    }
}
