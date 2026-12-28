using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void OfflineReminders(Action<bool, string> check, string root, Action<Task> wait)
    {
        static string Id() => Guid.NewGuid().ToString("N");
        string path = Path.Combine(root, "outbox");
        var store = new SavedConnections(path);
        var fake = new Fake();
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var workspace = new AccountWorkspace(book, () => throw new Exception("Not Outlook"), store, fake);
        var manager = workspace.Reminders!;
        var health = manager.Warnings = new();
        var problems = new List<string>();
        health.Show = problems.Add;
        var undo = new TaskCompletionSource<bool>();
        var actions = workspace.ReminderUI = new ReminderActions(manager, new(1, 1), () => default, (_, _) => undo.Task, () => { });
        var queue = manager.Delivery!;
        queue.Delay = (_, _) => Task.CompletedTask;
        wait(manager.SetActiveAsync(true));
        wait(manager.ConnectAsync(new("import", "CN", Session: "fixture"), null, default));
        var account = manager.Account("CN");
        var saved = fake.Data["CN"];
        var source = saved.Lists[0];
        var original = saved.Tasks.Single();
        var versions = new List<ReminderChange>();
        var hold = new TaskCompletionSource<ReminderBatch>();
        int fails = 0;
        string reason = "network";
        bool delayed = true;
        ReminderBatch Accept(ReminderChange c)
        {
            var tasks = saved.Tasks.ToList();
            var lists = saved.Lists.ToList();
            var id = c.Id ?? Id();
            var patch = c.Patch;
            switch (c.Action)
            {
                case "create":
                    tasks.Add(new ReminderItem { Id = id, Version = Id(), Title = (string)patch!["title"]!,
                        Notes = patch.GetValueOrDefault("notes") as string ?? "", SourceId = c.SourceId,
                        Editable = true, Flagged = false, Urgent = false });
                    break;
                case "edit":
                    int index = tasks.FindIndex(t => t.Id == c.Id);
                    var previous = tasks[index];
                    check(previous.Version == c.Version && c.SourceId == previous.SourceId, "Dependent changes use the actual acknowledged revision");
                    tasks[index] = previous with { Version = Id(), Title = patch!.GetValueOrDefault("title") as string ?? previous.Title,
                        Flagged = patch!.GetValueOrDefault("flagged") as bool? ?? previous.Flagged,
                        Completed = patch!.GetValueOrDefault("completed") as bool? ?? previous.Completed,
                        SourceId = patch!.GetValueOrDefault("destination") as string ?? previous.SourceId };
                    break;
                case "createList":
                    lists.Add(new(id, (string)patch!["name"]!, null, true) { Version = Id(), SectionsLoaded = true });
                    break;
                case "delete": tasks.RemoveAll(t => t.Id == id); break;
                default: throw new Exception("Unexpected fixture request");
            }
            saved = new() { Account = saved.Account, Backend = saved.Backend, Session = saved.Session, ChangedId = id,
                Tasks = [.. tasks], Lists = [.. lists], CanUrgent = true };
            fake.Data["CN"] = saved;
            return saved;
        }
        fake.OnWrite = c =>
        {
            versions.Add(c);
            if (fails-- > 0) throw new ReminderException(reason);
            return delayed ? hold.Task : Task.FromResult(Accept(c));
        };
        var editor = new ReminderEditor(manager, manager.Target(source.Id)!, null, actions.WriteAsync);
        bool closed = false;
        editor.Closed += (_, _) => closed = true;
        editor.TitleInput.Text = "周六看展";
        editor.NotesInput.Text = "取票后进馆";
        check(!WidgetChecks.Children(editor).OfType<ProgressBar>().Any(), "No save progress bar");
        var finish = editor.SubmitAsync(true);
        check(finish.IsCompletedSuccessfully && finish.Result && closed && versions.Count == 0 &&
            book.Tasks.Any(t => t.Title == "周六看展") && !manager.AutomationTasks().Any(t => t.Title == "周六看展"),
            "The form closes and the widget updates before sending, automation sees verified rows only");
        var created = manager.Item(book.Tasks.Single(t => t.Title == "周六看展").Id)!;
        var pending = store.LoadReminderQueue(saved.Account);
        check(pending.Single().Change.Patch!["notes"] as string == "取票后进馆" &&
            !File.ReadAllText(Directory.GetFiles(Path.Combine(path, "Reminders")).Single(), Encoding.UTF8).Contains("取票后进馆"),
            "Encrypted outbox retains the submitted fields across a new load");
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        check(versions.Count == 1 && store.LoadReminderQueue(saved.Account).Single().Sent,
            "The sent marker reaches disk before waiting for a response");
        actions.Complete(created);
        check(book.Tasks.Single(t => t.Id == created.Id).Completed &&
            actions.CanEdit(original) && !hold.Task.IsCompleted, "A second edit is local while the first is in flight");
        delayed = false;
        hold.SetResult(Accept(versions.Single()));
        wait(queue.DrainAsync(account));
        var confirmed = saved.Tasks.Single(t => t.Title == "周六看展");
        check(versions.Count == 2 && confirmed.Id != created.Id && confirmed.Completed && manager.Item(created.Id) == null &&
            manager.Item(confirmed.Id)?.Completed == true && store.LoadReminderQueue(saved.Account).Length == 0,
            "Temporary reminder identity rebases the dependent change without duplicating it");
        queue.Stage(ReminderChange.Delete(original), default);
        check(!book.Tasks.Any(t => t.Id == original.Id) && saved.Tasks.Contains(original), "Deleted reminder vanishes immediately");
        undo.SetResult(false);
        wait(queue.DrainAsync(account));
        check(manager.Item(original.Id) == original && versions.Count == 2, "Undo never contacts the writer");
        fails = 2;
        actions.Complete(original);
        wait(queue.DrainAsync(account));
        health.Flush();
        check(versions.Count == 5 && manager.Item(original.Id)!.Completed && problems.Count == 0, "Two connection failures remain invisible");
        var live = manager.Item(original.Id)!;
        fails = 3;
        queue.Stage(ReminderChange.Edit(live, new Dictionary<string, object?> { ["title"] = "继续编辑" }), default);
        wait(queue.DrainAsync(account));
        health.Flush();
        check(versions.Count == 8 && problems.Count == 1 && store.LoadReminderQueue(saved.Account).Single().Sent == false &&
            book.Tasks.Single(t => t.Id == live.Id).Title == "继续编辑", "Third failure alerts once and preserves the local projection");
        wait(manager.SetActiveAsync(false));
        check(!book.Tasks.Any(), "Suspending hides the queue");
        wait(manager.SetActiveAsync(true));
        check(saved.Tasks.Single(t => t.Id == live.Id).Title == "继续编辑" && versions.Count == 9 &&
            store.LoadReminderQueue(saved.Account).Length == 0, "Restoring the account replays only a known unsent change");
        fails = 1;
        reason = "uncertain";
        var draft = ReminderChange.Create(source.Id, new Dictionary<string, object?> { ["title"] = "待核对" });
        queue.Stage(draft, default);
        wait(queue.DrainAsync(account));
        wait(manager.RefreshAllAsync());
        health.Flush();
        check(versions.Count == 10 && problems.Count == 2 && queue.Reviews.Single().Problem == "uncertain" &&
            !book.Tasks.Any(t => t.Title == "待核对"), "Lost create acknowledgements use readback only and preserve a separate draft");
        var menu = new AppMenu();
        actions.AddRecovery(menu);
        check(menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "核对本机副本")).Items.Count == 1,
            "Only items requiring manual review appear in the recovery menu");
        var copySource = manager.AccessSources().Single(s => s.Id == source.Id);
        var copy = actions.LocalCopies(copySource, (_, _) => { }, workspace.Access).Single();
        check(copy.Title == "待核对" && copy.Discard != null &&
            !actions.LocalCopies(copySource with { AccountId = "other" }, (_, _) => { }, workspace.Access).Any(),
            "Only the matching account and source can list this local copy");
        copy.Discard!();
        check(!queue.Reviews.Any() && versions.Count == 10, "Discard never resubmits an uncertain create");
        var list = queue.Stage(ReminderChange.CreateList(saved.Account, "临时列表"), default);
        check(book.TaskLists.ContainsKey(list.ChangedId!) && !manager.AccessSources().Any(s => s.Id == list.ChangedId),
            "A local list is visible on the desktop without granting automation access");
        queue.Stage(ReminderChange.Create(list.ChangedId!, new Dictionary<string, object?> { ["title"] = "取快递" }), default);
        wait(queue.DrainAsync(account));
        var destination = saved.Lists.Single(l => l.Name == "临时列表");
        check(versions.Count == 12 && saved.Tasks.Single(t => t.Title == "取快递").SourceId == destination.Id &&
            destination.Id != list.ChangedId, "New list identity is reconciled before its first task is delivered");
        undo = new();
        queue.Stage(ReminderChange.DeleteList(destination), default);
        check(!book.TaskLists.ContainsKey(destination.Id) && !book.Tasks.Any(t => t.Title == "取快递"),
            "List and members leave the preview together");
        undo.SetResult(false);
        wait(queue.DrainAsync(account));
        check(book.TaskLists.ContainsKey(destination.Id) && book.Tasks.Any(t => t.Title == "取快递") &&
            versions.Count == 12, "Undo restores the complete list without contacting a provider");
        var interrupted = new PendingReminder(Id(), "CN", saved.Account, saved.Backend, draft, DateTimeOffset.Now, Sent: true);
        wait(manager.SetActiveAsync(false));
        store.SaveReminderQueue(saved.Account, [interrupted]);
        wait(manager.SetActiveAsync(true));
        check(versions.Count == 12 && queue.Reviews.Single().Key == interrupted.Key, "Restart cannot replay an interrupted create");
        manager.Warnings.Reset();
    }
}
