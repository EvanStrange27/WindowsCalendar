using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

internal static class AccountApprovalChecks
{
    internal static void Run(string path, Action<bool, string> check)
    {
        var server = new TaskServer();
        using var reader = new OutlookTaskReader(server.Connect);
        var fake = new FakeServer { OnlyStored = true, ExpectedStart = SimpleEvent.Utc(DateTime.Today.AddDays(-30)) };
        using var client = new ICloudClient("fixture", "fixture-only", false, fake);
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var source = server.Selection;
        owner.ReadOutlook(source, Pump(reader.ReadForSyncAsync(source)), true);
        var books = Pump(client.DiscoverAsync());
        var work = CalendarSelection.SuggestDefault(books)!;
        var selected = new CalendarSelection([work, books.Single(c => !c.CanWrite)], work);
        var day = DateOnly.FromDateTime(DateTime.Today);
        owner.ReadCalendars(selected, Pump(client.ReadForSyncAsync(selected, DateTime.Today.AddDays(-30),
            DateTime.Today.AddDays(181))), day.AddDays(-30), day.AddDays(181));
        var targets = owner.Access.Available;
        var list = targets.Single(t => t.Kind == SourceKind.Outlook);
        var calendar = targets.Single(t => t.Kind == SourceKind.ICloud && t.IsDefault);
        Action? during = null;
        AccountWorkspace.UseSource use = (target, run) =>
        {
            var editor = target.Kind == SourceKind.Outlook
                ? owner.OutlookEditor(reader, source, () => true, () => during?.Invoke())
                : owner.CalendarEditor(client, selected, () => true, () => during?.Invoke(), target.Id);
            return run(editor, default);
        };
        var requests = owner.CreateRequests(use);
        owner.EnableRefresh(use);
        var service = new ReadService(book, requests, owner.Access);
        void Grant() => owner.Access.Grant([list, calendar], false, true, [list.Id, calendar.Id]);
        JsonElement Call(string name, object arguments) =>
            JsonElement.Parse(service.Handle(JsonSerializer.Serialize(new { name, arguments }), false, false));
        JsonElement Data(string name, object arguments)
        {
            var response = Call(name, arguments);
            if (!response.GetProperty("ok").GetBoolean())
                throw new Exception(name + ": " + response.GetProperty("error").GetProperty("code"));
            return response.GetProperty("data");
        }
        bool Blocked(string name, object args) => !Call(name, args).GetProperty("ok").GetBoolean();
        Guid Apply(string name, object args)
        {
            var preview = Data(name, args);
            var requestId = Guid.NewGuid();
            var apply = new { requestId, previewId = preview.GetProperty("previewId").GetString() };
            check(Data("change_apply", apply).GetProperty("state").ValueEquals("awaitingApproval"),
                "Account approval before any modification");
            return requestId;
        }
        string? State(Guid requestId) => Data("change_status", new { requestId }).GetProperty("state").GetString();
        void Confirm(Guid id) => Wait(requests.DecideAsync(id, true));
        var shared = targets.Single(t => !t.CanWrite);
        owner.Access.Grant([list, shared], false, false);
        fake.Queried.Clear();
        check(Data("sync_refresh", new { sourceId = shared.Id }).GetProperty("state").ValueEquals("requested"),
            "Explicitly granted shared read refresh");
        Wait(owner.Access.PendingRefresh);
        check(fake.Queried.SetEquals([FakeServer.Home + "shared/"]) && fake.PutCount == 0 && server.Saves == 0 &&
            owner.Access.Granted.Count == 2 && owner.Access.Granted.Single(s => s.Id == shared.Id).LastRead > shared.LastRead,
            "Pull reads only the shared calendar, without submitting any writes");
        check(book.EventsReadAt == calendar.LastRead && book.TasksReadAt == list.LastRead,
            "A targeted pull cannot advance the other sources' displayed read times");
        owner.Access.Grant([list, calendar], false, true);
        check(Blocked("task_create", new { title = "fixture" }), "Read permission does not grant write");
        Grant();
        check(Blocked("task_create", new { title = "fixture", dueDate = day }) &&
            Blocked("task_create", new { title = "fixture", notes = "text" }) &&
            Blocked("task_create", new { title = "fixture", sourceId = calendar.Id }) &&
            Blocked("task_delete", new { id = "anything", ifVersion = "v1" }),
            "No unverified task fields, cross-list writes, or account deletion");
        var create = Apply("task_create", new { title = "Fixture" });
        check(server.Saves == 0, "Submitting does not save");
        Confirm(create);
        var task = book.Tasks.Single();
        check(State(create) == "outlookSaved" && server.Saves == 1 &&
            Data("task_get", new { id = task.Id }).GetProperty("writable").GetBoolean(), "Outlook verified receipt");
        var complete = Apply("task_complete", new { id = task.Id, ifVersion = $"v{task.Revision}" });
        server.Item!.Subject = "Phone changed";
        Confirm(complete);
        check(State(complete) == "conflict" && server.Saves == 1 && book.Tasks.Single().Title == "Phone changed" &&
            !book.Tasks.Single().Completed, "Phone prevented an approved stale preview before local commit");
        var latest = book.Tasks.Single();
        var revoked = Apply("task_complete", new { id = task.Id, ifVersion = $"v{latest.Revision}" });
        during = () => owner.Access.Revoke();
        Confirm(revoked);
        during = null;
        Grant();
        check(State(revoked) == "cancelled" && server.Saves == 1, "Revocation during verification cancels the write");
        var confirmed = Apply("task_complete", new { id = task.Id, ifVersion = $"v{latest.Revision}" });
        Confirm(confirmed);
        check(State(confirmed) == "outlookSaved" && server.Saves == 2 && server.Added == 1, "Exact task update");
        var when = new { startDate = day, endDateExclusive = day.AddDays(1) };
        check(Blocked("event_create", new { title = "Calendar", when, notes = "not granted" }) &&
            Blocked("event_create", new { title = "Calendar", when, reminderMinutes = 1 }),
            "Unapproved notes and unsupported alarms cannot enter an account preview");
        owner.Access.Grant([list, calendar], true, true, [list.Id, calendar.Id]);
        check(Blocked("event_create", new { title = "Calendar", when, notes = "bad\0value" }),
            "Reject unsupported note controls before approval");
        fake.Queried.Clear();
        var appointment = Apply("event_create", new { title = "Calendar", when, notes = "First\r\nSecond" });
        check(requests.Pending.Single().Change.Data.Notes == "First\nSecond",
            "Preview uses the same line breaks as the server readback");
        Confirm(appointment);
        check(State(appointment) == "icloudConfirmed" && fake.PutCount == 1 && fake.Queried.SetEquals([FakeServer.Home + "work/"]),
            "Only the granted calendar is queried and written");
        var row = book.Events.Single();
        var move = Apply("event_update", new { id = row.Id, ifVersion = $"v{row.Revision}", patch = new { location = "Room" } });
        Confirm(move);
        check(State(move) == "icloudConfirmed" && fake.PutCount == 2 && book.Events.Single().Location == "Room",
            "Edit one original calendar resource");
        var refreshed = book.Events.Single();
        var stale = Apply("event_update", new { id = refreshed.Id, ifVersion = $"v{refreshed.Revision}",
            patch = new { title = "PC" } });
        fake.Stored = fake.Stored!.Replace("LOCATION:Room", "LOCATION:Mobile");
        fake.Tag = "\"external\"";
        Confirm(stale);
        check(State(stale) == "conflict" && fake.PutCount == 2 && book.Events.Single().Location == "Mobile",
            "CalDAV phone change conflicts before submission");
        owner.StopSharing(SourceKind.ICloud);
        check(Blocked("change_status", new { requestId = appointment }) && State(confirmed) == "outlookSaved",
            "Receipts remain scoped and stopping a provider preserves the other");
        var withdrawn = Call("change_apply", new { requestId = appointment, previewId = "pv_" + Guid.NewGuid().ToString("N") });
        check(withdrawn.GetProperty("error").GetProperty("code").ValueEquals("NOT_FOUND"),
            "Applying with another source's request ID cannot disclose a past receipt");
        var activity = new ActivityWindow();
        activity.Present([], 0);
        check(activity.Empty.Visibility == System.Windows.Visibility.Visible &&
            !activity.Review.IsEnabled, "Empty activity needs no permission nor approval");
        activity.Present(requests.Recent, 0);
        var rows = activity.Rows.Items.Cast<ActivityRow>().ToArray();
        check(rows.Any(r => r.Action == "完成待办" && r.Status == "Outlook 已读回") &&
            rows.Any(r => r.Action == "修改日程" && r.Status == "iCloud 已读回") &&
            rows.Any(r => r.Status == "版本冲突") && !JsonSerializer.Serialize(rows).Contains("Mobile") &&
            !JsonSerializer.Serialize(rows).Contains("Calendar"), "Redacted local history outlives the sharing grant");
        activity.Close();
    }

    private static T Pump<T>(Task<T> task) { Wait(task); return task.Result; }
    private static void Wait(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!task.IsCompleted) throw new TimeoutException("Fixture");
        task.GetAwaiter().GetResult();
    }
}
