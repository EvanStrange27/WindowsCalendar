using System.Text.Json;
using System.Threading.Tasks;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed record LocalCopy(string Id, string Title, string State, string Revision,
    Action<Func<bool>> Open, Action? Discard);

internal sealed partial class DesktopAutomation
{
    internal Func<AccessSource, IEnumerable<LocalCopy>>? Recovery { get; init; }

    private object RecoveryAction(string name, JsonElement args, AccountScope scope)
    {
        string sourceId = Text(args, "sourceId")!;
        string? key = Text(args, "id"), expected = Text(args, "ifVersion");
        AccessSource Source() => scope.App is { Desktop: true, Recovery: true } &&
            scope.Granted.SingleOrDefault(g => g.Id == sourceId) is { } s ? s : throw new ChangeRejected("FORBIDDEN");
        string Token(LocalCopy copy) => Version(new { sourceId, copy.Id, copy.State, copy.Revision });
        LocalCopy[] Rows()
        {
            try { return Recovery!(Source()).ToArray(); }
            catch (Exception e) when (App.IsStorageError(e)) { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
        }
        var source = Source();
        if (name == "recovery_list")
        {
            int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
            int limit = args.TryGetProperty("limit", out var size) ? size.GetInt32() : 40;
            if (offset > 0 && expected == null) throw new ChangeRejected("INVALID_INPUT");
            var items = Rows().Select(c => new
            {
                id = c.Id, title = NotesAutomation.Label(c.Title, 240), version = Token(c), state = c.State,
                canDiscard = c.Discard != null && scope.CanDelete(sourceId)
            }).ToArray();
            string version = Version(new { sourceId, records = items.Select(x => x.version) });
            if (expected != null && version != expected) throw new ChangeRejected("CONFLICT");
            return new
            {
                kind = "recoveryList", sourceId, version, items = items.Skip(offset).Take(limit).ToArray(),
                nextOffset = offset + limit < items.Length ? (int?)(offset + limit) : null
            };
        }
        LocalCopy Find()
        {
            var row = Rows().SingleOrDefault(r => r.Id == key) ?? throw new ChangeRejected("NOT_FOUND");
            if (Token(row) != expected) throw new ChangeRejected("CONFLICT");
            return row;
        }
        if (name == "recovery_open")
        {
            bool Live()
            {
                try { _ = Find(); return true; }
                catch (Exception e) when (App.IsStorageError(e) || e is ChangeRejected) { return false; }
            }
            Find().Open(Live);
            return new { kind = "recoveryOpen", state = "interactionRequired" };
        }
        void Check()
        {
            if (!scope.CanDelete(sourceId)) throw new ChangeRejected("FORBIDDEN");
            if (Find().Discard == null) throw new ChangeRejected("READ_ONLY");
        }
        Check();
        var entry = Find();
        return new AppMutation("永久丢弃本机副本", $"{source.DisplayName}\n{NotesAutomation.Label(entry.Title)}\n" +
            "只移除这份本机副本。不会重发操作，也不会删除云端原件。", ["discard"], Check, ct =>
        {
            ct.ThrowIfCancellationRequested();
            Check();
            Find().Discard!();
            if (Rows().Any(r => r.Id == key)) throw new ChangeRejected("NEEDS_REVIEW");
            return Task.FromResult<CloudConfirmation?>(null);
        }, Manual: true, Delete: true);
    }
}

internal sealed partial class AccountWorkspace
{
    internal IEnumerable<LocalCopy> LocalCopies(AccessSource source, Action<string, Func<bool>> open,
        Func<bool> busy, Action refresh)
    {
        if (source.Kind == SourceKind.Notes)
        {
            if (Reminders?.Notes?.Archive is not { } archive || Reminders.Accounts.SingleOrDefault(a =>
                a.Live && NotesAutomation.SourceId(a) == source.Id) is not { Saved: { } account }) yield break;
            foreach (var draft in archive.Load(account.Account).Drafts)
            {
                if (draft.Original is { } old && (old.Locked || !old.IsPrivate)) continue;
                yield return new(draft.Key, draft.Title, draft.Uncertain ? "needsReview" : "draft",
                    $"{draft.Modified.UtcTicks}.{draft.Original?.Version}", live => open(draft.Key, live), () =>
                    {
                        if (busy()) throw new ChangeRejected("BUSY");
                        archive.Discard(account.Account, draft.Key);
                    });
            }
            yield break;
        }
        if (source.Kind == SourceKind.Reminders)
        {
            if (ReminderUI != null)
                foreach (var entry in ReminderUI.LocalCopies(source, open, Access)) yield return entry;
            yield break;
        }
        bool Matches(ItemChange edit) => edit.Data.SourceId == source.Id && (edit.MoveTo == null ||
            Access.Granted.Any(g => g.Id == edit.MoveTo && g.Kind == source.Kind));
        foreach (var draft in Queue.Drafts.Where(Matches))
        {
            string id = draft.ItemId.ToString("N");
            yield return new("d_" + id, draft.Data.Title, "draft",
                $"{draft.RequestId:N}.{Queue.DraftRevision(draft.ItemId)}", live => open(id, live), () =>
                {
                    if (busy()) throw new ChangeRejected("BUSY");
                    Queue.DiscardDraft(draft.ItemId);
                    refresh();
                });
        }
        foreach (var op in Queue.Outstanding.Where(o => o.State is DispatchState.Conflict or DispatchState.NeedsReview &&
            Matches(o.Change)))
        {
            string id = op.Change.ItemId.ToString("N");
            yield return new("o_" + op.Id.ToString("N"), op.Change.Data.Title,
                op.State == DispatchState.Conflict ? "conflict" : "needsReview", $"{op.Id:N}.{op.Attempts}",
                live => open(id, live), null);
        }
    }
}

internal sealed partial class ReminderActions
{
    internal IEnumerable<LocalCopy> LocalCopies(AccessSource source, Action<string, Func<bool>> open, AccountScope access)
    {
        foreach (var row in delivery.Reviews.Where(r => r.Account == source.AccountId && r.Change.SourceId == source.Id))
        {
            if (row.Change.Patch?.GetValueOrDefault("destination") is string target &&
                !access.Granted.Any(g => g.Kind == SourceKind.Reminders && g.Id == target)) continue;
            yield return new(row.Key, RecoveryTitle(row), row.Sent ? "needsReview" : "failed",
                $"{row.Key}.{row.Created.UtcTicks}.{row.Problem}", live => open(row.Key, live), () =>
                {
                    if (!manager.Active || suspended || review != null) throw new ChangeRejected("BUSY");
                    try { delivery.Dismiss(row); }
                    catch (ReminderException) { throw new ChangeRejected("NEEDS_REVIEW"); }
                });
        }
    }

    internal void OpenCopy(string key)
    {
        if (delivery.Reviews.SingleOrDefault(r => r.Key == key) is { } entry) ShowReview(entry);
    }
}

internal sealed partial class App
{
    private IEnumerable<LocalCopy> Copies(AccessSource source)
    {
        if (!AccountActive() || accounts == null) throw new ChangeRejected("FORBIDDEN");
        bool Busy() => source.Kind == SourceKind.Notes ? notesWindow?.EditingDraft == true :
            eventSheet != null || accountEditor != null;
        void Open(string key, Func<bool> live)
        {
            if (Busy()) throw new ChangeRejected("BUSY");
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (Busy() || !AccountActive() || !live()) return;
                try
                {
                    var request = new EditorRequest(Id: key, Recover: true);
                    switch (source.Kind)
                    {
                        case SourceKind.Notes:
                            Launch(FullApp.Notes);
                            if (notesWindow != null) await notesWindow.NavigateCloudAsync(
                                new("notes", SourceId: source.Id), live, key);
                            break;
                        case SourceKind.Reminders: accounts.ReminderUI?.OpenCopy(key); break;
                        case SourceKind.ICloud: connections?.Cloud?.TryOpenEditor(request); break;
                        case SourceKind.Outlook: connections?.Outlook?.TryOpenEditor(request); break;
                    }
                }
                catch (Exception ex) when (IsStorageError(ex) || ex is InvalidOperationException or ChangeRejected) { }
            }));
        }
        return accounts.LocalCopies(source, Open, Busy, RefreshAccount);
    }
}
