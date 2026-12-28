using System.IO;
using System.Windows;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void ArchiveChecks(Action<bool, string> check, ReminderManager manager, Fake fake, string directory,
        string? path, Action<Task> wait)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        string id = manager.DisplayOrder().Single(p => p.Number == 1).Account.Saved!.Account;
        var home = new CloudFolder(Key(), "备忘录", null, false, true, true);
        var trash = new CloudFolder(Key(), "最近删除", null, true, false, true);
        string revision = Key();
        var note = new CloudNote(Key(), home.Id, "周末徒步计划", "沿河边的小路", DateTimeOffset.Now, false, false,
            "沿河边的小路，经过两座桥。\n记得带防晒和水。", revision, true, revision, true);
        bool offline = false;
        int opens = 0, writes = 0;
        fake.Query = (owner, query) =>
        {
            if (owner != id) throw new Exception("Unexpected owner");
            if (offline) throw new ReminderException("network");
            if (query.Action == "open") opens++;
            if (query.Mutation)
            {
                if (query.Version != note.Version) throw new ReminderException("conflict");
                revision = Key();
                note = note with { Body = query.Body, Version = revision, Revision = revision };
                writes++;
            }
            return Task.FromResult(query.Action == "browse" ? new CloudNotesResult
            {
                Account = owner, Handle = "no-disk-locator", Folders = [home, trash],
                Rows = [note with { Body = null, Editable = false, Version = null, Movable = false }]
            } : new CloudNotesResult { Account = owner, Handle = "no-disk-locator", Selected = note });
        };
        NotesWindow Open(NotesArchive storage)
        {
            manager.Notes = new NotesSync(manager, storage, new()) { Delay = (_, _) => Task.CompletedTask };
            var view = new NotesWindow(new NotesStore(storage), storage);
            MacFrame.Theme(view, false);
            view.SetCloud(manager);
            return view;
        }
        var archive = new NotesArchive(directory);
        var window = Open(archive);
        check(window.CloudActive && window.CloudList.Items.Count == 1 && window.LocalSection.Visibility == Visibility.Collapsed &&
            window.CloudCopy.Visibility == Visibility.Collapsed && window.AddFolder.IsEnabled && opens == 0,
            "Account mode starts at iCloud 1, no local account or unsolicited body fetch");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(opens == 1 && window.CloudTrash.IsEnabled && !window.CloudBody.IsReadOnly, "Cloud edits and trash available");
        if (path != null) Picture(path, "notes-archive", (FrameworkElement)window.Content, 1032, 554);
        window.Close();
        offline = true;
        archive = new NotesArchive(directory);
        window = Open(archive);
        wait(window.SelectCloudNoteAsync(note.Id));
        check(window.CloudBody.Text.ReplaceLineEndings("\n") == note.Body && window.CloudTrash.IsEnabled &&
            window.CloudSyncLabel.Visibility == Visibility.Collapsed && !window.CloudBody.IsReadOnly && opens == 1,
            "Offline cold start shows the account-scoped body instantly");
        window.CloudBody.AppendText("下午回来。");
        wait(window.WriteCloudAsync("update"));
        var draft = new NotesArchive(directory).Load(id).Outbox.Single();
        check(writes == 0 && draft.Body.EndsWith("下午回来。") && archive.Load(Key()).Rows.Length == 0 &&
            !File.ReadAllText(Directory.GetFiles(Path.Combine(directory, "Notes")).Single()).Contains(note.Title),
            "Encrypted offline draft cannot be submitted or read by a different owner");
        window.Close();
        offline = false;
        var owner = manager.Accounts.Single(a => a.Saved?.Account == id);
        wait(manager.Notes!.RefreshCatalogAsync(owner, default));
        check(owner.CatalogRead != null && writes == 0 && archive.Load(id).Outbox.Single().Key == draft.Key,
            "A scoped catalog pull cannot deliver a private desktop draft");
        window = Open(archive);
        wait(window.SelectCloudNoteAsync(note.Id));
        check(writes == 1 && !window.CanSubmit, "Reconnection drains queued edits against the original version");
        check(writes == 1 && note.Body == draft.Body && archive.Load(id).Outbox.Length == 0, "Confirmed draft uses original revision");
        revision = Key();
        note = note with { Body = "来自其他设备", Version = revision, Revision = revision };
        wait(window.RefreshCloudAsync());
        check(window.CloudBody.Text == note.Body && archive.Load(id).Opened.Single().Body == note.Body,
            "Remote update reaches both open text and protected cache");
        window.CloudBody.AppendText("本机编辑");
        revision = Key();
        note = note with { Body = "冲突", Version = revision, Revision = revision };
        wait(window.RefreshCloudAsync());
        wait(window.WriteCloudAsync("update"));
        check(writes == 1 && !window.CanSubmit && window.CloudBody.Text.EndsWith("本机编辑") &&
            archive.Load(id).Opened.Length == 0, "Stale cached body evicted, unsaved input never overwritten");
        wait(window.ReconcileCloudAsync());
        check(window.CloudBody.Text == "冲突" && archive.Load(id).Drafts.Single().Body.EndsWith("本机编辑"),
            "Conflict draft retained under the correct account");
        revision = Key();
        note = note with { Editable = false, Movable = true, Version = revision, Revision = revision };
        wait(window.RefreshCloudAsync());
        check(window.CloudTitle.IsReadOnly && window.CloudTrash.IsEnabled, "Read-only formatting does not prohibit soft deletion");
        window.SetCloud(null);
        manager.Notes = null;
        check(window.CloudBody.Text.Length == 0 && window.CloudList.Items.Count == 0 && window.CloudActive,
            "Suspension clears account content without falling back to a local notebook");
        window.Close();
    }
}
