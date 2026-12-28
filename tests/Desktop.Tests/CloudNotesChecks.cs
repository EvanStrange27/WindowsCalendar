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
        manager.Notes = new NotesSync(manager, new NotesArchive(null), new SyncWarnings())
        {
            Undo = (_, _) => Task.FromResult(allowTrash), Delay = (_, _) => Task.CompletedTask
        };
        var window = new NotesWindow(notes);
        MacFrame.Theme(window, false);
        var home = new CloudFolder(Key(), "备忘录", null, false, IsDefault: true);
        var work = new CloudFolder(Key(), "灵感", null, false);
        var trash = new CloudFolder(Key(), "最近删除", null, true);
        var folders = new[] { home, work, trash };
        var modified = new DateTimeOffset(2024, 8, 27, 23, 34, 0, TimeSpan.FromHours(-4));
        var note = new CloudNote(Key(), home.Id, "周末骑行路线", "从滨河公园出发", modified, false, false,
            "从滨河公园出发，沿南岸骑行。\n\n09:30  咖啡店集合\n10:00  到达观景台\n12:00  野餐", Key(), true);
        note = note with { Revision = note.Version };
        var extra = new CloudNote(Key(), work.Id, "书架上的新书", "建筑与城市", modified.AddDays(-1), false, false, Pinned: true);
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
                var body = query.Paper == null && query.Body?.EndsWith('\n') == true ? query.Body[..^1] : query.Body;
                if (!cn.Writing || !manager.Writing || query.Action != "create" && query.Version != note.Version)
                    throw new Exception("Write was not serialized or wrong version");
                note = note with { Id = query.Id ?? Key(), Title = query.Title ?? note.Title,
                    Body = body ?? note.Body, Paper = query.Paper ?? note.Paper, Version = Key(), Trash = query.Action == "trash",
                    Folder = query.Action == "trash" ? trash.Id : query.Folder ?? note.Folder };
                note = note with { Revision = note.Version };
            }
            var result = query.Action == "browse"
                ? new CloudNotesResult { Account = id, Folders = folders, Handle = "handle",
                    Rows = [NotesArchive.Row(note), extra, locked] }
                : new CloudNotesResult { Account = id, Handle = "handle", Selected = note };
            result.Validate(id, query);
            return Task.FromResult(result);
        };
        window.SetCloud(manager);
        check(calls.Count == 0 && window.Sources.Children.Count == 2 && !window.CloudActive, "No automatic Notes read");
        wait(window.BrowseCloudAsync(cn));
        check(calls.SequenceEqual(["browse"]) && window.CloudActive && window.CloudList.Items.Count == 3 &&
            window.CloudBody.Text.Length == 0, "Read metadata only after selection");
        check(window.CloudList.Items.Groups?[0] is System.Windows.Data.CollectionViewGroup { Name: "置顶", ItemCount: 1 },
            "An older iCloud pin is first even if a newer note exists");
        var duplicate = work with { Id = Key() };
        var child = work with { Id = Key(), Parent = work.Id, Name = "街景" };
        var paths = new[] { work, child, duplicate }.ToDictionary(f => f.Id);
        check(NotesCloudText.FolderPath(work, paths) != NotesCloudText.FolderPath(duplicate, paths) &&
            NotesCloudText.FolderPath(child, paths) == $"{NotesCloudText.FolderPath(work, paths)} / 街景",
            "Confirmations show the hierarchy and distinguish identical sibling titles");
        wait(window.SelectCloudNoteAsync(locked.Id));
        check(calls.Count == 1 && window.CloudEmptyText.Text.Contains("锁定"), "Locked note cannot be opened");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(window.CloudBody.Text.ReplaceLineEndings("\n") == note.Body && !window.CloudTitle.IsReadOnly &&
            !window.CanSubmit && !window.CloudBody.CanUndo, "Load just one supported text note");
        check(window.CloudStamp.Visibility == Visibility.Visible &&
            window.CloudStamp.Text == modified.LocalDateTime.ToString("yyyy年M月d日 HH:mm") &&
            window.CloudStamp.ToolTip.ToString()!.Contains("最近同步") &&
            !window.CloudStamp.ToolTip.ToString()!.Contains("最近同步 " + window.CloudStamp.Text),
            "The heading shows the local modification time even when downloaded years later");
        var openedMenu = window.CloudRowMenu(note.Id)!;
        var oldMove = openedMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "移至文件夹"));
        check(window.Sources.Children.OfType<Button>().Count(b => b.AllowDrop) == folders.Length &&
            oldMove.IsEnabled && oldMove.Items.OfType<MenuItem>().Single().Header as string == work.Name &&
            window.CloudRowMenu(locked.Id)!.Items.OfType<MenuItem>().All(i => !i.IsEnabled) &&
            window.CloudRowMenu(extra.Id)!.Items.OfType<MenuItem>().Single().Header as string == "打开备忘录" &&
            calls.Count == 2, "Only this account's folders accept drags and context menus do not fetch hidden bodies");
        wait(window.TransferCloudNoteAsync(home));
        wait(window.TransferCloudNoteAsync(work with { Id = Key() }));
        check(calls.Count == 2, "The current or foreign folder cannot receive a cloud drop");
        if (path != null)
        {
            Picture(path, "notes-cloud-tablet", (FrameworkElement)window.Content, 1180, 780);
            Picture(path, "notes-cloud", (FrameworkElement)window.Content, 1032, 554);
            MacFrame.Theme(window, true);
            Picture(path, "notes-cloud-dark", (FrameworkElement)window.Content, 1032, 554);
            MacFrame.Theme(window, false);
            Picture(path, "notes-cloud-compact", (FrameworkElement)window.Content, 760, 400);
        }
        window.Sidebar.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.CloudBrowse.Visibility == Visibility.Collapsed && window.CloudBody.Text.Length != 0,
            "Cloud focus mode keeps its open document and hides folder and list panes");
        if (path != null) Picture(path, "notes-cloud-focus", (FrameworkElement)window.Content, 1180, 780);
        window.PageFind.Text = "骑行";
        check(window.CloudTitle.SelectedText == "骑行" && window.PageFindNext.Visibility == Visibility.Visible,
            "Focus mode starts at the title of the opened iCloud note");
        window.PageFindNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.CloudBody.SelectedText == "骑行" && calls.Count == 2 && !window.CanSubmit,
            "Find next searches only the open document and never fetches or changes cloud content");
        window.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.CloudBrowse.Visibility == Visibility.Visible && window.LeftPane.Width.Value == 0 &&
            window.PageFind.Text.Length == 0 && !window.PageFind.CanUndo,
            "Leaving cloud focus restores the previous two-column layout");
        window.Sidebar.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.CloudSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.CloudFind.Text = "公园";
        check(window.CloudList.Items.Count == 1 && calls.Count == 2, "Notes search remains local and scoped");
        window.CloudFind.Clear();
        window.CloudBody.AppendText("。");
        check(window.CanSubmit && window.CloudMove.IsEnabled && window.CloudList.IsEnabled,
            "A dirty note stays interactive and can be moved after staging");
        wait(window.WriteCloudAsync("update"));
        check(calls[^1] == "update" && note.Body!.EndsWith("。") && !window.CanSubmit &&
            !manager.Writing && !cn.Busy, "Edit after approval and release account gate");
        oldMove.Items.OfType<MenuItem>().Single().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(calls[^1] == "update" && note.Folder == home.Id, "A stale menu cannot move a newer selection");
        var moveMenu = window.CloudRowMenu(note.Id)!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "移至文件夹"));
        moveMenu.Items.OfType<MenuItem>().Single().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(note.Folder == work.Id && !note.Trash, "The cloud menu moves the current selection after approval");
        wait(window.TransferCloudNoteAsync(trash));
        check(!note.Trash && calls[^1] == "move", "Undo before trash makes no request");
        allowTrash = true;
        wait(window.WriteCloudAsync("trash"));
        check(note.Trash && !window.CloudTrash.IsEnabled, "Trash does not expose a permanent cloud delete command");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(window.CloudTitle.IsReadOnly && window.CloudMove.IsEnabled, "Restore available for supported deleted notes");
        check(window.CloudRowMenu(note.Id)!.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "恢复到文件夹") && i.IsEnabled) &&
            !window.CloudRowMenu(note.Id)!.Items.OfType<MenuItem>().Any(i => Equals(i.Header, "移至最近删除")),
            "The cloud trash menu allows restore and has no permanent deletion action");
        wait(window.TransferCloudNoteAsync(home));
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
        check(calls.Count == before && !window.CanSubmit && window.CloudStatus.Text.Contains("核对") &&
            !manager.Writing && !cn.Busy, "Uncertain submission never retried");
        window.SetCloud(null);
        check(window.CloudList.Items.Count == 0 && window.CloudCopy.IsEnabled && window.CloudBody.Text.EndsWith("。"),
            "Keep unsaved input while disconnecting");
        window.CloudCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(!window.CloudActive && notes.Notes.Single().Text.Contains("带一本喜欢的书。") &&
            window.CloudBody.Text.Length == 0 && !window.CloudBody.CanUndo, "Copy to protected local note and erase cloud history");
        window.SetCloud(manager);
        fail = null;
        before = calls.Count;
        wait(window.CopyLocalToCloudAsync(cn));
        check(calls.Skip(before).SequenceEqual(["browse"]) && window.CanSubmit && window.CloudMove.IsEnabled &&
            window.CloudTitle.Text == "读书会" && window.CloudBody.Text == "带一本喜欢的书。" &&
            window.CloudStamp.ToolTip.ToString()!.Contains(home.Name) && window.CloudStamp.Visibility == Visibility.Collapsed && notes.Notes.Count == 1,
            "Copy a local note into a reviewable default-folder draft without writing to iCloud");
        wait(window.RefreshCloudAsync());
        check(calls[^1] == "browse" && window.CanSubmit && window.CloudBody.Text == "带一本喜欢的书。",
            "A catalog refresh keeps the pending cloud draft");
        wait(window.WriteCloudAsync("create"));
        check(note.Folder == home.Id && notes.Notes.Count == 1 && !window.CanSubmit &&
            calls[^1] == "create", "Confirming the copy leaves its local source untouched");
        window.CloudFind.Text = "读书";
        window.CloudTitle.Select(1, 1);
        window.CloudBody.Select(1, 2);
        before = calls.Count;
        wait(window.RefreshCloudAsync());
        check(calls.Skip(before).SequenceEqual(["browse"]) && window.CloudList.SelectedValue as string == note.Id &&
            window.CloudFind.Text == "读书" && window.CloudBody.SelectionLength == 2 && window.CloudSyncLabel.Visibility == Visibility.Collapsed,
            "Unchanged revision refresh reads metadata only and retains search, selection and caret");
        check(window.CloudStamp.Text == note.Modified?.LocalDateTime.ToString("yyyy年M月d日 HH:mm"),
            "Refreshing an unchanged note does not change its modification time");
        string revision = Key();
        note = note with { Body = "带两本喜欢的书。", Paper = CloudPaper.FromText("带两本喜欢的书。"), Version = revision, Revision = revision, Modified = null };
        wait(window.RefreshCloudAsync());
        check(window.CloudStamp.Visibility == Visibility.Collapsed && window.CloudStamp.Text == "",
            "A missing modification time never falls back to the download time");
        check(calls.TakeLast(2).SequenceEqual(["browse", "open"]) && window.CloudBody.Text == note.Body &&
            window.CloudTitle.SelectionStart == 1 && window.CloudTitle.SelectionLength == 1 &&
            window.CloudBody.SelectionStart == 1 && window.CloudBody.SelectionLength == 2 &&
            window.CloudFind.Text == "读书" && window.CloudList.SelectedValue as string == note.Id &&
            !window.CloudBody.CanUndo, "Read only the changed selection, even at equal modification time and snippet");
        fail = "network";
        wait(window.RefreshCloudAsync());
        check(window.CloudSyncLabel.Visibility == Visibility.Collapsed && window.CloudBody.Text == note.Body &&
            window.CloudList.SelectedValue as string == note.Id && window.CloudReload.IsEnabled,
            "A temporary refresh failure retains the last successful selection");
        fail = null;
        wait(window.RefreshCloudAsync());
        check(window.CloudSyncLabel.Visibility == Visibility.Collapsed && window.CloudStatus.Text.Length == 0,
            "Manual retry clears a transient sync error");
        var normal = fake.Query;
        var delayedOpen = new TaskCompletionSource<CloudNotesResult>();
        revision = Key();
        note = note with { Body = "明天再出发", Paper = CloudPaper.FromText("明天再出发"), Version = revision, Revision = revision };
        fake.Query = (account, query) => query.Action == "open" ? delayedOpen.Task : normal(account, query);
        var refresh = window.RefreshCloudAsync();
        check(!refresh.IsCompleted && window.CloudReload.IsEnabled && window.CloudDraft.IsEnabled,
            "An in-flight refresh never locks the editor or the list menu");
        window.CloudBody.AppendText("带上咖啡。");
        delayedOpen.SetResult(new() { Account = cn.Saved!.Account, Handle = "handle", Selected = note });
        wait(refresh);
        fake.Query = normal;
        before = calls.Count;
        wait(window.WriteCloudAsync("update"));
        check(window.CloudBody.Text == "带两本喜欢的书。带上咖啡。" && !window.CanSubmit &&
            window.CloudReconcile.Visibility == Visibility.Visible && calls.Count == before,
            "Typing while a changed selection is loading retains the old baseline and blocks an overwrite");
        if (path != null) Picture(path, "notes-cloud-conflict", (FrameworkElement)window.Content, 760, 400);
        wait(window.ReconcileCloudAsync());
        check(calls.Skip(before).SequenceEqual(["browse", "open"]) &&
            new NotesStore(Path.Combine(directory, "notebook")).Notes.Any(n => n.Text.EndsWith("带上咖啡。")) &&
            window.CloudBody.Text == note.Body && window.CloudReconcile.Visibility == Visibility.Collapsed,
            "Explicit reconciliation writes only a protected local copy, then reads the newest version");
        window.CloudBody.Text = new string('字', 22000);
        before = calls.Count;
        wait(window.WriteCloudAsync("update"));
        check(calls.Count == before && window.CloudStatus.Text.Contains("64 KiB") &&
            window.CloudBody.Text.Length == 22000, "Reject an oversized UTF-8 document before confirmation and retain the editor");
        window.CloudBody.Text = "段落\n\n";
        wait(window.WriteCloudAsync("update"));
        check(note.Body == "段落\n\n" && !window.CanSubmit, "Keep trailing blank paragraphs through WPF and SDK normalization");
        var delayedWrite = new TaskCompletionSource<CloudNotesResult>();
        fake.Query = (_, _) => delayedWrite.Task;
        window.CloudBody.AppendText("未核对");
        var pendingWrite = window.WriteCloudAsync("update");
        manager.Notes.Suspend();
        window.SetCloud(null);
        delayedWrite.SetResult(new() { Account = cn.Saved!.Account, Handle = "handle", Selected = note });
        wait(pendingWrite);
        fake.Query = normal;
        window.SetCloud(manager);
        before = calls.Count;
        wait(window.BrowseCloudAsync(cn));
        check(calls.Skip(before).SequenceEqual(["browse"]) && !window.CanSubmit,
            "A disconnected window never resubmits a previous account operation");
        window.NewCloudNote(work.Id);
        folders = [home, trash];
        wait(window.RefreshCloudAsync());
        check(window.CloudEmptyText.Text.Contains("原文件夹") && window.CloudNew.IsEnabled &&
            !window.CanSubmit, "A removed folder releases an empty draft without disabling new notes");
        folders = [home, work, trash];
        wait(window.RefreshCloudAsync());
        wait(window.SelectCloudNoteAsync(note.Id));
        var delayedCatalog = new TaskCompletionSource<CloudNotesResult>();
        fake.Query = (_, _) => delayedCatalog.Task;
        var interrupted = window.RefreshCloudAsync();
        window.SetCloud(null);
        delayedCatalog.SetResult(new() { Account = cn.Saved!.Account, Handle = "handle", Folders = folders, Rows = [extra] });
        wait(interrupted);
        check(!window.CloudActive && window.CloudBody.Text.Length == 0 && !window.CloudBody.CanUndo &&
            window.CloudList.Items.Count == 0 && window.CloudSyncLabel.Text.Length == 0,
            "Privacy erases the current selection and ignores a late refresh");
        fake.Query = normal;
        window.SetCloud(manager);
        manager.Notes.Suspend();
        fail = "notesUnavailable";
        wait(window.BrowseCloudAsync(cn));
        check(window.CloudStatus.Text.Contains("升级备忘录") && window.CloudReload.IsEnabled &&
            window.CloudList.Items.Count == 0, "A legacy Notes account has an actionable status and can retry");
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
        window.Close();
        manager.Notes = null;
        ArchiveChecks(check, manager, fake, directory, path, wait);
        DeliveryChecks(check, manager, fake, directory, path, wait);
        RichNotesChecks(check, directory);
        fake.Query = null;
        AutomatedNotes(check, manager, cn, fake, wait);
    }
}
