using System.IO;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private sealed partial class Fake
    {
        internal Func<string, NotesQuery, Task<CloudNotesResult>>? Query;
        public Task<CloudNotesResult> RunNotesAsync(string region, string account, string session, NotesQuery query, CancellationToken token)
        {
            if (Data[region].Account != account || Data[region].Session != session) throw new Exception("Wrong account");
            query.Validate();
            return Query!(account, query);
        }
    }

    private static void NotesAccounts(Action<bool, string> check, ReminderManager manager, ReminderAccount cn,
        Fake fake, string directory, string? path, Action<Task> wait)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        var notes = new NotesStore(Path.Combine(directory, "notebook"));
        bool allowTrash = false;
        var window = new NotesWindow(notes) { CloudUndo = (_, _) => Task.FromResult(allowTrash) };
        MacFrame.Theme(window, false);
        var home = new CloudFolder(Key(), "备忘录", null, false);
        var work = new CloudFolder(Key(), "灵感", null, false);
        var trash = new CloudFolder(Key(), "最近删除", null, true);
        var folders = new[] { home, work, trash };
        var note = new CloudNote(Key(), home.Id, "周末骑行路线", "从滨河公园出发", DateTimeOffset.Now, false, false,
            "从滨河公园出发，沿南岸骑行。\n\n09:30  咖啡店集合\n10:00  到达观景台\n12:00  野餐", Key(), true);
        var extra = new CloudNote(Key(), work.Id, "书架上的新书", "建筑与城市", DateTimeOffset.Now.AddDays(-1), false, false);
        var locked = new CloudNote(Key(), work.Id, "", "", DateTimeOffset.Now.AddDays(-4), true, false);
        var calls = new List<string>();
        string? fail = null;
        fake.Query = (id, query) =>
        {
            calls.Add(query.Action);
            if (id != cn.Saved!.Account) throw new Exception("Wrong session");
            if (fail != null) throw new ReminderException(fail);
            if (query.Mutation)
            {
                if (!cn.Writing || !manager.Writing || query.Action != "create" && query.Version != note.Version)
                    throw new Exception("Write was not serialized or wrong version");
                note = note with { Id = query.Id ?? Key(), Title = query.Title ?? note.Title,
                    Body = query.Body ?? note.Body, Version = Key(), Trash = query.Action == "trash",
                    Folder = query.Action == "trash" ? trash.Id : query.Folder ?? note.Folder };
            }
            var result = query.Action == "browse"
                ? new CloudNotesResult { Account = id, Folders = folders, Handle = "handle",
                    Rows = [note with { Body = null, Version = null, Editable = false }, extra, locked] }
                : new CloudNotesResult { Account = id, Handle = "handle", Selected = note };
            result.Validate(id, query);
            return Task.FromResult(result);
        };
        window.SetCloud(manager);
        check(calls.Count == 0 && window.Sources.Children.Count == 2 && !window.CloudActive, "No automatic Notes read");
        wait(window.BrowseCloudAsync(cn));
        check(calls.SequenceEqual(["browse"]) && window.CloudActive && window.CloudList.Items.Count == 3 &&
            window.CloudBody.Text.Length == 0, "Read metadata only after selection");
        wait(window.SelectCloudNoteAsync(locked.Id));
        check(calls.Count == 1 && window.CloudEmptyText.Text.Contains("锁定"), "Locked note cannot be opened");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(window.CloudBody.Text.ReplaceLineEndings("\n") == note.Body && !window.CloudTitle.IsReadOnly &&
            !window.CloudSave.IsEnabled && !window.CloudBody.CanUndo, "Load just one supported text note");
        if (path != null) Picture(path, "notes-cloud", (FrameworkElement)window.Content, 1032, 554);
        window.CloudFind.Text = "公园";
        check(window.CloudList.Items.Count == 1 && calls.Count == 2, "Notes search remains local and scoped");
        window.CloudFind.Clear();
        window.CloudBody.AppendText("。");
        check(window.CloudSave.IsEnabled && !window.CloudMove.IsEnabled, "No silent upload or relocation of edited notes");
        window.ConfirmCloud = _ => false;
        wait(window.WriteCloudAsync("update"));
        check(calls.Count == 2 && window.CloudSave.IsEnabled, "Cancelling a cloud edit keeps input");
        window.ConfirmCloud = s => s.Contains("账户") && s.Contains("iCloud");
        wait(window.WriteCloudAsync("update"));
        check(calls[^1] == "update" && note.Body!.EndsWith("。") && !window.CloudSave.IsEnabled &&
            !manager.Writing && !cn.Busy, "Edit after approval and release account gate");
        wait(window.WriteCloudAsync("move", work.Id));
        check(note.Folder == work.Id && !note.Trash, "Move checks destination");
        wait(window.WriteCloudAsync("trash"));
        check(!note.Trash && calls[^1] == "move", "Undo before trash makes no request");
        allowTrash = true;
        wait(window.WriteCloudAsync("trash"));
        check(note.Trash && !window.CloudTrash.IsEnabled, "Trash does not expose a permanent cloud delete command");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(window.CloudTitle.IsReadOnly && window.CloudMove.IsEnabled, "Restore available for supported deleted notes");
        wait(window.WriteCloudAsync("restore", home.Id));
        check(!note.Trash && note.Folder == home.Id, "Restore checks destination");
        window.NewCloudNote(work.Id);
        window.CloudTitle.Text = "读书会";
        window.CloudBody.Text = "带一本喜欢的书";
        wait(window.WriteCloudAsync("create"));
        check(note.Folder == work.Id && note.Title == "读书会" && note.Body == "带一本喜欢的书", "New private note in selected folder");
        fail = "uncertain";
        window.CloudBody.AppendText("。");
        wait(window.WriteCloudAsync("update"));
        int before = calls.Count;
        wait(window.WriteCloudAsync("update"));
        check(calls.Count == before && !window.CloudSave.IsEnabled && window.CloudStatus.Text.Contains("核对") &&
            !manager.Writing && !cn.Busy, "Uncertain submission never retried");
        window.SetCloud(null);
        check(window.CloudList.Items.Count == 0 && window.CloudCopy.IsEnabled && window.CloudBody.Text.EndsWith("。"),
            "Keep unsaved input while disconnecting");
        window.CloudCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(!window.CloudActive && notes.Notes.Single().Text.Contains("带一本喜欢的书。") &&
            window.CloudBody.Text.Length == 0 && !window.CloudBody.CanUndo, "Copy to protected local note and erase cloud history");
        window.SetCloud(manager);
        fail = null;
        wait(window.BrowseCloudAsync(cn));
        var late = new TaskCompletionSource<CloudNotesResult>();
        fake.Query = (_, _) => late.Task;
        var delayed = window.SelectCloudNoteAsync(note.Id);
        check(!delayed.IsCompleted && cn.Busy, "Note read shares the per-account gate");
        window.SetCloud(null);
        late.SetResult(new() { Account = cn.Saved!.Account, Handle = "handle", Selected = note });
        wait(delayed);
        check(!window.CloudActive && !cn.Busy && window.CloudBody.Text.Length == 0, "Discard late reply after disconnect");
        fake.Query = null;
        window.Close();
    }
}
