using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    internal static void Run(Action<bool, string> check, string? path = null)
    {
        var folder = Directory.CreateTempSubdirectory("WindowsCalendar-Reminders-");
        try
        {
            EventSheets(check, folder.FullName, path);
            MacReminderChecks.Run(check, path);
            MacCalendarChecks.Run(check, path);
            MacNotesChecks.Run(check, path);
            var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
            var fake = new Fake();
            var store = new SavedConnections(folder.FullName);
            using var dav = new LegacyServer();
            using var owner = new AccountWorkspace(book, () => throw new Exception("Not Outlook"), store, fake,
                new LegacyReminderClient(dav));
            var manager = owner.Reminders!;
            void Wait(Task task)
            {
                var timeout = DateTime.UtcNow.AddSeconds(3);
                while (!task.IsCompleted && DateTime.UtcNow < timeout)
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                check(task.IsCompleted, "No unbounded reminder operation");
                task.GetAwaiter().GetResult();
            }
            void Fails(string code, Func<Task> action)
            {
                try { Wait(action()); throw new InvalidOperationException("Expected refusal"); }
                catch (ReminderException e) { check(e.Code == code, $"Reject {code}"); }
            }

            DesktopDeliveryChecks(check, folder.FullName, Wait);
            OfflineReminders(check, folder.FullName, Wait);
            Wait(manager.SetActiveAsync(true));
            check(fake.Calls == 0 && book.Tasks.Count == 0, "No automatic adoption or network for a new profile");
            book.DisplayOutlookSnapshot("O", [new("outlook", "Outlook", null, SourceId: "o")],
                lists: new Dictionary<string, string> { ["o"] = "O" });
            foreach (var region in new[] { "CN", "US" })
                Wait(manager.ConnectAsync(new("import", region, Session: "fake"), null, default));
            check(book.Tasks.Count == 3 && book.TaskLists.Count == 4 && book.TaskStatus != null &&
                book.RemindersReadAt != null, "Outlook and two independent iCloud accounts");
            check(owner.Access.Available.Count(s => s.Kind == SourceKind.Reminders) == 3 && owner.Access.Granted.Count == 0,
                "No automatic grant to assistants");
            var cn = manager.Account("CN");
            var us = manager.Account("US");
            var list = cn.Batch!.Lists.First();
            var item = cn.Batch.Tasks.Single();
            var legacy = us.Batch!.Tasks.Single();
            var desktop = book.Tasks.Single(t => t.Id == item.Id);
            check(desktop.IsReminder && desktop.Flagged == true && desktop.Urgent == true && desktop.ReminderVersion == item.Version &&
                desktop.Priority is TaskPriority.Normal && desktop.RemindAt != null, "Projection keeps independent states");
            check(manager.Target(legacy.SourceId)?.Writable == false && manager.Target(list.Id)?.Writable == true,
                "Legacy source is read-only");
            var left = new SavedICloud("WEST@example.invalid", "fixture-app", false, [], null, false);
            var right = new SavedICloud("east@example.invalid", "fixture-east", true, [], null, false);
            store.SaveAccounts([right, left]);
            check(manager.DisplayOrder().Select(pair => pair.Account).SequenceEqual([cn, us]) &&
                manager.CanUseCalendarLogin(us), "Name matching uses calendar order, not geography or casing");
            store.SaveAccounts([left, right]);
            NotesAccounts(check, manager, cn, fake, folder.FullName, path, Wait);
            Controls(check, owner, book, fake, path);
            var accountWindow = new ReminderAccountsWindow(manager, _ => true);
            check(accountWindow.Region.SelectedIndex == 0 &&
                accountWindow.Region.Items.Cast<string>().SequenceEqual(["账户 1 · WEST@example.invalid", "账户 2 · east@example.invalid"]) &&
                accountWindow.Lists.Children.Count == 1 && accountWindow.Summary.Text.Contains("只读") &&
                accountWindow.UseCalendar.Visibility == Visibility.Visible &&
                accountWindow.Lists.Children.OfType<CheckBox>().All(c => c.MinHeight >= 32),
                "Local account names and list numbers align with calendars without implicit credential reuse");
            accountWindow.Region.SelectedIndex = 1;
            check(accountWindow.Lists.Children.Count == 2 && accountWindow.Summary.Text.Contains("CloudKit") &&
                accountWindow.Legacy.Visibility == Visibility.Collapsed, "Mainland selection shows private lists");
            accountWindow.SelectAllLists.ToggleSelection();
            check(accountWindow.SelectAllLists.IsChecked == false && cn.Saved!.Visible.Length == 2,
                "Bulk visibility selection is staged independently of saved connections");
            accountWindow.Close();
            var sources = owner.Access.Available.Where(s => s.Kind == SourceKind.Reminders &&
                s.AccountId == cn.Batch!.Account).ToArray();
            owner.Permissions.Apply(sources, false, false, []);
            bool Granted() => owner.Access.Granted.Select(s => s.Id).ToHashSet().SetEquals(sources.Select(s => s.Id));
            check(sources.Length == 2 && Granted() && !owner.Access.HasWrite, "Read-only opt-in for a reminder account");
            var before = fake.Calls;
            Fails("target", () => manager.SaveAsync(ReminderChange.Edit(item,
                new Dictionary<string, object?> { ["destination"] = legacy.SourceId }), default));
            Fails("readonly", () => manager.SaveAsync(ReminderChange.Delete(legacy), default));
            Fails("conflict", () => manager.SaveAsync(ReminderChange.Delete(item) with { Version = "old" }, default));
            check(fake.Calls == before, "Stale and cross-account commands stop before the worker");

            manager.SetLocalSection(item, "本机分区");
            check(store.LoadReminders("CN")?.Sections[item.Id] == "本机分区" && !File.ReadAllText(
                Path.Combine(folder.FullName, "reminders-CN.secrets.dpapi"), Encoding.UTF8).Contains("synthetic-secret"),
                "Persist user-scoped encrypted sessions and local sections");
            manager.Select(cn, [], false);
            check(book.Tasks.Count == 2 && Granted() && !store.LoadReminders("CN")!.Refresh &&
                manager.AutomationTasks().Any(t => t.Id == item.Id),
                "Hiding all lists changes only the desktop and leaves explicit grants intact");
            manager.Preferences(list.Id).Change(true, true, null);
            check(manager.Preferences(list.Id) is { Refresh: true, Visible: true, CanSetDefault: false } &&
                store.LoadReminders("CN")!.Visible.SequenceEqual([list.Id]), "Apply a single reminder list preference");
            check(Granted(), "Revealing one list leaves account access unchanged");
            fake.Error = "uncertain";
            Fails("uncertain", () => manager.SaveAsync(ReminderChange.Delete(item), default));
            check(!cn.Live && us.Live && owner.Access.Granted.Count == 0 && book.Tasks.Count == 3,
                "Uncertain write retains the snapshot but blocks edits and sharing");
            Fails("readonly", () => manager.SaveAsync(ReminderChange.Delete(item), default));
            fake.Error = null;
            Wait(manager.RefreshAsync(cn));
            check(cn.Live && Granted(), "Recover from uncertainty by reading");
            fake.Pending = new();
            var late = manager.RefreshAsync(cn);
            Wait(manager.SetActiveAsync(false));
            fake.Pending.SetResult(fake.Data["CN"]);
            fake.Pending = null;
            try { Wait(late); throw new InvalidOperationException("Expected cancellation"); }
            catch (OperationCanceledException) { }
            check(cn.Batch == null && owner.Access.Granted.Count == 0 && book.Tasks.Single().Id == "outlook",
                "A response after pausing cannot repopulate the widget");
            Wait(manager.SetActiveAsync(true));
            check(manager.Section(item) == "本机分区" && manager.Target(list.Id)?.Writable == true && book.Tasks.Count == 3,
                "Resume same selected lists with their encrypted settings");
            var legacyWindow = new ReminderAccountsWindow(manager);
            legacyWindow.UseCalendar.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(us.Batch?.Backend == "caldav" && store.LoadReminders("US")?.DavPassword == "fixture-app" &&
                legacyWindow.Summary.Text.Contains("CalDAV") && !File.ReadAllText(
                    Path.Combine(folder.FullName, "reminders-US.secrets.dpapi"), Encoding.UTF8).Contains("fixture-app"),
                "Explicit enrollment verifies CalDAV before saving a separate encrypted credential");
            if (path != null) Picture(path, "connected", (FrameworkElement)legacyWindow.Content, 462, 570);
            legacyWindow.Close();
            store.SaveAccounts([right]);
            Wait(manager.SetActiveAsync(false));
            Wait(manager.SetActiveAsync(true));
            check(us.Live && us.Batch?.Backend == "caldav" && manager.Target(legacy.SourceId)?.Writable == true &&
                !manager.CanUseCalendarLogin(us) && manager.AccessSources().Single(s => s.Id == legacy.SourceId).CanWrite &&
                !owner.Access.CanWrite(legacy.SourceId),
                "Calendar removal keeps editing after restart without granting automation writes");
            Wait(manager.SaveAsync(ReminderChange.Create(legacy.SourceId, new Dictionary<string, object?>
                { ["title"] = "Check" }), default));
            var created = us.Batch!.Tasks.Single();
            check(created.Editable && fake.Last is { Mode: "read", Change: null, Login: null } && dav.Writes == 1,
                "Only the CalDAV client writes legacy tasks");
            var editor = new ReminderEditor(manager, manager.Target(created.SourceId)!, created, manager.SaveAsync);
            check(editor.Save.IsEnabled && editor.UseDate.IsEnabled && editor.UseTime.IsEnabled &&
                editor.Priority.IsEnabled && !editor.Flag.IsEnabled && !editor.Urgent.IsEnabled &&
                !editor.PickImage.IsEnabled && !editor.Subtasks.IsEnabled && editor.TagsInput.IsReadOnly &&
                editor.BuildChange() == null, "Legacy editor offers only supported changes");
            editor.Close();
            var legacyMenu = owner.ReminderUI!.Menu(created);
            check(legacyMenu.Delete.IsEnabled && !legacyMenu.Flag.IsEnabled &&
                legacyMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "截止日期")).IsEnabled &&
                !legacyMenu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "移至列表")).IsEnabled,
                "Legacy context menu respects CalDAV capabilities");
            Wait(manager.SaveAsync(ReminderChange.Delete(created), default));
            var authorized = owner.Access.Available.Single(s => s.Id == legacy.SourceId);
            owner.Permissions.Apply([.. sources, authorized], false, false, [authorized.Id], deletable: [authorized.Id]);
            manager.Select(us, [], true);
            var davCreate = manager.PrepareReminder(authorized, "task_create", JsonSerializer.SerializeToElement(new
                { sourceId = authorized.Id, title = "核对采购清单", dueDate = "2031-04-20" }));
            var newTask = davCreate.Submit(default);
            Wait(newTask);
            check(us.Batch!.Tasks.Single() is { Title: "核对采购清单" } saved && saved.Version == newTask.Result.Version &&
                saved.Id == newTask.Result.Id && fake.Last is { Mode: "read", Change: null, Login: null } &&
                manager.Item(saved.Id) == null && dav.Writes == 3,
                "Authorized hidden CalDAV list writes via the local client and verifies the new version");
            var davDelete = manager.PrepareReminder(authorized, "task_delete", JsonSerializer.SerializeToElement(new
                { id = newTask.Result.Id, ifVersion = newTask.Result.Version }));
            Wait(davDelete.Submit(default));
            check(dav.Writes == 4 && dav.Value == null && us.Batch.Tasks.Length == 0,
                "CalDAV confirms deletion by the same opaque item ID");
            owner.Permissions.Apply(sources, false, false, []);
            manager.Select(us, [legacy.SourceId], true);
            dav.RejectLogin = true;
            Wait(manager.RefreshAsync(us));
            int rejectedReads = dav.Reads;
            Wait(manager.RefreshAsync(us));
            check(us.Live && us.DavIssue == "davPassword" && dav.Reads == rejectedReads &&
                !manager.Target(legacy.SourceId)!.Writable, "Do not resubmit rejected credentials automatically");
            dav.RejectLogin = false;
            Wait(manager.EnableEditingAsync(us, "fixture-reset", default));
            check(manager.Target(legacy.SourceId)!.Writable && store.LoadReminders("US")?.DavPassword == "fixture-reset",
                "A replacement app-specific password works with no calendar connection");
            dav.NoMatch = true;
            Wait(manager.RefreshAsync(us));
            check(us.Live && us.DavIssue == "davList" && !manager.Target(legacy.SourceId)!.Writable &&
                manager.Item(legacy.Id) != null, "Unmatched collection falls back to read-only legacy data");
            store.SaveAccounts([left, right]);
            manager.Forget(us);
            check(store.LoadAccounts().Select(a => (a.Account, a.Password)).SequenceEqual(
                [(left.Account, left.Password), (right.Account, right.Password)]),
                "Forgetting reminders preserves calendar connections");
            check(!store.HasReminders("US") && store.HasReminders("CN") && book.Tasks.Count == 2,
                "Forgetting one region keeps the other and Outlook");
            book.ClearOutlookSnapshot();
            check(book.Tasks.Single().Id == item.Id && book.TaskStatus == null && Granted(),
                "Reminder-only account needs no Outlook database");
            check(!manager.MultipleAccounts && manager.DisplayList(list.Id, "") == list.Name,
                "A single account needs no regional label");
            var batch = fake.Data["CN"];
            var fresh = new ReminderList(Guid.NewGuid().ToString("N"), "新清单", null, true)
                { Version = Guid.NewGuid().ToString("N") };
            ReminderBatch Add(ReminderList extra) => new()
            {
                Account = batch.Account, Session = batch.Session, Backend = batch.Backend, LoginName = batch.LoginName,
                Tasks = batch.Tasks, Lists = [.. batch.Lists, extra], ChangedId = extra.Id
            };
            fake.Data["CN"] = Add(fresh);
            Wait(manager.SaveAsync(ReminderChange.CreateList(cn.Saved!.Account, fresh.Name), default));
            check(manager.Target(fresh.Id)?.Writable == true && manager.Target(batch.Lists[1].Id) == null &&
                sources.All(s => owner.Access.Granted.Any(g => g.Id == s.Id)) && !owner.Access.HasWrite &&
                fake.Last?.Change?.Action == "createList",
                "New lists follow the account and preserve the read-only grant and presentation preferences");
            Fails("conflict", () => manager.SaveAsync(ReminderChange.DeleteList(fresh with { Version = "stale" }), default));
            Wait(manager.SaveAsync(ReminderChange.CreateSection(list, "旅行"), default));
            check(fake.Last?.Change is { Action: "createSection", RequestId: not null } section &&
                section.Version == list.Version, "An empty section is bound to its exact parent list");
            manager.Select(cn, [], true);
            fake.Data["CN"] = Add(fresh with { Id = Guid.NewGuid().ToString("N") });
            Wait(manager.RefreshAsync(cn));
            check(!manager.Targets.Any() && !cn.CanManage, "A disabled account stays hidden on discovery");
            manager.Forget(cn);
            check(owner.Access.Granted.Count == 0 && book.TaskList == null, "Disconnect removes the last reminder list");
        }
        finally { folder.Delete(true); }
    }

    private sealed partial class Fake : IRemindersClient, INotesClient
    {
        public bool Installed => true;
        internal int Calls { get; private set; }
        internal string? Error;
        internal TaskCompletionSource<ReminderBatch>? Pending;
        internal readonly Dictionary<string, ReminderBatch> Data = new() { ["CN"] = Batch(true), ["US"] = Batch(false) };
        internal ReminderRequest? Last;
        internal Func<ReminderChange, Task<ReminderBatch>>? OnWrite;

        public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
        {
            Last = request;
            Calls++;
            if (Error != null) throw new ReminderException(Error);
            if (request.Change != null && OnWrite != null) return OnWrite(request.Change);
            return Pending?.Task ?? Task.FromResult(Data[request.Region]);
        }

        private static ReminderBatch Batch(bool cloud)
        {
            static string Key() => Guid.NewGuid().ToString("N");
            var account = Key();
            var source = new ReminderList(cloud ? Key() : LegacyTodo.Key(account, LegacyServer.Id), "提醒", "#FF9500", cloud) { SectionsLoaded = cloud, Version = cloud ? Key() : null };
            var today = DateTime.Today;
            return new()
            {
                Backend = cloud ? "cloudkit" : "legacy", Account = account, Session = "synthetic-secret",
                LoginName = cloud ? "east@example.invalid" : "west@example.invalid",
                CanUrgent = cloud, Lists = cloud ? [source, new(Key(), "工作", "#3867F3", true)] : [source],
                Tasks = [new()
                {
                    Id = Key(), SourceId = source.Id, Title = cloud ? "准备周末的野餐" : "取图书馆的预订书",
                    Notes = cloud ? "记得带毯子和水" : "", Url = "", Version = Key(),
                    DueDate = cloud ? DateOnly.FromDateTime(today) : null, Time = cloud ? today.AddHours(17) : null,
                    Editable = cloud, CanSection = cloud, CanTags = cloud, CanUrl = cloud, CanSchedule = cloud,
                    CanUrgent = cloud, CanLocation = cloud, Priority = cloud ? 5 : 0,
                    Urgent = cloud ? true : null, Flagged = cloud ? true : null, Tags = cloud ? ["周末", "出行"] : []
                }]
            };
        }
    }
}
