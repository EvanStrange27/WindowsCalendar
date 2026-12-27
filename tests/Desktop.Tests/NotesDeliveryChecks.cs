using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void DeliveryChecks(Action<bool, string> check, ReminderManager manager, Fake fake,
        string directory, string? path, Action<Task> wait)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        var undo = new DeleteUndo();
        var earlier = undo.WaitAsync(default);
        var latest = undo.WaitAsync(default);
        undo.Undo();
        wait(latest);
        check(!latest.Result && undo.Available && !earlier.IsCompleted, "Tray undo always withdraws the newest delete first");
        undo.Undo();
        wait(earlier);
        check(!earlier.Result && !undo.Available, "Undo shelf hides when empty");
        var elapsed = new DeleteUndo { Interval = TimeSpan.FromMilliseconds(5) }.WaitAsync(default);
        wait(elapsed);
        check(elapsed.Result, "An untouched delete proceeds in the background");
        string vault = Path.Combine(directory, "delivery");
        var first = manager.DisplayOrder().First().Account;
        var other = manager.DisplayOrder().Last().Account;
        string owner = first.Saved!.Account;
        var home = new CloudFolder(Key(), "备忘录", null, false, true, true);
        var trash = new CloudFolder(Key(), "最近删除", null, true, IsPrivate: true);
        var folder = new CloudFolder(Key(), "旅行计划", null, false, IsPrivate: true);
        var second = new CloudFolder(Key(), "工作笔记", null, false, true, true);
        string revision = Key();
        var note = new CloudNote(Key(), home.Id, "湖畔骑行", "从码头沿湖向东", DateTimeOffset.Now, false, false,
            "从码头沿湖向东，穿过白桦林。\n\n09:30  游客中心集合\n10:00  湖边野餐", revision, true, revision, true, true);
        var errors = new List<string>();
        var health = new SyncWarnings { Show = errors.Add };
        var disk = new NotesArchive(vault);
        NotesSync Attach() => manager.Notes = new(manager, disk, health)
            { Delay = (_, _) => Task.CompletedTask, Undo = (_, _) => Task.FromResult(false) };
        var agent = Attach();
        int attempts = 0, opens = 0, reads = 0, failures = 0;
        string reason = "network";
        TaskCompletionSource<CloudNotesResult>? blocked = null;
        NotesQuery? sent = null;
        CloudNotesResult Accept(NotesQuery q)
        {
            check(q.Action == "create" || q.Id == note.Id && q.Version == note.Version, "Same note and revision at dispatch");
            revision = Key();
            note = note with { Id = q.Id ?? Key(), Title = q.Title ?? note.Title, Body = q.Body ?? note.Body, Paper = q.Paper ?? note.Paper,
                Version = revision, Revision = revision, Folder = q.Folder ?? note.Folder };
            return new() { Account = owner, Handle = "opaque", Selected = note };
        }
        fake.Query = (id, query) =>
        {
            if (query.Action == "browse")
            {
                reads++;
                return Task.FromResult(new CloudNotesResult { Account = id, Handle = "opaque",
                    Folders = id == owner ? [home, folder, trash] : [second],
                    Rows = id == owner ? [NotesArchive.Row(note)] : [] });
            }
            if (id != owner) throw new Exception("Unexpected account");
            if (query.Action == "open")
            {
                opens++;
                return Task.FromResult(new CloudNotesResult { Account = id, Handle = "opaque", Selected = note });
            }
            attempts++;
            if (failures-- > 0) throw new ReminderException(reason);
            if (blocked == null) return Task.FromResult(Accept(query));
            sent = query;
            return blocked.Task;
        };
        wait(agent.RefreshAsync(first));
        wait(agent.RefreshAsync(other));
        check(reads == 2 && opens == 0 && disk.Load(owner).Rows.Single().Id == note.Id &&
            disk.Load(other.Saved!.Account).Folders.Single().Id == second.Id, "A closed window still refreshes every account without reading bodies");
        disk.Store(owner, [home, folder, trash], [NotesArchive.Row(note)],
            note with { Editable = false, Movable = true });
        var window = new NotesWindow(new NotesStore(disk), disk);
        MacFrame.Theme(window, false);
        window.SetCloud(manager);
        Button Folder(string name) => window.Sources.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
        check(Folder(home.Name) != null && reads == 2, "Default account opens its warm catalog immediately");
        Folder("iCloud · 账户 2").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(Folder(home.Name) != null && Folder(second.Name) != null, "Two accounts stay expanded independently");
        Folder(home.Name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        wait(window.SelectCloudNoteAsync(note.Id));
        check(opens == 1 && !window.CloudTitle.IsReadOnly && !window.CloudBody.IsReadOnly &&
            window.CloudTrash.IsEnabled && disk.Load(owner).Opened.Single().Editable,
            "A cached phone document once marked movable but read-only rechecks eligibility on first open");
        wait(window.SelectCloudNoteAsync(note.Id));
        check(opens == 1, "Subsequent opens of the verified revision use the local document");
        check(Folder(second.Name) != null && window.CloudBody.Text.ReplaceLineEndings("\n") == note.Body,
            "Selecting a folder in the other account keeps both trees");
        if (path != null)
        {
            Picture(path, "notes-accounts", (FrameworkElement)window.Content, 1180, 728);
            window.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Picture(path, "notes-reader", (FrameworkElement)window.Content, 1180, 728);
            window.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        window.CloudTitle.SelectAll();
        window.SplitHeading("旅行安排\r\n第一段\r\n第二段 📷");
        check(window.CloudTitle.Text == "旅行安排" && window.CloudBody.Text.ReplaceLineEndings("\n") ==
            "第一段\n第二段 📷\n" + note.Body, "Pasting a whole note into its title retains every body paragraph");
        window.CloudTitle.Text = note.Title;
        window.CloudTitle.Select(2, 0);
        window.SplitHeading("\n");
        check(window.CloudTitle.Text == "湖畔" && window.CloudBody.Text.StartsWith("骑行") && window.CloudBody.CaretIndex == 0,
            "Return within the heading moves its suffix into the body without losing any text");
        window.CloudTitle.Text = note.Title;
        window.CloudBody.Text = "看日出";
        window.CloudBody.Select(0, 0);
        window.CloudCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var paragraph = (System.Windows.Documents.Paragraph)window.CloudBody.Document.Blocks.FirstBlock!;
        var control = (CheckBox)((System.Windows.Documents.InlineUIContainer)paragraph.Inlines.FirstInline!).Child;
        control.IsChecked = true;
        check(window.CloudBody.Text == "看日出" && window.CloudBody.Capture().Lines.Single() is { Kind: 103, Done: true },
            "A real check control toggles a native checklist item without changing the visible text");
        window.CloudBody.Text = note.Body!;
        window.CloudBody.CaretIndex = window.CloudBody.Text.Length;
        window.CloudCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.CloudBody.Capture().Lines.Last().Kind == 103 && window.CanSubmit,
            "Paragraph style changes alone trigger autosave");
        window.CloudBody.Text = note.Body!;
        window.CloudBody.CaretIndex = window.CloudBody.Text.Length;
        window.CloudTable.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var table = window.CloudBody.Blocks().Single();
        table.Cells.First().Text = "听风";
        table.Resize(1, 0);
        check(window.CloudBody.Capture().Objects.Single().Cells is { Length: 3 } cells &&
            cells[0][0] == "听风" && table.Cells.Count() == 6 && window.CanSubmit,
            "Table cells and row count can change without inserting tabs");
        window.CloudBody.Text = note.Body!;
        blocked = new();
        window.CloudTitle.Text = note.Title + " ";
        window.CloudTitle.CaretIndex = window.CloudTitle.Text.Length;
        window.CloudBody.AppendText("甲");
        wait(Task.Delay(900));
        check(attempts == 1 && sent?.Body?.StartsWith(note.Body!) == true,
            "A pause in typing submits the edit without a button or keyboard shortcut");
        check(window.CloudTitle.Text.EndsWith(' ') && window.CloudTitle.CaretIndex == window.CloudTitle.Text.Length &&
            sent!.Title == window.CloudTitle.Text, "Debounce must not trim text or move the caret while typing a title");
        var running = agent.DrainAsync(first, owner);
        check(!running.IsCompleted && window.CloudList.IsEnabled && window.CloudDraft.IsEnabled && !window.CloudBody.IsReadOnly &&
            window.CloudStatus.Text == "" && disk.Preview(owner).Opened.Single().Body!.EndsWith("甲") &&
            new NotesArchive(vault).Load(owner).Outbox.Single().Sent, "Pending write is durable without making the window wait");
        window.CloudBody.AppendText("乙");
        window.Close();
        check(disk.Preview(owner).Opened.Single().Body!.EndsWith("甲乙") && disk.Load(owner).Outbox.Length == 2,
            "Closing stages the next edit without waiting for the preceding reply");
        var release = blocked;
        blocked = null;
        release.SetResult(Accept(sent!));
        wait(running);
        check(attempts == 2 && note.Body!.EndsWith("甲乙") && disk.Load(owner).Outbox.Length == 0,
            "Late acknowledgement cannot erase a newer edit, and the second write uses its new version");
        failures = 2;
        disk.Enqueue(owner, "update", note, null, note.Title, "重试后完成", null);
        wait(agent.DrainAsync(first, owner));
        health.Flush();
        check(attempts == 5 && errors.Count == 0 && note.Body == "重试后完成", "Two transient failures recover silently");
        failures = 3;
        disk.Enqueue(owner, "update", note, null, note.Title, "保留", null);
        wait(agent.DrainAsync(first, owner));
        health.Flush();
        check(attempts == 8 && errors.Count == 1 && disk.Load(owner).Outbox.Single() is { Sent: false, Body: "保留" },
            "Repeated pre-send failures keep the local edit and emit one warning");
        wait(agent.RefreshAsync(first));
        check(note.Body == "保留" && disk.Load(owner).Outbox.Length == 0, "Manual or periodic refresh safely drains known unsent writes");
        reason = "uncertain";
        failures = 1;
        disk.Enqueue(owner, "update", note, null, note.Title, "需核对", null);
        int before = attempts;
        wait(agent.DrainAsync(first, owner));
        check(attempts == before + 1 && disk.Load(owner).Drafts.Single().Uncertain &&
            disk.Load(owner).Drafts.Single().Body == "需核对", "A lost response triggers reads only and preserves input");
        var creating = disk.Enqueue(owner, "create", null, home.Id, "草地", "未确认", null);
        disk.MarkSent(owner, creating, true);
        agent.Suspend();
        disk = new NotesArchive(vault);
        agent = Attach();
        wait(agent.RefreshAsync(first));
        check(attempts == before + 1 && disk.Load(owner).Drafts.Length == 2 && disk.Load(owner).Outbox.Length == 0,
            "An interrupted creation is never repeated on restart or matched by its title");
        disk.Enqueue(owner, "trash", note, trash.Id, note.Title, note.Body!, null);
        check(disk.Preview(owner).Rows.Single().Trash, "Delete immediately leaves the regular list");
        wait(agent.DrainAsync(first, owner));
        check(!disk.Preview(owner).Rows.Single().Trash && attempts == before + 1, "Undo restores the original without a write");
        first.Error = "network";
        disk.Enqueue(owner, "trash", note, trash.Id, note.Title, note.Body!, null);
        wait(agent.DrainAsync(first, owner));
        check(!disk.Preview(owner).Rows.Single().Trash && disk.Load(owner).Outbox.Length == 0 &&
            attempts == before + 1, "Offline deletion can be undone immediately without waiting for a reconnect");
        first.Error = null;
        var removal = disk.Enqueue(owner, "trash", note, trash.Id, note.Title, note.Body!, null);
        disk.Enqueue(owner, "restore", disk.Preview(owner).Opened.Single(), home.Id, note.Title, note.Body!, null);
        disk.Withdraw(owner, removal, false, undo: true);
        check(disk.Load(owner).Outbox.Length == 0 && !disk.Preview(owner).Rows.Single().Trash,
            "Undo cannot leave a restore targeting a note that never went to trash");
        var otherWindow = new NotesWindow(new NotesStore(disk), disk);
        otherWindow.SetCloud(manager);
        var unread = note with { Id = Key(), Version = Key(), Revision = Key() };
        var state = disk.Load(owner);
        disk.Store(owner, state.Folders, [.. state.Rows, NotesArchive.Row(unread)]);
        otherWindow.SetCloud(null);
        otherWindow.SetCloud(manager);
        int oldOpens = opens;
        var trashCommand = otherWindow.CloudRowMenu(unread.Id)!.Items.OfType<MenuItem>()
            .Single(i => Equals(i.Header, "移至最近删除"));
        trashCommand.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(opens == oldOpens && disk.Load(owner).Outbox.Length == 0,
            "Right-click delete of a private unopened row can be undone without reading its body");
        otherWindow.Close();
        int assetReads = 0;
        foreach (bool matches in new[] { false, true })
        {
            var upload = new CloudPiece(Key(), "file", "sample.txt", Data: "abc"u8.ToArray(), Size: 3);
            var doc = new CloudPaper([new([new(CloudPaper.Marker, Piece: upload.Key)])], [upload]);
            var saved = upload with { Key = Key(), Version = Key(), Data = null };
            var paper = doc.Rebase(doc, doc with { Objects = [saved] });
            string version = Key();
            var remote = note with { Revision = version, Version = version, Body = doc.Text, Paper = paper };
            int drafts = disk.Load(owner).Drafts.Length;
            var queued = disk.Enqueue(owner, "update", note, null, note.Title, doc.Text, null, doc);
            disk.MarkSent(owner, queued, true);
            fake.Query = (id, request) =>
            {
                if (request.Action == "open" && request.Id == note.Id)
                    return Task.FromResult(new CloudNotesResult { Account = id, Handle = "open", Selected = remote });
                if (request.Action != "asset" || request.Piece != saved.Key || request.PieceVersion != saved.Version ||
                    request.Id != note.Id || request.Version != version || request.Handle != "open")
                    throw new InvalidOperationException("An uncertain upload is checked by version, never sent again");
                assetReads++;
                return Task.FromResult(new CloudNotesResult { Account = id, Handle = "asset",
                    Asset = matches ? "abc"u8.ToArray() : "xyz"u8.ToArray() });
            };
            wait(agent.DrainAsync(first, owner));
            check(disk.Load(owner).Outbox.Length == 0 && disk.Load(owner).Drafts.Length == drafts + (matches ? 0 : 1) &&
                (disk.Load(owner).Opened.Single(n => n.Id == note.Id).Version == version) == matches,
                "Verifying a missing attachment receipt requires the exact bytes even for files of identical name and size");
        }
        check(assetReads == 4, "Unknown uploads are read back three times on mismatch and once on a match");
        agent.Suspend();
        manager.Notes = null;
        NoteNavigationChecks(check, manager, fake, directory, path, wait);
    }
}
