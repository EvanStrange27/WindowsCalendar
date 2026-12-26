using System.IO;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

internal static class AccountWorkspaceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("WindowsCalendar-Account-");
        try
        {
            var book = new CalendarBook(false, new DateOnly(2031, 10, 1));
            var target = new OutlookTaskFolder(new("fixture", "store", "folder"), "", "Tasks", true);
            var task = new OutlookTask("entry", "sample", false, null) { Modified = 10, Editable = true };
            var data = new OutlookSnapshot(OutlookState.TasksFound, "", false, false, [], [task])
                { VerifiedIdentity = target.Identity };
            var path = Path.Combine(folder.FullName, "cache.sqlite");
            string id;
            using (var session = new AccountWorkspace(book, () => new WorkspaceStore(path)))
            {
                session.ReadOutlook(target, data, false);
                check(book.Tasks.Count == 1 && !File.Exists(path), "Read-only path never starts persistence");
                try { session.ReadOutlook(target, data with { IsPartial = true }, true); throw new Exception("Partial"); }
                catch (ChangeRejected) { check(!File.Exists(path), "Incomplete reads cannot start persistence"); }
                session.ReadOutlook(target, data, true);
                id = book.Tasks.Single().Id;
                check(id != task.EntryId && session.TaskSource != null, "Hide provider keys in projection");
                session.ReadOutlook(target, data, true);
                check(book.Tasks.Single().Id == id && book.Tasks.Single().Revision == 1, "Idempotent manual scan");
                session.DetachOutlook();
                check(session.TaskSource == null && book.Tasks.Count == 0 && book.TasksReadAt == null,
                    "Drop stale panel as soon as the identity changes");
            }
            using (var restored = new AccountWorkspace(book, () => new WorkspaceStore(path)))
            {
                check(restored.TaskSource == null && book.Tasks.Count == 0, "Reopen without automatic account access");
                var updated = new OutlookTask("entry", "phone", true, null) { Modified = 11, Editable = true };
                restored.ReadOutlook(target, data with { Tasks = [updated] }, true);
                check(book.Tasks.Single() is { Title: "phone", Completed: true, Revision: 2 } entry && entry.Id == id,
                    "Fresh proof restores prior local identity");
            }
        }
        finally { folder.Delete(true); }
    }
}
