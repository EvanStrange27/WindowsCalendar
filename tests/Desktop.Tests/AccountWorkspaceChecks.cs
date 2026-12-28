using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

internal static class AccountWorkspaceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckToday(check);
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
                check(session.Access.Available.Count == 0 && !File.Exists(path), "No authorization for untracked memory");
                try { session.ReadOutlook(target, data with { IsPartial = true }, true); throw new Exception("Partial"); }
                catch (ChangeRejected) { check(!File.Exists(path), "Incomplete reads cannot start persistence"); }
                session.ReadOutlook(target, data, true);
                id = book.Tasks.Single().Id;
                check(id != task.EntryId && session.TaskSource != null, "Hide provider keys in projection");
                var permissions = new AccessWindow(session.Permissions);
                var control = (CheckBox)permissions.Choices.Children[0];
                check(control.IsChecked == false && !permissions.Notes.IsChecked!.Value && !permissions.Location.IsChecked!.Value,
                    "No preselection of accounts or private fields");
                control.IsChecked = true;
                permissions.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                check(session.Access.Granted.Single().Id == book.Tasks.Single().SourceId &&
                    !session.Access.Notes, "Tomorrow approval uses local keys only");
                var write = (CheckBox)permissions.WriteChoices.Children[0];
                check(!session.Access.HasWrite && write.IsEnabled && write.IsChecked == false,
                    "Separate read and approval scopes");
                write.IsChecked = true;
                permissions.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                check(session.Access.HasWrite && permissions.Status.Text.Contains("逐条批准"),
                    "Scoped edit permission still requires approval");
                session.ReadOutlook(target, data, true);
                check(session.Access.Granted.Count == 1, "An identical verified target retains access");
                check(book.Tasks.Single().Id == id && book.Tasks.Single().Revision == 1, "Idempotent manual scan");
                session.DetachOutlook();
                check(session.Access.Granted.Count == 0, "Detaching revokes the old grant");
                permissions.Close();
                check(session.TaskSource == null && book.Tasks.Count == 0 && book.TasksReadAt == null,
                    "Drop stale panel as soon as the identity changes");
            }
            using (var restored = new AccountWorkspace(book, () => new WorkspaceStore(path)))
            {
                check(restored.TaskSource == null && book.Tasks.Count == 0, "Reopen without automatic account access");
                var updated = new OutlookTask("entry", "phone", true, null)
                    { Modified = 11, Editable = true, CompletedDate = new(2031, 9, 28) };
                restored.ReadOutlook(target, data with { Tasks = [updated] }, true);
                check(book.Tasks.Single() is { Title: "phone", Completed: true, Revision: 2 } entry && entry.Id == id,
                    "Fresh proof restores prior local identity");
                check(book.Tasks.Single().CompletionDay == new DateOnly(2031, 9, 28) && book.Tasks.Single().CompletedAt == null,
                    "The tracked Outlook snapshot preserves date-only precision after restart");
            }
            var prior = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                QuickTasks(Path.Combine(folder.FullName, "quick.sqlite"), check);
                CheckEditor(Path.Combine(folder.FullName, "editor.sqlite"), check);
                CheckReminder(Path.Combine(folder.FullName, "reminder.sqlite"), check);
                CheckSelection(check);
                CheckReconnect(Path.Combine(folder.FullName, "connections"), check);
                MultiListChecks.Run(Path.Combine(folder.FullName, "lists"), check);
                ConnectionChecks.Run(Path.Combine(folder.FullName, "restore"), check);
                PermissionChecks.Run(Path.Combine(folder.FullName, "permissions"), check);
                CalendarEditorChecks.Run(Path.Combine(folder.FullName, "calendar.sqlite"), check);
                AccountApprovalChecks.Run(Path.Combine(folder.FullName, "permission.sqlite"), check);
            }
            finally { SynchronizationContext.SetSynchronizationContext(prior); }
        }
        finally { folder.Delete(true); }
    }

    private static void WaitForPicker(OutlookWindow picker)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!picker.RefreshButton.IsEnabled && DateTime.UtcNow < limit)
            picker.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!picker.RefreshButton.IsEnabled) throw new TimeoutException();
    }

    private static void CheckSelection(Action<bool, string> check)
    {
        var server = new TaskServer();
        using var reader = new OutlookTaskReader(server.Connect);
        int pulls = 0;
        bool tracked = false;
        var picker = new OutlookWindow(reader, (batch, enabled) =>
        {
            if (enabled && batch.Snapshots.Single().VerifiedIdentity != batch.Selection.Folders.Single().Identity)
                throw new Exception("Wrong proof");
            pulls++;
            tracked = enabled;
        }, () => { });
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(picker.RefreshButton);
        WaitForPicker(picker);
        picker.Folders.SelectedIndex = 0;
        Click(picker.ReadButton);
        WaitForPicker(picker);
        check(!tracked && pulls == 1 && picker.Editor.Visibility == Visibility.Collapsed &&
            picker.Watch is { IsChecked: true, Visibility: Visibility.Visible }, "Read-only browsing starts background pulls");
        picker.Track.IsChecked = true;
        picker.Poll();
        WaitForPicker(picker);
        check(!tracked && pulls == 2 && picker.Editor.Visibility == Visibility.Collapsed,
            "A scheduled pull cannot enable storage");
        Click(picker.ReadButton);
        WaitForPicker(picker);
        check(tracked && pulls == 3 && picker.Editor.Visibility == Visibility.Visible,
            "Enable interactive editor only after a verified selection");
        bool opened = false;
        EditorRequest? forwarded = null;
        picker.EditorRequested += (channel, selection, request) =>
        {
            opened = channel == reader && selection.Folders.Single().Identity == server.Selection.Identity &&
                selection.DefaultIdentity == server.Selection.Identity;
            forwarded = request;
            picker.Poll();
            check(picker.RefreshButton.IsEnabled, "No background Outlook query while editing");
        };
        Click(picker.Editor);
        check(opened && server.Saves == 0, "Opening an editor cannot send changes");
        check(picker.TryOpenEditor(new(NewTask: true)) && forwarded?.NewTask == true && server.Saves == 0,
            "Forward a panel request only to the verified Outlook session");
        picker.Poll();
        WaitForPicker(picker);
        check(pulls == 4 && tracked && server.Saves == 0, "Scheduled Outlook reads never write");
        picker.Track.IsChecked = false;
        check(!picker.TryOpenEditor(new(NewTask: true)), "No forwarding after unchecking local storage");
        picker.Poll();
        WaitForPicker(picker);
        check(picker.Watch.IsChecked == true && picker.Editor.Visibility == Visibility.Collapsed &&
            pulls == 5 && !tracked, "Disabling local copies keeps only read-only polling");
        picker.Close();
    }

    private static void CheckReconnect(string path, Action<bool, string> check)
    {
        var server = new TaskServer();
        int connects = 0, reads = 0;
        bool running = true, tracked = false;
        using var reader = new OutlookTaskReader(() =>
        {
            connects++;
            if (!running) throw new System.Runtime.InteropServices.COMException(null, unchecked((int)0x800401E3));
            return server.Connect();
        });
        var saved = new SavedConnections(path);
        OutlookWindow Open() => new(reader, (batch, track) =>
        {
            if (batch.Selection.Folders.Single().Identity != server.Selection.Identity ||
                batch.Snapshots.Single().State != OutlookState.Empty)
                throw new Exception("Unexpected folder");
            reads++;
            tracked = track;
        }, () => tracked = false, new SavedConnections(path));
        static OutlookState? Restore(OutlookWindow window)
        {
            var pending = window.RestoreAsync();
            WaitForPicker(window);
            return pending.GetAwaiter().GetResult();
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var first = Open();
        first.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        WaitForPicker(first);
        check(first.Folders.SelectedIndex == 0 && first.Track.IsChecked == true && reads == 0 && !saved.HasOutlook,
            "First use stages personal folders and editing without an implicit read or save");
        first.Track.IsChecked = false;
        Click(first.ReadButton);
        WaitForPicker(first);
        check(reads == 1 && !tracked && saved.LoadOutlook() == new SavedOutlook(server.Selection.Identity, false),
            "First success remembers the verified folder independently of task storage");
        first.Close();

        var second = Open();
        running = false;
        check(Restore(second) == OutlookState.NotRunning && reads == 1 && saved.HasOutlook,
            "Outlook starting later leaves the binding intact");
        running = true;
        check(Restore(second) == OutlookState.Empty && second.Folders.SelectedIndex == 0 && !tracked && reads == 2,
            "Reconnect to the saved folder without enabling local copies");
        int prior = connects;
        second.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        WaitForPicker(second);
        check(connects == prior && reads == 2, "Showing a restored picker never triggers a second read");
        second.Track.IsChecked = true;
        Click(second.ReadButton);
        WaitForPicker(second);
        second.Watch.IsChecked = false;
        second.Close();

        var third = Open();
        server.Account = "another";
        prior = connects;
        check(Restore(third) == OutlookState.FolderChanged && connects == prior + 1 && reads == 3 &&
            third.Folders.SelectedIndex == -1, "No task read from a replacement account with the same default list");
        server.Account = "fixture";
        check(Restore(third) == OutlookState.Empty && tracked && reads == 4 && third.Watch.IsChecked == true &&
            third.Editor.Visibility == Visibility.Visible && server.Saves == 0,
            "A new verified session resumes local copies and polling without writes");
        third.Track.IsChecked = false;
        check(saved.LoadOutlook()?.Track == false, "Disable future local task storage immediately");
        Click(third.Forget);
        prior = connects;
        third.Poll();
        WaitForPicker(third);
        check(connects == prior && !saved.HasOutlook && third.Folders.SelectedIndex == -1 && third.Remember.IsChecked == false,
            "Forget removes the selection and disconnects");
        third.Folders.SelectedIndex = 0;
        Click(third.ReadButton);
        WaitForPicker(third);
        check(reads == 5 && !saved.HasOutlook && !tracked, "Do not re-save while remembering is disabled");
        running = false;
        third.Poll();
        WaitForPicker(third);
        check(reads == 5 && third.Editor.Visibility == Visibility.Collapsed,
            "A missing Outlook instance does not publish a snapshot");
        running = true;
        third.Poll();
        WaitForPicker(third);
        check(reads == 6 && !saved.HasOutlook && !tracked && server.Saves == 0,
            "A session-only selection recovers on the next poll after Outlook returns");
        third.Close();

        saved.SaveOutlook(new(server.Selection.Identity, true));
        using var gate = new ManualResetEventSlim();
        using var delayed = new OutlookTaskReader(() =>
        {
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return server.Connect();
        });
        var closing = new OutlookWindow(delayed, (_, _) => reads++, () => { }, saved);
        var pending = closing.RestoreAsync();
        closing.Close();
        gate.Set();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!pending.IsCompleted && DateTime.UtcNow < deadline)
            closing.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        check(pending.IsCompletedSuccessfully && pending.Result == null && reads == 6 && saved.HasOutlook,
            "Closing a hidden picker during discovery cancels restoration without losing the binding");
    }

    private static void CheckToday(Action<bool, string> check)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var alarm = new DateTimeOffset(DateTime.Today.AddMinutes(10)).ToOffset(TimeSpan.FromHours(-12));
        var book = new CalendarBook(false, today);
        book.DisplayOutlookSnapshot("Combined", [
            new("day", "Tomorrow", today.AddDays(1), SourceId: "a"),
            new("due", "Deadline", today, SourceId: "b"),
            new("alarm", "Alarm", null, RemindAt: alarm, SourceId: "b"),
            new("all", "Both", today, RemindAt: alarm, SourceId: "a"),
            new("done", "Done", today, Completed: true, SourceId: "a"),
            new("past", "Old", today.AddDays(-1), SourceId: "a"),
            new("unknown", "Unknown", null, UnresolvedReminder: true, SourceId: "b")],
            lists: new() { ["a"] = "First", ["b"] = "Second" });
        var card = new TaskCard(book, new PanelState(), () => { });
        int Count() => card.Rows.Children.OfType<DockPanel>().Count();
        check(Count() == 6 && card.TodayFilter.IsChecked != true, "Default view unchanged");
        card.TodayFilter.IsChecked = true;
        check(Count() == 4 && card.Total.Text == "4", "Union across lists with local-day time and no duplicates");
        card.ToggleCompleted();
        check(Count() == 5 && card.Total.Text == "4", "Completed visibility remains independent of task filters");
        card.ScheduledFilter.IsChecked = true;
        check(card.TodayFilter.IsChecked == false && Count() == 6, "Scheduled includes dated tasks and independent alarms");
        card.FlaggedFilter.IsChecked = true;
        check(Count() == 0 && !card.ScheduledFilter.IsChecked!.Value, "No flags are inferred from Outlook");
        card.UrgentFilter.IsChecked = true;
        check(Count() == 0 && !card.FlaggedFilter.IsChecked!.Value, "Urgency is a separate field");
        card.UrgentFilter.IsChecked = false;
        check(Count() == 7 && book.Tasks.Count == 7, "Local view never changes the source");
        var combined = new CalendarBook(false, today);
        combined.DisplayReminders([
            new("one", "Flag", today.AddDays(-1), SourceId: "r", IsReminder: true, Flagged: true),
            new("two", "Alarm", today.AddDays(1), SourceId: "r", IsReminder: true, Urgent: true)],
            new Dictionary<string, string> { ["r"] = "Reminders" }, DateTimeOffset.Now);
        combined.DisplayOutlookSnapshot("Tasks", [new("three", "High", today, SourceId: "o", Priority: TaskPriority.High)],
            lists: new() { ["o"] = "Tasks" });
        var merged = new TaskCard(combined, new PanelState(), () => { });
        merged.FlaggedFilter.IsChecked = true;
        check(merged.Rows.Children.OfType<DockPanel>().Single().Tag is Todo { Id: "one" }, "Flags independent of importance");
        merged.UrgentFilter.IsChecked = true;
        check(merged.Rows.Children.OfType<DockPanel>().Single().Tag is Todo { Id: "two" }, "Only actual urgency");
        merged.TodayFilter.IsChecked = true;
        check(merged.Rows.Children.OfType<DockPanel>().Count() == 2, "Today includes overdue across providers");
        combined.ClearOutlookSnapshot();
        check(combined.TaskLists.Count == 1 && combined.Tasks.Count == 2 && combined.TaskStatus == null,
            "Disconnect Outlook preserves reminders");
        combined.DisplayReminders([], new Dictionary<string, string>(), null);
        check(combined.TaskList == null && combined.Tasks.Count == 0, "Disconnect both providers");
        void Sort(string label) => card.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "排序方式"))
            .Items.OfType<MenuItem>().Single(m => Equals(m.Header, label))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Todo[] examples = [
            new("b", "Bravo", today, Priority: TaskPriority.Low, CreatedAt: DateTime.Today),
            new("c", "Charlie", null, Priority: TaskPriority.High, CreatedAt: DateTime.Today.AddDays(-1)),
            new("a", "Alpha", today.AddDays(-1), Priority: TaskPriority.Normal)];
        Sort("标题");
        check(card.Sorted(examples).First().Title == "Alpha", "Sort tasks by title");
        Sort("创建日期");
        check(card.Sorted(examples).First().Id == "b" && card.Sorted(examples).Last().Id == "a",
            "Newest first, unknown creation last");
        Sort("优先级");
        check(card.Sorted(examples).First().Id == "c", "Important first");
        Sort("截止日期");
        Sort("反向排序");
        check(string.Join("", card.Sorted(examples).Select(t => t.Id)) == "bac", "Keep undated last on reverse");
        Sort("手动");
        var group = card.Sorted(book.Tasks.Where(t => !t.Completed)).ToArray();
        card.Reorder(group[^1], group[0], group);
        check(card.Sorted(book.Tasks).First() == group[^1] && card.Sorted(book.Tasks).Last().Completed,
            "Manual order never changes completion or source data");
    }

    private static void QuickTasks(string path, Action<bool, string> check)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var server = new TaskServer();
        var raw = new TaskServer.TaskObject(server) { Subject = "Quick" };
        raw.Save();
        using var reader = new OutlookTaskReader(server.Connect);
        var book = new CalendarBook(false, today);
        using var sessionOwner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        sessionOwner.ReadOutlook(server.Selection, reader.ReadForSyncAsync(server.Selection).GetAwaiter().GetResult(), true);
        var editor = sessionOwner.OutlookEditor(reader, server.Selection, () => true, () => { });
        var card = new TaskCard(book, new PanelState(), () => { }, sessionOwner);
        EditorRequest? captured = null;
        card.Edit += request => captured = request;
        EditorRequest Menu(string header)
        {
            card.Render();
            card.Rows.Children.OfType<DockPanel>().Single().ContextMenu.Items.OfType<MenuItem>()
                .Single(m => Equals(m.Header, header)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return captured!;
        }
        void Send(EditorRequest request)
        {
            var pending = editor.QuickAsync(request, default);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!pending.IsCompleted && DateTime.UtcNow < until)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            check(pending.IsCompleted && pending.GetAwaiter().GetResult()?.State == DispatchState.Confirmed &&
                editor.Queue.Drafts.Count == 0, "Direct desktop change writes and verifies without a draft");
        }
        var toggle = Menu("标记为完成");
        Send(toggle);
        try { editor.QuickTarget(toggle); throw new Exception("Stale item accepted"); }
        catch (ChangeRejected) { check(server.Saves == 2, "Stale menu must not write"); }
        check(raw.Complete && raw.MyDay == null, "No implicit day assignment");
        card.ToggleCompleted();
        EditorRequest Live()
        {
            var task = book.Tasks.Single();
            return new(Id: task.Id, Revision: task.Revision);
        }
        Send(Live() with { Command = ItemCommand.Due, Due = today });
        Send(Live() with { Command = ItemCommand.Priority, Priority = TaskPriority.High });
        check(raw.Complete && raw.Importance == 2 && book.Tasks.Single() is { Completed: true } current &&
            current.DueDate == today && current.Matches(TaskFilter.Today, today),
            "Quick commands preserve independent date, priority and completion");
        Send(Live() with { Completed = false });
        check(!book.Tasks.Single().Completed && server.Saves == 5, "Reopen without launching an editor");
    }

    private static void CheckReminder(string path, Action<bool, string> check)
    {
        var server = new TaskServer();
        var alert = new TaskServer.TaskObject(server)
        {
            ReminderSet = true, Alarm = new DateTime(2031, 7, 10, 8, 45, 0),
            DueDate = new DateTime(2031, 7, 11), Subject = "Fixture", Importance = 2, MyDay = DateTime.Today
        };
        alert.Save();
        using var reader = new OutlookTaskReader(server.Connect);
        var book = new CalendarBook(false, new DateOnly(2031, 7, 10));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var target = server.Selection;
        owner.ReadOutlook(target, reader.ReadAsync(target).GetAwaiter().GetResult(), false);
        check(!File.Exists(path) && book.Tasks.Single().RemindAt?.LocalDateTime == alert.Alarm &&
            book.Tasks.Single().Priority == TaskPriority.High,
            "Reminder time visible in memory without storing an account");
        void Read(bool unresolved)
        {
            owner.ReadOutlook(target, reader.ReadForSyncAsync(target).GetAwaiter().GetResult(), true);
            var task = book.Tasks.Single();
            var editor = owner.OutlookEditor(reader, target, () => true, () => { });
            var form = new AgendaWindow(editor, owner.Backup);
            form.Open(new(task.Id));
            check(task.UnresolvedReminder == unresolved && form.Fields.IsEnabled != unresolved && form.Save.IsEnabled != unresolved &&
                form.Priority.SelectedIndex == 2 && alert.BodyReads == 0 &&
                form.Due.SelectedDate == alert.DueDate && form.TaskReminder.Text.Contains(unresolved ? "核对" : "08:45") &&
                server.Saves == 1, "Only an unreadable reminder blocks editing. No background notes read");
            form.Close();
        }
        Read(false);
        alert.Alarm = null;
        alert.LastModificationTime = alert.LastModificationTime.AddHours(1);
        Read(true);
    }

    private static void CheckEditor(string path, Action<bool, string> check)
    {
        var server = new TaskServer();
        using var reader = new OutlookTaskReader(server.Connect);
        var book = new CalendarBook(false, new DateOnly(2031, 10, 1));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var target = server.Selection;
        var snapshot = reader.ReadForSyncAsync(target).GetAwaiter().GetResult();
        owner.ReadOutlook(target, snapshot, true);
        var scanned = owner.Access.Available.Single().LastRead;
        bool active = true;
        var view = new PanelState();
        using var updates = new UpdateCheck();
        var settings = new SettingsWindow(view, book, false, () => { }, () => { }, () => { }, () => { },
            () => { }, updates, default);
        bool pendingTracked = false;
        var session = owner.OutlookEditor(reader, target, () => active, () =>
        {
            settings.Sync();
            pendingTracked |= book.TaskStatus?.Pending == 1;
            check(!settings.LastRead.Text.Contains("待处理"), "Routine synchronization stays out of settings");
        });
        var window = new AgendaWindow(session, owner.Backup, _ => ReviewAction.Local);
        void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var timeout = DateTime.UtcNow.AddSeconds(6);
            while ((window.Busy || !window.Delivery.IsCompleted) && DateTime.UtcNow < timeout)
                window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (window.Busy || !window.Delivery.IsCompleted) throw new TimeoutException("Task editor did not finish");
        }
        window.Open(new(NewTask: true));
        check(window.NewEvent.Visibility == Visibility.Collapsed && !window.Done.IsEnabled &&
            window.HasDue.IsEnabled && window.HasAlarm.IsEnabled && window.Notes.IsReadOnly, "Ordinary task fields enabled");
        window.Subject.Text = "offline fixture";
        window.HasDue.IsChecked = true;
        window.Due.SelectedDate = new DateTime(2031, 10, 5);
        window.HasAlarm.IsChecked = true;
        window.AlarmDate.SelectedDate = new DateTime(2031, 10, 4);
        window.AlarmClock.Text = "08:47:09";
        window.Priority.SelectedIndex = 2;
        check(window.FlushChanges() && server.Saves == 0 && session.Queue.Drafts.Count == 1,
            "Typing preserves the local draft before completion");
        Click(window.Save);
        check(server.Saves == 1 && server.Added == 1 && !window.Message.Text.Contains("正在") &&
            session.Queue.Outstanding.Count == 0 && book.Tasks.Count == 1, "One click and one provider readback");
        check(server.Item?.DueDate.Day == 5 && server.Item.Alarm == new DateTime(2031, 10, 4, 8, 47, 9) &&
            server.Item.Importance == 2 && server.Item.BodyReads == 0, "Dated WPF task and independent alarm round trip");
        check(book.TasksReadAt == scanned, "Saving a task must not advance the last complete Outlook scan");
        check(pendingTracked && book.TaskStatus?.Pending == 0,
            "A pending change clears after a verified response");
        var id = book.Tasks.Single().Id;
        var state = new PanelState();
        var card = new TaskCard(book, state, () => { }, owner);
        EditorRequest? edit = null;
        card.Edit += request => edit = request;
        Click(card.Add);
        check(edit?.NewTask == true && server.Saves == 1, "Task add requests a draft only");
        var row = card.Rows.Children.OfType<DockPanel>().Single();
        var actions = row.ContextMenu.Items.OfType<MenuItem>().ToArray();
        check(actions.Any(a => (string)a.Header == "详细信息") && actions.Any(a => (string)a.Header == "删除…"),
            "Item menu includes details and a guarded delete");
        var high = actions.Single(a => (string)a.Header == "优先级").Items.OfType<MenuItem>().First();
        high.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(edit is { Command: ItemCommand.Priority, Priority: TaskPriority.High } && server.Saves == 1,
            "Right-click action prepares an edit without submitting");
        Click(row.Children.OfType<Button>().Single());
        check(card.IsExpanded(id) && WidgetChecks.Children(card.Rows).OfType<TextBox>().Any(),
            "Single click expands an Outlook task without submitting or opening a separate editor");
        card.CloseInline();
        card.Render();
        row = card.Rows.Children.OfType<DockPanel>().Single();
        var toggle = row.Children.OfType<CheckBox>().Single();
        toggle.IsChecked = true;
        check(toggle.IsChecked == true && edit?.Completed == true && edit.Id == id &&
            server.Saves == 1, "Panel previews completion immediately without mutating the provider from the control");
        window.Open(edit! with { Revision = edit!.Revision + 1 });
        check(window.Done.IsChecked == false && !window.Busy, "Stale circle cannot preselect a status change");
        window.Open(edit!);
        check(window.Done.IsChecked == true && server.Saves == 1, "Task completion remains an unsubmitted preview");
        Click(window.Save);
        check(book.Tasks.Single().Completed && server.Item!.Complete && server.Added == 1 &&
            window.Delete.Visibility == Visibility.Collapsed, "Complete original without a delete action");
        card.Render();
        check(card.ContextMenu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "显示完成项目")), "Completion filter lives in the blank-area menu");
        state.Privacy = true;
        card.Render();
        check(card.Add.Visibility == Visibility.Collapsed && !card.Rows.Children.OfType<DockPanel>().Any(),
            "Private panel does not expose account actions");
        state.Privacy = false;
        state.Paused = true;
        card.Render();
        check(card.Add.Visibility == Visibility.Collapsed, "Paused accounts cannot offer a writable task shortcut");
        server.Item!.Subject = "phone";
        Click(window.Reload);
        check(book.TasksReadAt > scanned && book.TasksReadAt == owner.Access.Available.Single().LastRead,
            "Only a successful Outlook pull advances the displayed scan time");
        check(book.Tasks.Single(t => t.Id == id).Title == "phone", "Refresh original with a phone change");
        window.Open(new(id));
        window.Subject.Text = "new value";
        active = false;
        Click(window.Save);
        check(server.Saves == 2 && server.Item.Subject == "phone", "Permission rechecked at save");
        active = true;
        server.Item.Subject = "phone 2";
        Click(window.Save);
        check(server.Saves == 2 && window.Message.Text.Contains("冲突"), "Concurrent update not overwritten");
        Click(window.Save);
        check(server.Saves == 3 && book.Tasks.Single().Title == "new value", "Resolve and reconfirm");
        server.LoseReply = true;
        window.Subject.Text = "lost response";
        Click(window.Save);
        check(server.Saves == 4 && window.Message.Text.Contains("待核对"), "Tomorrow uncertain state");
        check(settings.LastRead.Text.Contains("待核对 1") && !settings.LastRead.Text.Contains("待处理") &&
            !settings.LastRead.Text.Contains("lost response"), "Uncertain changes have a separate, redacted count");
        state.Paused = false;
        card.Render();
        check(card.Caption.ToolTip is string status && status.Contains("待核对 1") && status.Contains($"{book.TasksReadAt:M/d HH:mm}"),
            "Task header retains the last scan and highlights uncertainty");
        state.Privacy = true;
        card.Render();
        check(card.SmartLists.Visibility == Visibility.Collapsed && !card.Caption.ToolTip.ToString()!.Contains("待核对"),
            "No task counts remain on the private card or in its tooltip");
        view.Privacy = true;
        settings.Sync();
        check(!settings.LastRead.Text.Contains("待核对") && !settings.LastRead.Text.Contains("上次读取"),
            "Privacy hides snapshot times and change counts");
        view.Privacy = false;
        server.LoseReply = false;
        Click(window.Reload);
        check(server.Saves == 4 && session.Queue.Outstanding.Count == 0 &&
            book.Tasks.Single().Title == "lost response", "Refresh verifies a lost reply without another save");
        check(!settings.LastRead.Text.Contains("待核对") && settings.LastRead.Text.Contains("上次读取"),
            "Reconciliation clears the uncertainty indicator without a second send");
        settings.Close();
        window.Close();
    }
}
