using System.Windows.Controls;
using System.IO;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

// A control channel on test stdin drives only this synthetic host. No account pipe, provider or user storage.
internal static class ScopeFixture
{
    internal static void Run()
    {
        if (DesktopPipe.DemoScope == "Demo") throw new InvalidOperationException("Select an isolated fixture session");
        var day = new DateOnly(2031, 1, 2);
        var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var done = new DateTimeOffset(day.ToDateTime(new TimeOnly(15, 30)));
        var now = DateTimeOffset.UtcNow;
        var book = new CalendarBook(false, day);
        var sources = new[] {
            new AccessSource("work", "Work", SourceKind.ICloud, true, now),
            new AccessSource("private", "Private", SourceKind.ICloud, false, now),
            new AccessSource("tasks", "Tasks", SourceKind.Outlook, true, now),
            new AccessSource("other", "Another list", SourceKind.Outlook, false, now),
            new AccessSource("apple", "Reminders", SourceKind.Reminders, false, now)
        };
        var scope = new AccountScope(() => sources);
        var pull = new TaskCompletionSource();
        var pulled = new List<string>();
        scope.EnableRefresh((s, ct) =>
        {
            pulled.Add(s.Id);
            return pull.Task.WaitAsync(ct);
        });
        var window = new AccessWindow(new AccountPermissions(scope));
        book.DisplayCalendarSnapshot([
            new("first", "Fixture event", start, start.AddHours(1), "work", "Work", Location: "Fixture room",
                Notes: "Fixture text", Zone: "UTC", ReminderMinutes: 15),
            new("complex", "Complex alarm", start.AddHours(1), start.AddHours(2), "work", "Work", Zone: "UTC",
                UnresolvedReminder: true),
            new("none", "No alarm", start.AddHours(2), start.AddHours(3), "work", "Work", Zone: "UTC"),
            new("second", "Another event", start, start.AddHours(2), "private", "Private", Zone: "UTC")
        ], 0, day, day.AddDays(2));
        book.DisplaySubscriptions([new("feed", "Private subscription", start, start.AddHours(1),
            "ics:fixture", "Feed")], day, day.AddDays(2), now, false);
        book.DisplayOutlookSnapshot("Tasks", [
            new("todo", "Fixture task", day, RemindAt: start.AddDays(-1), SourceId: "tasks", Priority: TaskPriority.High),
            new("uncertain", "Unknown time", null, SourceId: "tasks", UnresolvedReminder: true),
            new("disabled", "Disabled reminder", null, SourceId: "tasks"),
            new("unknown-done", "Finished", day.AddDays(-4), true, SourceId: "tasks"),
            new("date-done", "Finished", day.AddDays(-3), true, SourceId: "tasks")
                { CompletedDate = day },
            new("late-done", "Finished", day.AddDays(1), true, SourceId: "tasks") { CompletedAt = done.ToUniversalTime() },
            new("sibling", "Other task", day, SourceId: "other")]);
        book.DisplayReminders([
            new("early-done", "Finished", day.AddDays(-1), true, SourceId: "apple", IsReminder: true)
                { CompletedAt = done.AddMinutes(-3).ToOffset(TimeSpan.FromHours(8)) },
            new("apple-item", "Train", DateOnly.FromDateTime(DateTime.Today), SourceId: "apple",
                Notes: "Not shared", Flagged: true, Urgent: false, IsReminder: true) { ReminderVersion = "revision-a" },
            new("urgent", "Flight", day, SourceId: "apple", Flagged: false, Urgent: true, IsReminder: true)],
            new Dictionary<string, string> { ["apple"] = "Reminders" }, now);
        var service = new ReadService(book, scope: scope);
        var temporary = Directory.CreateTempSubdirectory("WindowsCalendar-Scoped-");
        WritableSource? authorized = null;
        CloudScopeFixture? cloud = null;
        DesktopScopeFixture? desktop = null;
        var gate = new object();
        using var stop = new CancellationTokenSource();
        var server = new PipeHost(true, (request, _) =>
        {
            lock (gate) return Task.FromResult(service.Handle(request, false, false));
        });
        var running = Task.Run(() => server.ListenAsync(stop.Token));
        try
        {
            Console.WriteLine("ready");
            while (Console.ReadLine() is { } step)
            {
                lock (gate)
                {
                    if (step == "desktop")
                    {
                        desktop = new DesktopScopeFixture(temporary.CreateSubdirectory("desktop").FullName);
                        service = desktop.Service;
                    }
                    else if (step.StartsWith("desktop-", StringComparison.Ordinal)) desktop!.Step(step);
                    else if (step == "cloud")
                    {
                        cloud = new CloudScopeFixture(temporary.CreateSubdirectory("cloud").FullName);
                        service = cloud.Service;
                    }
                    else if (step.StartsWith("cloud-", StringComparison.Ordinal)) cloud!.Step(step);
                    else if (step is "write" or "reopen" or "auto-tests" or "target-tests" or "calendar-tests" or "creation-tests")
                    {
                        authorized?.Dispose();
                        // The fake providers reuse record IDs, so only a restart shares a store.
                        var directory = step.EndsWith("-tests") ? temporary.CreateSubdirectory(step) : temporary;
                        authorized = new WritableSource(directory.FullName, grant: step != "reopen",
                            multi: step is "target-tests" or "calendar-tests" or "creation-tests",
                            independent: step is "calendar-tests" or "creation-tests");
                        service = authorized.Service;
                    }
                    else if (authorized != null) authorized.Step(step);
                    else if (step == "complete")
                    {
                        if (!pulled.SequenceEqual(["work"])) throw new InvalidOperationException("Unexpected read");
                        sources[0] = sources[0] with { LastRead = DateTimeOffset.UtcNow };
                        pull.SetResult();
                        scope.PendingRefresh.GetAwaiter().GetResult();
                    }
                    else if (step == "off") Click(window.Revoke);
                    else if (step is not ("work" or "details" or "lists" or "reminders")) throw new InvalidOperationException();
                    else
                    {
                        ((CheckBox)window.Choices.Children[0]).IsChecked = true;
                        ((CheckBox)window.Choices.Children[2]).IsChecked = step != "work";
                        ((CheckBox)window.Choices.Children[3]).IsChecked = step == "lists";
                        ((CheckBox)window.Choices.Children[4]).IsChecked = step == "reminders";
                        window.Notes.IsChecked = window.Location.IsChecked = step == "details";
                        Click(window.Apply);
                    }
                }
                Console.WriteLine("ok");
            }
        }
        finally
        {
            stop.Cancel();
            running.GetAwaiter().GetResult();
            authorized?.Dispose();
            cloud?.Dispose();
            desktop?.Dispose();
            temporary.Delete(true);
            window.Close();
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));

    private sealed class WritableSource : IDisposable
    {
        // Stable across simulated restarts. The fake returns the original rule even for CalDAV expand.
        private static readonly DateTimeOffset SeriesStart = new(DateTime.UtcNow.Date.AddHours(9));
        private static readonly string Series = $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:fixture-series
            SUMMARY:Fixture series
            DTSTART:{SimpleEvent.Utc(SeriesStart)}
            DTEND:{SimpleEvent.Utc(SeriesStart.AddHours(1))}
            RRULE:FREQ=DAILY;INTERVAL=10;COUNT=4
            END:VEVENT
            BEGIN:VEVENT
            UID:fixture-series
            RECURRENCE-ID:{SimpleEvent.Utc(SeriesStart.AddDays(10))}
            SUMMARY:Fixture series
            DTSTART:{SimpleEvent.Utc(SeriesStart.AddDays(11))}
            DTEND:{SimpleEvent.Utc(SeriesStart.AddDays(11).AddHours(1))}
            END:VEVENT
            BEGIN:VEVENT
            UID:fixture-series
            RECURRENCE-ID:{SimpleEvent.Utc(SeriesStart.AddDays(20))}
            STATUS:CANCELLED
            END:VEVENT
            END:VCALENDAR
            """;
        private readonly TaskServer server = new();
        private readonly TaskServer secondary = new("extra", "Projects");
        private readonly OutlookSelection lists;
        private readonly FakeServer fake = new() { OnlyStored = true,
            ExpectedStart = SimpleEvent.Utc(DateTime.Today.AddDays(-30)) };
        // Same calendar name, path and resource UID, but a different account.
        private readonly FakeServer peer = new()
        {
            OnlyStored = true, Tag = "\"peer\"",
            Address = new Uri("https://caldav.icloud.com/test/calendars/work/series.ics"),
            Stored = EventDocument.Create("fixture-series", new("fixture", "Peer appointment",
                When: new(SeriesStart, SeriesStart.AddHours(1), "UTC")), SeriesStart)
        };
        private readonly AccountWorkspace owner;
        private readonly ICloudAccounts client = new();
        private CalendarSelection selected = new([]);
        private readonly OutlookTaskReader reader;
        private readonly AutomationRequests requests;
        private Uri? refused;
        private bool deletionScheduled;
        internal ReadService Service { get; }

        public WritableSource(string directory, bool grant, bool multi, bool independent = false)
        {
            var liveBook = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
            owner = new AccountWorkspace(liveBook, () => new WorkspaceStore(Path.Combine(directory, "scope.sqlite")),
                new SavedConnections(directory));
            if (multi)
            {
                if (independent)
                    peer = new FakeServer { OnlyStored = true, WorkId = "second",
                        ExpectedWritePath = FakeServer.Home + "second/", ExpectedStart = SimpleEvent.Utc(DateTime.Today.AddDays(-30)) };
                server.Siblings = [secondary];
                peer.Address = null;
                peer.Stored = null;
            }
            lists = new(multi ? [server.Selection, secondary.Selection] : [server.Selection], server.Selection.Identity);
            reader = new OutlookTaskReader(server.Connect);
            client.AddAsync("fixture", new ICloudClient("fixture", "fixture", false, fake), default).GetAwaiter().GetResult();
            client.AddAsync("peer", new ICloudClient("peer", "fixture", false, peer), default).GetAwaiter().GetResult();
            AccountWorkspace.UseSource use = (source, run) =>
            {
                var session = source.Kind == SourceKind.Outlook
                    ? owner.OutlookEditor(reader, lists, () => true, () => { }, source.Id, source.DestinationId)
                    : owner.CalendarEditor(client, selected, () => true, () => { }, source.Id, source.DestinationId);
                return run(session, default);
            };
            requests = owner.CreateRequests(use);
            // The undo interval exceeds the pipe timeout. In the delete-only scenario dispatch via
            // the fixture's control loop after returning the registration response, as the UI does.
            requests.PreauthorizedRequested += () =>
            {
                if (owner.Access.AutoApproveDeletes) deletionScheduled = true;
                else requests.DrainPreauthorizedAsync().GetAwaiter().GetResult();
            };
            owner.EnableRefresh(use);
            Service = owner.CreateService(use, requests);
            if (!grant) return;
            Step("tasks");
            Step(multi ? "empty" : "calendar");
            SelectSources(multi ? "pair-write" : "default");
        }

        private void SelectSources(string step)
        {
            if (step == "default")
            {
                // Exercise legacy grants after a provider replaces one calendar in the same account.
                var originals = owner.Access.Available.Where(s => s.IsDefault).ToArray();
                owner.Permissions.Apply(originals, false, true, originals.Select(s => s.Id).ToArray());
                return;
            }
            if (step == "other-write")
            {
                // An older saved grant can target a single non-default Outlook folder.
                var sources = owner.Access.Available.ToArray();
                owner.Permissions.Apply(sources, false, true, sources.Where(s => !s.IsDefault).Select(s => s.Id).ToArray());
                return;
            }
            var dialog = new AccessWindow(owner.Permissions);
            bool grantDeletion = step is "manual-delete" or "auto-delete" or "expanded";
            foreach (CheckBox choice in dialog.Choices.Children)
            {
                var source = (AccessSource)choice.Tag;
                bool sibling = !source.IsDefault;
                choice.IsChecked = step == "peer" ? sibling : !sibling || step != "default";
                var write = dialog.WriteChoices.Children.OfType<CheckBox>().Single(box => (string)box.Tag == source.Id);
                write.IsChecked = choice.IsChecked == true && (!sibling || step == "pair-write" || grantDeletion);
                var delete = dialog.DeleteChoices.Children.OfType<CheckBox>().Single(box => (string)box.Tag == source.Id);
                delete.IsChecked = grantDeletion && !sibling;
            }
            dialog.Location.IsChecked = true;
            dialog.Notes.IsChecked = dialog.CalendarLinks.IsChecked = dialog.Attachments.IsChecked = step == "expanded";
            dialog.AutoApprove.IsChecked = step is "automatic" or "manual-delete";
            dialog.AutoApproveDeletes.IsChecked = step == "auto-delete";
            Click(dialog.Apply);
            dialog.Close();
        }

        internal void Step(string step)
        {
            if (step is "expanded" or "pair" or "peer" or "pair-write" or "other-write" or "automatic" or "manual-delete" or "auto-delete")
            {
                SelectSources(step);
                return;
            }
            if (step == "check-targets")
            {
                if (server.Added != 0 || fake.PutCount != 0 || secondary.Added != 1 || secondary.Saves != 1 ||
                    secondary.Item?.Subject != "Project task" || peer.PutCount != 1 ||
                    peer.Stored?.Contains("SUMMARY:Peer event") != true || requests.Pending.Count != 0)
                    throw new InvalidOperationException("Incorrect explicit creation target or duplicate write");
                return;
            }
            if (step == "run-delete")
            {
                if (!deletionScheduled) throw new InvalidOperationException("No preauthorized deletion scheduled");
                deletionScheduled = false;
                requests.DrainPreauthorizedAsync().GetAwaiter().GetResult();
                return;
            }
            if (step == "check-deletes")
            {
                if (deletionScheduled || requests.Pending.Count != 0 || server.Deletes != 1 || fake.DeleteCount != 1 ||
                    peer.DeleteCount != 0 || server.Item != null || fake.Stored != null || peer.Stored == null)
                    throw new InvalidOperationException("Duplicate, missing or out-of-scope deletion");
                return;
            }
            if (step == "check-auto")
            {
                if (server.Added != 1 || server.Saves != 1 || fake.PutCount != 1 || peer.PutCount != 0 ||
                    requests.Pending.Count != 1 || owner.Access.AutoApprove)
                    throw new InvalidOperationException("Automatic approval duplicated a write or handled a manual request");
                return;
            }
            if (step == "tasks")
            {
                owner.ReadOutlook(new OutlookBatch(lists, lists.Folders.Select(folder =>
                    reader.ReadForSyncAsync(folder).GetAwaiter().GetResult()).ToArray()), true);
                return;
            }
            if (step == "refuse-create")
            {
                fake.Override = r =>
                {
                    if (r.Method != HttpMethod.Put) return null;
                    if (refused != null || r.Headers.IfNoneMatch.Single().Tag != "*") throw new InvalidOperationException();
                    refused = r.RequestUri;
                    return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
                };
                try { Step("approve"); }
                finally { fake.Override = null; }
                if (refused == null || fake.PutCount != 0) throw new InvalidOperationException("Expected one refused creation");
                return;
            }
            if (step == "missing-create")
            {
                fake.Override = r => r.Method == HttpMethod.Get && r.RequestUri == refused
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) : null;
                try { Step("review-receipt"); }
                finally { fake.Override = null; }
                if (fake.PutCount != 0) throw new InvalidOperationException("Recovery sent a write");
                return;
            }
            if (step == "allow-recovery")
            {
                var chosen = owner.Access.Granted.ToArray();
                owner.Permissions.Apply(chosen, false, true, chosen.Select(c => c.Id).ToArray(),
                    app: new(Desktop: true, Recovery: true));
                return;
            }
            if (step == "retry-create")
            {
                Step("approve");
                if (fake.Address != refused || fake.PutCount != 1 || fake.Stored!.Contains("DTEND") ||
                    !fake.Stored.Contains("DURATION:PT0S") || peer.PutCount != 0)
                    throw new InvalidOperationException("Re-creation changed the original address, point or target");
                return;
            }
            if (step == "drop-receipt")
            {
                int before = fake.PutCount;
                fake.Override = r => r.Method == HttpMethod.Get && fake.PutCount > before ?
                    new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) : null;
                try { Step("approve"); }
                finally { fake.Override = null; }
                if (fake.PutCount != before + 1) throw new InvalidOperationException("Missing or duplicate PUT");
                return;
            }
            if (step == "review-receipt")
            {
                var today = DateTime.Today;
                var day = DateOnly.FromDateTime(today);
                var snapshot = client.ReadForSyncAsync(selected, today.AddDays(-30), today.AddDays(181))
                    .GetAwaiter().GetResult();
                owner.VerifyPendingAsync(client, selected, snapshot, default).GetAwaiter().GetResult();
                owner.ReadCalendars(selected, snapshot, day.AddDays(-30), day.AddDays(181));
                return;
            }
            if (step is "calendar" or "series" or "replacement" or "empty")
            {
                fake.WorkId = step == "replacement" ? "replacement" : "work";
                if (step != "empty") fake.Tag = "\"initial\"";
                var books = client.DiscoverAsync().GetAwaiter().GetResult().Where(c => c.Name == "工作").ToArray();
                var work = books.Single(c => client.Owns("fixture", c.Id));
                fake.Address = step == "empty" ? null : new Uri(work.Address, "series.ics");
                // The original fixture intentionally has no DTSTAMP and must stay read-only.
                fake.Stored = step == "empty" ? null : step == "series" ?
                    Series.Replace("UID:fixture-series", "UID:fixture-series\r\nDTSTAMP:20250101T000000Z") : Series;
                selected = new CalendarSelection(books, work);
                var day = DateOnly.FromDateTime(DateTime.Today);
                owner.ReadCalendars(selected, client.ReadForSyncAsync(selected, DateTime.Today.AddDays(-30),
                    DateTime.Today.AddDays(181)).GetAwaiter().GetResult(), day.AddDays(-30), day.AddDays(181));
                return;
            }
            if (step == "off")
            {
                if (server.Added != 1 || server.Saves != 4 || fake.PutCount != 3 || peer.PutCount != 1 ||
                    !peer.Stored!.Contains("SUMMARY:Peer edit") || !fake.Stored!.Contains("SUMMARY:Scoped event"))
                    throw new InvalidOperationException("Incorrect synthetic operation count");
                var dialog = new AccessWindow(owner.Permissions);
                Click(dialog.Revoke);
                dialog.Close();
                return;
            }
            if (step == "phone") server.Item!.Subject = "Phone";
            else if (step != "approve") throw new InvalidOperationException();
            requests.DecideAsync(requests.Pending.Single().Change.RequestId, true).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            owner.Dispose();
            reader.Dispose();
            client.Dispose();
        }
    }
}
