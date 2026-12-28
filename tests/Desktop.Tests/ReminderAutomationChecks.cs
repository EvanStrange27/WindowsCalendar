using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static class ReminderAutomationChecks
{
    private static string Key() => Guid.NewGuid().ToString("N");

    private sealed class Source : IRemindersClient
    {
        public bool Installed => true;
        private readonly string owner = Key();
        internal readonly ReminderList Main = new(Key(), "阅读", null, true);
        internal readonly ReminderList Hidden = new(Key(), "阅读", null, true);
        internal readonly ReminderList ReadOnly = new(Key(), "归档", null, false);
        internal int Writes, Reads;
        internal bool WrongResult;
        internal ReminderItem? Row;
        internal ReminderChange? Last;

        public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string? id = null;
            if (request.Change is { } c)
            {
                Writes++;
                Last = c;
                if (request.Mode != "write" || request.Account != owner || c.SourceId != Hidden.Id ||
                    c.Id != Row?.Id || c.Version != Row?.Version) throw new ReminderException("conflict");
                id = c.Id ?? Key();
                var p = c.Patch;
                T Value<T>(string key, T fallback) => p?.TryGetValue(key, out var value) == true ? (T)value! : fallback;
                var date = Value("dueDate", Row?.DueDate?.ToString("yyyy-MM-dd"));
                var time = Value("time", Row?.Time?.LocalDateTime.ToString("HH:mm"));
                Row = c.Action == "delete" ? null : new()
                {
                    Id = id, Version = Key(), SourceId = Hidden.Id,
                    Title = WrongResult ? "未正确保存" : Value("title", Row?.Title ?? ""),
                    Completed = Value("completed", Row?.Completed ?? false), Notes = Value("notes", Row?.Notes ?? ""),
                    DueDate = date == null ? null : DateOnly.ParseExact(date, "yyyy-MM-dd"),
                    Time = time == null ? null : DateTime.ParseExact(date + " " + time, "yyyy-MM-dd HH:mm", null),
                    Editable = true, CanSchedule = true, Urgent = false
                };
            }
            else Reads++;
            return Task.FromResult(new ReminderBatch
            {
                Backend = "cloudkit", Account = owner, Session = "fixture", LoginName = "reminder@example.invalid",
                Lists = [Main, Hidden, ReadOnly], Tasks = Row == null ? [] : [Row], ChangedId = id
            });
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("WindowsCalendar-ReminderAutomation-");
        try
        {
            var client = new Source();
            var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
            using var workspace = new AccountWorkspace(book, () => throw new Exception("No Outlook access"),
                new SavedConnections(directory.FullName), client);
            var scope = workspace.Access;
            var manager = workspace.Reminders!;
            void Wait(Task task)
            {
                var timeout = DateTime.UtcNow.AddSeconds(3);
                while (!task.IsCompleted && DateTime.UtcNow < timeout)
                    Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                if (!task.IsCompleted) throw new TimeoutException();
                task.GetAwaiter().GetResult();
            }
            void Reject(string code, Action run)
            {
                try { run(); throw new InvalidOperationException("Missed guard " + code); }
                catch (ChangeRejected e) { check(e.Code == code, "Reminder automation rejects " + code); }
            }
            check(ReminderManager.ValidReminderRepeat("FREQ=WEEKLY;BYDAY=TU,SA;COUNT=8") &&
                ReminderManager.ValidReminderRepeat("FREQ=MONTHLY;BYDAY=3FR;BYMONTHDAY=-1") &&
                !ReminderManager.ValidReminderRepeat("FREQ=DAILY;BYDAY=3FR") &&
                !ReminderManager.ValidReminderRepeat("FREQ=WEEKLY;BYMONTHDAY=1") &&
                !ReminderManager.ValidReminderRepeat("FREQ=HOURLY;INTERVAL=0") &&
                !ReminderManager.ValidReminderRepeat("FREQ=YEARLY;BYMONTH=14") &&
                !ReminderManager.ValidReminderRepeat("FREQ=YEARLY;BYMONTH=5,5") &&
                !ReminderManager.ValidReminderRepeat("FREQ=DAILY;COUNT=3;COUNT=2"),
                "Reminder previews validate the same selectors and intervals as the provider");
            Wait(manager.SetActiveAsync(true));
            Wait(manager.ConnectAsync(new("import", "CN", Session: "fixture"), null, default));
            var account = manager.Account("CN");
            var source = manager.AccessSources().Single(s => s.Id == client.Hidden.Id);
            var other = manager.AccessSources().Single(s => s.Id == client.Main.Id);
            check(source.AccountId == account.Batch!.Account && source.AccountLabel?.Contains('@') == false &&
                source.DisplayName != other.DisplayName && source.CanWrite && source.SupportsDelete &&
                !manager.AccessSources().Single(s => s.Id == client.ReadOnly.Id).CanWrite,
                "All verified lists share one opaque account, distinct labels and actual write capabilities");
            void Grant(bool notes = true, bool remove = true) =>
                scope.Grant([source, other], notes, false, [source.Id, other.Id], delete: remove ? [source.Id] : []);
            CloudMutation Build(string name, object input) =>
                manager.PrepareReminder(source, name, JsonSerializer.SerializeToElement(input));
            var time = new DateTimeOffset(new DateTime(2031, 4, 18, 15, 25, 0));
            object create = new { sourceId = source.Id, title = "阅读新书", notes = "第二章", remindAt = time };
            Reject("FORBIDDEN", () => Build("task_create", create));
            Grant(false, false);
            Reject("FORBIDDEN", () => Build("task_create", create));
            Grant();
            Reject("FORBIDDEN", () => Build("reminder_list_create", new { sourceId = source.Id, name = "New" }));
            Reject("FORBIDDEN", () => Build("task_create", new { sourceId = source.Id, title = "New", url = "https://example.org/" }));
            Reject("FORBIDDEN", () => Build("task_create", new { sourceId = source.Id, title = "New", imageUploadId = "unknown" }));
            Reject("INVALID_INPUT", () => Build("task_create", new { sourceId = source.Id, title = "New", parentId = "missing" }));
            manager.Select(account, [client.Main.Id], false);
            int reads = client.Reads;
            Wait(manager.RefreshSourceAsync(scope.Granted.Single(s => s.Id == source.Id), default));
            check(client.Reads == reads + 1 && manager.Target(source.Id) == null &&
                manager.AccessSources().Count() == 3, "A hidden, authorized reminder list remains refreshable");
            var plan = Build("task_create", create);
            check(plan.Change.ExpectedRevision == 0 && plan.Version == null && client.Writes == 0 &&
                plan.Fields.SequenceEqual(["dueDate", "notes", "remindAt", "title"]) &&
                plan.Change.Data.DueDate == new DateOnly(2031, 4, 18), "A preview records the coupled due date without writing");
            var submit = plan.Submit(default);
            Wait(submit);
            check(client.Writes == 1 && client.Row?.Id == submit.Result.Id && client.Row.Version == submit.Result.Version &&
                manager.CanAutomate(manager.AutomationTasks().Single()) && book.Tasks.Count == 0 &&
                manager.Item(submit.Result.Id) == null, "An approved write verifies the hidden reminder without changing the desktop");
            Reject("CONFLICT", () => Wait(plan.Submit(default)));
            var row = client.Row!;
            object Target() => new { id = client.Row!.Id, ifVersion = client.Row.Version };
            Reject("NOT_FOUND", () => manager.PrepareReminder(other, "task_reopen", JsonSerializer.SerializeToElement(Target())));
            Reject("CONFLICT", () => Build("task_complete", new { id = row.Id, ifVersion = "stale" }));
            Reject("INVALID_INPUT", () => Build("task_update", new
                { id = row.Id, ifVersion = row.Version, patch = new { remindAt = time.AddDays(1) } }));
            Reject("INVALID_INPUT", () => Build("task_update", new
                { id = row.Id, ifVersion = row.Version, patch = new { remindAt = time.AddSeconds(1) } }));
            Grant(remove: false);
            Reject("FORBIDDEN", () => Build("task_delete", Target()));
            var obsolete = Build("task_complete", Target());
            var edit = Build("task_update", new
                { id = row.Id, ifVersion = row.Version, patch = new { dueDate = "2031-04-19", notes = (string?)null } });
            check(edit.Change.Baseline?.Title == row.Title && edit.Change.ExpectedRevision == 1 &&
                edit.Change.Data.RemindAt == time.AddDays(1), "Moving only the day preserves the reminder clock and baseline");
            Wait(edit.Submit(default));
            check(client.Row?.Notes == "" && client.Row.Time == time.AddDays(1) && client.Last?.Patch?.Count == 3,
                "A partial patch clears notes without touching the title");
            Reject("CONFLICT", () => Wait(obsolete.Submit(default)));
            var queued = Build("task_complete", Target());
            account.Gate.Wait();
            reads = client.Reads;
            var read = manager.RefreshSourceAsync(scope.Granted.Single(s => s.Id == source.Id), default);
            var waiting = queued.Submit(default);
            scope.Revoke();
            account.Gate.Release();
            Reject("FORBIDDEN", () => Wait(waiting));
            Reject("FORBIDDEN", () => Wait(read));
            check(client.Writes == 2 && client.Reads == reads, "Permission and version checks repeat inside the account gate");
            Grant();
            Wait(Build("task_complete", Target()).Submit(default));
            check(client.Row!.Completed, "A confirmed completion reads the server state");
            Wait(Build("task_reopen", Target()).Submit(default));
            check(!client.Row!.Completed, "A confirmed reopen reads the server state");
            var deletion = Build("task_delete", Target()).Submit(default);
            Wait(deletion);
            check(client.Row == null && deletion.Result.Version == null && deletion.Result.Id == row.Id &&
                !manager.AutomationTasks().Any(), "Deletion confirms the original reminder disappeared");
            client.WrongResult = true;
            Reject("NEEDS_REVIEW", () => Wait(Build("task_create", create).Submit(default)));
            check(client.Writes == 6 && !account.Live && !manager.AutomationTasks().Any(),
                "Mismatched readback suspends sharing without repeating the write");
        }
        finally { directory.Delete(true); }
    }
}
