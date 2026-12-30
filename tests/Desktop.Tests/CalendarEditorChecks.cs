using System.Windows;
using System.Net;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.Storage;

internal static class CalendarEditorChecks
{
    internal static void Run(string path, Action<bool, string> check)
    {
        var fake = new FakeServer { OnlyStored = true };
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var browser = new ICloudWindow((_, _, _) => { }, owner.DetachCalendars,
            (user, pass, region) => new ICloudClient(user, pass, region, fake));
        browser.TrackedRead += owner.ReadCalendars;
        browser.TrackingEnded += () => owner.StopSharing(SourceKind.ICloud);
        EditorSession? editor = null;
        bool pendingShown = false;
        browser.EditorRequested += (session, selected, _) =>
        {
            int before = fake.Sent;
            browser.Poll();
            check(before == fake.Sent, "No background calendar query while editing");
            editor = owner.CalendarEditor(session, selected, () => true,
                () => pendingShown |= book.CalendarStatus is { Pending: 1, Uncertain: 0 });
        };
        void Wait(Func<bool> busy)
        {
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (busy() && DateTime.UtcNow < timeout)
                browser.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (busy()) throw new TimeoutException("Calendar fixture timed out");
        }
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Proceed()
        {
            Click(browser.Proceed);
            Wait(() => !browser.Proceed.IsEnabled);
        }

        browser.Account.Text = "fixture";
        browser.Secret.Password = "fixture-only";
        Proceed();
        ((CheckBox)browser.Books.Children[0]).IsChecked = true;
        ((CheckBox)browser.Books.Children[1]).IsChecked = true;
        browser.Confirm.IsChecked = true;
        browser.Track.IsChecked = true;
        Proceed();
        check(browser.Editor.Visibility == Visibility.Visible && fake.PutCount == 0, "Tracking never writes remotely");
        Click(browser.Editor);
        check(editor?.Calendar != null && editor.Name(editor.Calendar) == "工作", "Confirmed visible default");
        var window = new AgendaWindow(editor!, owner.Backup, _ => ReviewAction.Local);
        window.Open(new(NewEvent: true));
        check(owner.CanOpenCalendars && browser.TryOpenEditor(new(Day: DateTime.Today)) && fake.PutCount == 0,
            "Calendar shortcut uses the verified connection without modifying any event");
        check(window.NewTask.Visibility == Visibility.Collapsed && window.Source.IsEnabled &&
            window.Source.Items.Count == 2 && window.Source.SelectedItem as string == "工作",
            "New events start on the default calendar and allow other writable calendars");
        window.Subject.Text = "Morning";
        window.Place.Text = "Cafe";
        window.Notes.Text = "test";
        void Save()
        {
            Click(window.Save);
            Wait(() => window.Busy || !window.Delivery.IsCompleted);
        }
        void Refresh()
        {
            Click(window.Reload);
            Wait(() => window.Busy || !window.Delivery.IsCompleted);
        }
        var scanned = owner.Access.Available.Min(s => s.LastRead);
        Save();
        check(book.EventsReadAt == scanned && window.Source.IsEnabled,
            "Moving is offered without advancing the full read time");
        check(pendingShown && book.CalendarStatus is { Pending: 0, Uncertain: 0 } && book.TaskStatus == null,
            "Calendar pending count clears after a verified result without touching Outlook");
        check(!window.Message.Text.Contains("正在") && fake.PutCount == 1 &&
            book.Events.Single().Start.LocalDateTime.Hour == 9, "Desktop conditional submit and readback");
        string original = book.Events.Single().Id;
        fake.Stored = fake.Stored!.Replace("SUMMARY:Morning", "SUMMARY:Mobile");
        fake.Tag = "\"external\"";
        window.Place.Text = "Desk";
        Save();
        check(fake.PutCount == 2 && book.Events.Single() is { Title: "Mobile", Location: "Desk" } item &&
            item.Id == original && window.Subject.Text == "Mobile", "Merge external title and original key");
        Refresh();
        check(book.EventsReadAt > scanned && book.EventsReadAt == owner.Access.Available.Min(s => s.LastRead),
            "A complete calendar refresh advances the displayed read time");
        check(book.Events.Single().Id == original && fake.PutCount == 2, "Pull never echoes a change");
        var old = book.Events.Single();
        fake.Stored = fake.Stored.Replace(SimpleEvent.Utc(old.Start), SimpleEvent.Utc(old.Start.AddSeconds(22)));
        fake.Tag = "\"seconds\"";
        Refresh();
        window.Subject.Text = "Review";
        Save();
        check(book.Events.Single().Start.Second == 22 && fake.PutCount == 3, "Title edit preserves sub-minute time");
        window.AllDay.IsChecked = true;
        Save();
        check(book.Events.Single().AllDay && fake.PutCount == 4, "All-day edit");
        fake.Writable = false;
        Refresh();
        check(!window.Save.IsEnabled && fake.PutCount == 4, "Revoked permissions freeze the form");
        window.Close();
        fake.Writable = true;
        ((CheckBox)browser.Books.Children[1]).IsChecked = false;
        check(browser.Editor.Visibility == Visibility.Collapsed && book.Events.Count == 0, "Dropping a calendar clears the view");
        Proceed();
        Click(browser.Editor);
        check(editor!.Calendar == null && book.Events.Count == 0, "A hidden default does not redirect creation");
        var details = new AgendaWindow(editor, owner.Backup);
        details.Open(new(Day: DateTime.Today, Partial: true));
        check(details.Form.Visibility != Visibility.Visible && details.Message.Text.Contains("部分"),
            "A partial day does not open a new event or imply that the day is free");
        details.Open(new(NewEvent: true));
        check(details.Source.SelectedIndex == -1 && details.Source.IsEnabled && !details.Save.IsEnabled &&
            !details.Fields.IsEnabled && details.Source.Items.Count == 1 && details.SourceHint.Text.Contains("日历"),
            "A hidden default requires a deliberate choice even with a single writable calendar");
        details.Source.SelectedIndex = 0;
        check(details.Fields.IsEnabled && details.Save.IsEnabled && details.SourceHint.Text.Length == 0 &&
            details.Source.SelectedItem as string == "生活" && fake.PutCount == 4 && editor.Calendar == null,
            "Picking the destination only enables editing and never changes the default");
        details.Close();
        check(browser.Watch is { IsChecked: true, Visibility: Visibility.Visible }, "Calendar polls default to enabled");
        var sent = fake.Sent;
        browser.Poll();
        Wait(() => !browser.Proceed.IsEnabled);
        check(fake.Sent > sent && fake.PutCount == 4, "Periodic refresh is read-only");
        owner.Access.Grant(owner.Access.Available, false, false);
        browser.Confirm.IsChecked = false;
        check(!owner.CanOpenCalendars && owner.Access.Granted.Count == 0 && !browser.TryOpenEditor(new(NewEvent: true)),
            "Changing a default invalidates panel and automation access");
        browser.Track.IsChecked = false;
        sent = fake.Sent;
        browser.Poll();
        check(fake.Sent == sent && browser.Editor.Visibility == Visibility.Collapsed,
            "A pending default change cannot be committed by background reads");
        browser.Close();
        SelectDestination(path + ".destination", check);
        Recovery(path + ".separate", check);
        RefusedCreation(path + ".refused", check);
        AutoReview(path + ".auto", check);
        Series(path + ".series", check);
        Alarms(path + ".alarms", check);
        RememberConnection(path + ".connections", check);
        AutomationDialog(check);
    }

    private static void SelectDestination(string path, Action<bool, string> check)
    {
        var fake = new FakeServer { OnlyStored = true, ExpectedWritePath = FakeServer.Home + "private/" };
        using var client = new ICloudClient("fixture", "fixture-only", false, fake);
        var day = DateOnly.FromDateTime(DateTime.Today);
        var book = new CalendarBook(false, day);
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var calendars = Pump(client.DiscoverAsync());
        var selection = new CalendarSelection(calendars, CalendarSelection.SuggestDefault(calendars));
        owner.ReadCalendars(selection, Pump(client.ReadForSyncAsync(selection, DateTime.Today.AddDays(-30),
            DateTime.Today.AddDays(181))), day.AddDays(-30), day.AddDays(181));
        var destination = owner.Access.Available.Single(t => t.Name == "生活");
        var editor = owner.CalendarEditor(client, selection, () => true, () => { });
        var window = new AgendaWindow(editor, owner.Backup);
        window.Open(new(NewEvent: true));
        check(window.Source.Items.Count == 2 && !window.Source.Items.Contains("共享") &&
            window.Source.SelectedItem as string == "工作", "Do not offer read-only calendars in the new-event picker");
        window.Source.SelectedItem = "生活";
        window.Subject.Text = "Explicit destination";
        check(window.FlushChanges() && editor.Queue.Drafts.Single().Data.SourceId == destination.Id && fake.PutCount == 0,
            "A draft keeps the chosen destination without sending anything");
        window.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((window.Busy || !window.Delivery.IsCompleted) && DateTime.UtcNow < deadline)
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (window.Busy || !window.Delivery.IsCompleted) throw new TimeoutException("Calendar write did not finish");
        check(book.Events.Single().SourceId == destination.Id &&
            fake.PutCount == 1 && fake.Address!.AbsolutePath.StartsWith(fake.ExpectedWritePath) && window.Source.IsEnabled,
            "A single completion uses the selected calendar even when the default differs");
        var original = book.Events.Single();
        window.Source.SelectedItem = "工作";
        check(window.FlushChanges() && editor.Queue.Drafts.Single().MoveTo == editor.Calendar && fake.MoveCount == 0,
            "Moving stays a local draft until the user finishes the form");
        window.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while ((window.Busy || !window.Delivery.IsCompleted) && DateTime.UtcNow < deadline)
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        check(!window.Busy && fake.MoveCount == 1 && book.Events.Single().Id == original.Id &&
            book.Events.Single().SourceId == editor.Calendar && editor.Queue.Outstanding.Count == 0 &&
            editor.Queue.Drafts.Count == 0, "Verified move rebinds the original row");
        window.Open(new(NewEvent: true));
        check(window.Source.SelectedItem as string == "工作", "A one-time destination never changes the next default");
        window.Close();
    }

    private static void RememberConnection(string directory, Action<bool, string> check)
    {
        var store = new SavedConnections(directory);
        var fake = new FakeServer { OnlyStored = true, RegionHost = "caldav.icloud.com.cn" };
        CalendarSelection? tracked = null;
        int opened = 0, reads = 0;
        ICloudWindow Browser()
        {
            var window = new ICloudWindow((_, _, _) => reads++, () => tracked = null,
                (user, password, mainland) =>
                {
                    opened++;
                    return new ICloudClient(user, password, mainland, fake);
                }, store);
            window.TrackedRead += (selection, _, _, _) => tracked = selection;
            return window;
        }
        static void Click(ICloudWindow window, Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitForRead(window);
        }
        static void WaitForRead(ICloudWindow window)
        {
            var stop = DateTime.UtcNow.AddSeconds(5);
            while (!window.Proceed.IsEnabled && DateTime.UtcNow < stop)
                window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (!window.Proceed.IsEnabled) throw new TimeoutException("iCloud connection");
        }
        static CheckBox Book(ICloudWindow window, int index) => (CheckBox)window.Books.Children[index];
        var first = Browser();
        Pump(first.RestoreAsync());
        check(opened == 0 && first.Remember.IsChecked == true, "Initial setup needs an explicit iCloud login");
        first.Account.Text = "fixture";
        first.Mainland.IsChecked = true;
        first.Secret.Password = "invalid-example";
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Click(first, first.Proceed);
        check(!store.HasICloud && first.Secret.Password.Length == 0 && first.Notice.Text.Contains("登录失败"),
            "Do not save rejected credentials");
        fake.Override = null;
        first.Secret.Password = "fixture-only";
        Click(first, first.Proceed);
        check(store.LoadICloud() is { Account: "fixture", Password: "fixture-only", Mainland: true, Visible.Length: 0 },
            "Remember only a verified account and region before a read");
        Book(first, 0).IsChecked = Book(first, 1).IsChecked = true;
        first.Confirm.IsChecked = first.Track.IsChecked = true;
        Click(first, first.Proceed);
        first.Watch.IsChecked = false;
        first.Close();
        var saved = store.LoadICloud()!;
        check(saved.Visible.Length == 2 && saved.DefaultId == saved.Visible[1] && saved.Track,
            "Remember a successful multi-calendar read and confirmed default by identity");

        var next = Browser();
        var starts = opened;
        fake.Queried.Clear();
        Pump(next.RestoreAsync());
        next.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        check(opened == starts + 1 && tracked?.ConfirmedDefault?.Id == saved.DefaultId &&
            tracked?.Visible.Count == 2 && fake.Queried.SetEquals([FakeServer.Home + "private/", FakeServer.Home + "work/"]),
            "Restore once before showing the window and read only the selected calendars");
        check(next.Watch.IsChecked == true && next.Secret.Password.Length == 0 && next.Account.Text.Length == 0 &&
            next.Editor.Visibility == Visibility.Visible && fake.PutCount == 0,
            "A new verified session resumes polling without credential echo or remote writes");
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        next.Poll();
        WaitForRead(next);
        var rejected = fake.Sent;
        next.Poll();
        check(fake.Sent == rejected && next.Credentials.Visibility == Visibility.Visible &&
            next.Account.Text == "fixture" && next.Secret.Password.Length == 0 && tracked == null &&
            store.LoadICloud() is { Track: true, Visible.Length: 2 } retained && retained.DefaultId == saved.DefaultId,
            "An expired connection stops polling and keeps its saved selection for sign-in");
        fake.Override = null;
        next.Secret.Password = "fixture-replacement";
        Click(next, next.Proceed);
        check(Book(next, 0).IsChecked == true && Book(next, 1).IsChecked == true &&
            next.Confirm.IsChecked == true && next.Track.IsChecked == true &&
            (next.DefaultBook.SelectedItem as CloudCalendar)?.Id == saved.DefaultId,
            "Reauthentication restores the exact saved calendars, storage choice and default");
        Click(next, next.Proceed);
        var reconnected = fake.Sent;
        next.Poll();
        WaitForRead(next);
        check(fake.Sent > reconnected && tracked?.Visible.Count == 2 && tracked.ConfirmedDefault?.Id == saved.DefaultId &&
            store.LoadICloud()?.Password == "fixture-replacement" && fake.PutCount == 0,
            "A verified new credential resumes read-only polling of the original selection");
        next.Confirm.IsChecked = false;
        check(store.LoadICloud()!.DefaultId == null, "Revoking the default takes effect before the next read");
        next.Confirm.IsChecked = true;
        Click(next, next.Proceed);
        next.Track.IsChecked = false;
        next.Poll();
        WaitForRead(next);
        check(reads == 1 && next.Editor.Visibility == Visibility.Collapsed && store.LoadICloud()?.Track == false,
            "Disabling local copies keeps the current calendar session polling in memory");
        Book(next, 0).IsChecked = false;
        next.Close();
        check(store.LoadICloud() is { Track: false, Visible.Length: 1 }, "Persist revocations even without a new read");

        fake.Writable = false;
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        next = Browser();
        Pump(next.RestoreAsync());
        check(store.HasICloud && next.Retry.Visibility == Visibility.Visible, "Transient errors keep the saved connection");
        fake.Override = null;
        next.Poll();
        WaitForRead(next);
        check(reads == 2 && next.DefaultBook.SelectedItem == null && next.Confirm.IsChecked == false &&
            store.LoadICloud()!.DefaultId == null, "Recover a failed login on the next poll without redirecting the default");
        next.Track.IsChecked = true;
        next.Poll();
        WaitForRead(next);
        check(reads == 3 && next.Editor.Visibility == Visibility.Collapsed && store.LoadICloud()?.Track == false,
            "Pending storage consent stays in memory until a manual read");
        next.Close();
        fake.WorkId = "replacement";
        fake.Writable = true;
        fake.Queried.Clear();
        next = Browser();
        Pump(next.RestoreAsync());
        next.Poll();
        check(!fake.Queried.Any() && Book(next, 1).IsChecked == false && next.DefaultBook.SelectedItem == null,
            "A same-name replacement cannot inherit a saved selection");
        next.Close();
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) }
        };
        next = Browser();
        Pump(next.RestoreAsync());
        int sent = fake.Sent;
        next.Poll();
        check(fake.Sent == sent, "Scheduled retries honor Retry-After");
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        Click(next, next.Retry);
        sent = fake.Sent;
        next.Poll();
        check(next.Credentials.Visibility == Visibility.Visible && next.Account.Text == "fixture" &&
            next.Secret.Password.Length == 0 && next.Retry.Visibility == Visibility.Collapsed && fake.Sent == sent,
            "A rejected saved password returns to login without echoing secrets or retrying");
        Click(next, next.Forget);
        sent = fake.Sent;
        next.Poll();
        check(!store.HasICloud && next.Account.Text.Length == 0 && next.Books.Children.Count == 0,
            "Forgetting clears both credentials and selections");
        check(fake.Sent == sent, "Forgetting prevents further calendar queries");
        fake.Override = null;
        next.Remember.IsChecked = false;
        next.Account.Text = "another";
        next.Secret.Password = "fixture-only";
        Click(next, next.Proceed);
        Book(next, 0).IsChecked = true;
        Click(next, next.Proceed);
        check(reads == 4 && !store.HasICloud && fake.PutCount == 0, "Session only never stores connection details");
        next.Close();
    }

    private static void AutomationDialog(Action<bool, string> check)
    {
        var data = new ItemData("list_demo", "Fixture", "Untrusted text", new DateOnly(2031, 1, 2));
        var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 2, data, Delete: true, Baseline: data);
        var request = new LocalApproval("pv_demo", DateTimeOffset.UtcNow.AddMinutes(5), "task_delete",
            "Personal", change, ["delete"]);
        var window = new ConfirmWindow("离线演示", request.SourceName, change, request);
        check(window.Destination.Text.Contains("Personal") && window.Heading.Text.Contains("删除") &&
            window.Notes.Text == data.Notes && window.Schedule.Text.Contains("2031") && !window.Approve.IsDefault &&
            window.Choice == null && window.Refuse.Visibility == Visibility.Visible, "Approval preview and inert content");
        window.Refuse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.Choice == false, "Explicit local refusal");
    }

    private static void Series(string path, Action<bool, string> check)
    {
        var day = new DateOnly(2031, 1, 1);
        var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fake = new FakeServer { Expanded = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:meeting
            RECURRENCE-ID:20310103T080000Z
            SUMMARY:Series fixture
            DTSTART:20310103T110000Z
            DTEND:20310103T120000Z
            END:VEVENT
            END:VCALENDAR
            """ };
        var book = new CalendarBook(false, day);
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        using var client = new ICloudClient("fixture", "fixture-only", false, fake);
        var calendar = Pump(client.DiscoverAsync()).Single(c => c.Name == "生活");
        var selected = new CalendarSelection([calendar], calendar);
        void Pull() => owner.ReadCalendars(selected, Pump(client.ReadForSyncAsync(selected, from, from.AddDays(10))),
            day, day.AddDays(10));
        Pull();
        var row = book.Events.Single();
        var editor = owner.CalendarEditor(client, selected, () => true, () => { });
        var window = new AgendaWindow(editor, owner.Backup);
        window.Open(new(row.Id));
        check(row.Recurring && window.Heading.Text == "查看重复日程" && window.Subject.Text == row.Title &&
            !window.Save.IsEnabled && !window.Fields.IsEnabled && window.Message.Text.Contains("重复日程") &&
            row.UnresolvedReminder && window.ReminderInfo.Text.Contains("核对"),
            "Read-only recurring event is clearly labelled");
        var line = (DockPanel)window.Items.Children.OfType<Button>().Single().Content;
        check(line.Children.OfType<Border>().Single().Background == WindowsCalendar.Desktop.Widgets.Palette.Color(calendar.DisplayColor) &&
            line.Children.OfType<StackPanel>().Single().Children.OfType<TextBlock>().First().Text == "↻ Series fixture",
            "Occurrence in the day list retains calendar color without changing the source title");
        window.Close();
        fake.Expanded = fake.Expanded.Replace("T110000Z", "T111500Z");
        fake.QueryTag = "\"moved\"";
        Pull();
        check(book.Events.Single().Id == row.Id && book.Events.Single().Start.Minute == 15 &&
            fake.PutCount == 0, "Series occurrence keeps its desktop id across moves");
    }

    private static void Alarms(string path, Action<bool, string> check)
    {
        var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var day = DateOnly.FromDateTime(from.Date);
        const string alarm = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:not an event note\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n";
        static string Sample(string id, string alarms) =>
            $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:{id}\r\nSUMMARY:{id}\r\nDTSTAMP:20310101T000000Z\r\n" +
            "DTSTART:20310102T100000Z\r\nDTEND:20310102T110000Z\r\n" + alarms + "END:VEVENT\r\nEND:VCALENDAR";
        var server = new FakeServer { ExtraResources = [Sample("early", alarm), Sample("many", alarm + alarm),
            Sample("none", ""), Sample("start", alarm.Replace("-PT15M", "PT0S"))] };
        var book = new CalendarBook(false, day);
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        using var client = new ICloudClient("fixture", "fixture-only", false, server);
        var calendar = CalendarSelection.SuggestDefault(Pump(client.DiscoverAsync()))!;
        var selected = new CalendarSelection([calendar], calendar);
        var view = Pump(client.ReadAsync(selected, from, from.AddDays(5)));
        check(view.Events.Single(e => e.Title == "early").ReminderMinutes == 15 &&
            view.Events.Single(e => e.Title == "many").UnresolvedReminder, "Untracked read projects alarms safely");
        owner.ReadCalendars(selected, Pump(client.ReadForSyncAsync(selected, from, from.AddDays(5))), day, day.AddDays(5));
        var window = new AgendaWindow(owner.CalendarEditor(client, selected, () => true, () => { }), owner.Backup);
        foreach (var (title, label) in new[] { ("early", "提前 15 分钟"), ("start", "开始时提醒"), ("many", "提前 15 分钟") })
        {
            var entry = book.Events.Single(e => e.Title == title);
            window.Open(new(entry.Id));
            check(window.Save.IsEnabled && window.Fields.IsEnabled && window.Notes.Text.Length == 0 &&
                window.ReminderInfo.Visibility == Visibility.Visible && window.ReminderInfo.Text.Contains(label) &&
                entry.UnresolvedReminder == (title == "many") && (title != "many" || entry.Options is { First: 15, Second: 15 }),
                "Display alerts preserved, editable original: " + title);
        }
        window.Open(new(book.Events.Single(e => e.Title == "none").Id));
        check(window.Fields.IsEnabled && window.ReminderInfo.Visibility == Visibility.Collapsed && server.PutCount == 0,
            "Changing selection clears the previous alarm without writing");
        window.Close();
    }

    private static void Recovery(string path, Action<bool, string> check)
    {
        var server = new FakeServer { OnlyStored = true, ExpectedStart = SimpleEvent.Utc(DateTime.Today.AddDays(-30)) };
        var day = DateOnly.FromDateTime(DateTime.Today);
        string id;
        using (var client = new ICloudClient("fixture", "fixture-only", false, server))
        using (var owner = new AccountWorkspace(new CalendarBook(false, day), () => new WorkspaceStore(path)))
        {
            var work = CalendarSelection.SuggestDefault(Pump(client.DiscoverAsync()))!;
            var selection = new CalendarSelection([work], work);
            owner.ReadCalendars(selection, Pump(client.ReadForSyncAsync(selection,
                DateTime.Today.AddDays(-30), DateTime.Today.AddDays(181))), day.AddDays(-30), day.AddDays(181));
            var editor = owner.CalendarEditor(client, selection, () => true, () => { });
            var start = new DateTimeOffset(DateTime.Today.AddHours(11)).ToUniversalTime();
            var item = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0,
                new(editor.Calendar!, "Recovery", When: new(start, start.AddHours(1), "UTC")));
            id = item.ItemId.ToString("N");
            server.Override = r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            var operation = editor.Apply(item, DateTimeOffset.UtcNow);
            check(Pump(editor.DeliverAsync(operation, default)).State == DispatchState.NeedsReview,
                "A lost creation receipt is uncertain");
        }
        server.Override = null;
        var book = new CalendarBook(false, day);
        using var restored = new AccountWorkspace(book, () => new WorkspaceStore(path));
        using var next = new ICloudClient("fixture", "fixture-only", false, server);
        var target = CalendarSelection.SuggestDefault(Pump(next.DiscoverAsync()))!;
        var selected = new CalendarSelection([target], target);
        CalendarSnapshot Read() => Pump(next.ReadForSyncAsync(selected, DateTime.Today.AddDays(-30),
            DateTime.Today.AddDays(181)));
        void Pull(CalendarSnapshot snapshot) => restored.ReadCalendars(selected, snapshot, day.AddDays(-30), day.AddDays(181));
        var before = Read();
        Pull(before);
        var session = restored.CalendarEditor(next, selected, () => true, () => { });
        check(book.Events.Single().Id == id && server.PutCount == 1 && session.Queue.Outstanding.Count == 0,
            "Match exact path and UID after restart, no duplicate or resubmission");

        var original = session.Edit(id);
        var edit = original with { Data = original.Data with { Title = "Revised" } };
        server.Override = r => r.Method == HttpMethod.Get && server.PutCount == 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        var queued = session.Apply(edit, DateTimeOffset.UtcNow);
        check(Pump(session.DeliverAsync(queued, default)).State == DispatchState.NeedsReview,
            "A saved edit without a readback stays pending");
        server.Override = null;
        Pull(before);
        check(session.Queue.Outstanding.Count == 1 && !session.CanEdit(session.Edit(id)) && server.PutCount == 2,
            "Reading an old snapshot cannot clear an unverified edit");
        Pull(Read());
        check(session.Queue.Outstanding.Count == 0 && session.CanEdit(session.Edit(id)) &&
            book.Events.Single().Title == "Revised" && server.PutCount == 2,
            "Reading the selected calendars verifies an exact edit and unlocks it without another PUT");
    }

    private static void RefusedCreation(string path, Action<bool, string> check)
    {
        var server = new FakeServer { OnlyStored = true, ExpectedStart = SimpleEvent.Utc(DateTime.Today.AddDays(-30)) };
        using var accounts = new ICloudAccounts();
        Pump(accounts.AddAsync("fixture", new ICloudClient("fixture", "fixture", false, server), default));
        var target = CalendarSelection.SuggestDefault(accounts.Calendars)!;
        var selected = new CalendarSelection([target], target);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var book = new CalendarBook(false, today);
        CalendarSnapshot Read() => Pump(accounts.ReadForSyncAsync(selected, DateTime.Today.AddDays(-30),
            DateTime.Today.AddDays(181)));
        var time = new DateTimeOffset(DateTime.Today.AddHours(15)).ToUniversalTime();
        ItemChange create;
        Uri? rejected = null;
        using (var first = new AccountWorkspace(book, () => new WorkspaceStore(path)))
        {
            first.ReadCalendars(selected, Read(), today.AddDays(-30), today.AddDays(181));
            var editor = first.CalendarEditor(accounts, selected, () => true, () => { });
            create = new(Guid.NewGuid(), Guid.NewGuid(), 0, new(editor.Calendar!, "Instant",
                When: new(time, time, "UTC"), ReminderMinutes: 30));
            server.Override = request =>
            {
                if (request.Method != HttpMethod.Put) return null;
                rejected = request.RequestUri;
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            };
            var send = editor.Apply(create, DateTimeOffset.UtcNow, automation: true);
            check(Pump(editor.DeliverAsync(send, default)) is { State: DispatchState.Conflict, RefusalStatus: 400 } &&
                rejected != null, "Refused point creation is distinct from an interrupted write");
        }

        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var empty = Read();
        owner.ReadCalendars(selected, empty, today.AddDays(-30), today.AddDays(181));
        var session = owner.CalendarEditor(accounts, selected, () => true, () => { });
        var queue = session.Queue;
        var source = queue.Source(session.Calendar!)!;
        var refused = queue.Find(create.RequestId)!;
        var id = create.ItemId.ToString("N");
        var agenda = new AgendaWindow(session, owner.Backup);
        agenda.Open(new(Id: id, Recover: true));
        var sheet = new EventSheet(session, new(Id: id), book.Events.Single(), book.Events, false);
        check(agenda.WaitingForCalendar && !agenda.Save.IsEnabled && !agenda.Message.Text.Contains("版本冲突") &&
            sheet.WaitingForCalendar, "A rejected creation does not offer a two-version merge");
        void Verify(CalendarSnapshot snapshot) => Pump(owner.VerifyPendingAsync(accounts, selected, snapshot, default));
        int reads = 0;
        HttpStatusCode status = HttpStatusCode.ServiceUnavailable;
        server.Override = r =>
        {
            if (r.Method != HttpMethod.Get || r.RequestUri != rejected) return null;
            reads++;
            return new HttpResponseMessage(status);
        };
        Verify(empty);
        status = HttpStatusCode.OK;
        Verify(empty);
        check(reads == 2 && queue.Find(create.RequestId) == refused && queue.Drafts.Count == 0,
            "Range miss, server error and an existing member never permit a second creation");
        var same = new RemoteItem(rejected!.AbsolutePath, "\"known\"", create.Data, true, UniqueId: refused.CreationUid);
        CalendarSnapshot Snapshot(RemoteItem value) => new([], 0) { Resources = new() { [target.Id] = [value] } };
        status = HttpStatusCode.NotFound;
        Verify(Snapshot(same with { UniqueId = "unrelated" }));
        Verify(Snapshot(same with { Id = "/other.ics" }));
        Verify(Snapshot(same with { Version = "W/\"weak\"" }));
        Verify(Snapshot(same with { Data = create.Data with { ReminderMinutes = 15 } }));
        check(reads == 2 && queue.Find(create.RequestId) == refused, "Collision, move, weak tag or different fields stay protected");
        check(!Pump(accounts.CreationMissingAsync(new CalendarSelection([]), source, refused, default)) &&
            !Pump(accounts.CreationMissingAsync(selected, source, refused with { State = DispatchState.NeedsReview }, default)) &&
            reads == 2, "Unselected sources and uncertain writes do not qualify for a refusal check");
        queue.SaveDraft(create with { RequestId = Guid.NewGuid() });
        Verify(empty);
        check(queue.Drafts.Single().RetryOf == null && queue.Find(create.RequestId) == refused,
            "An existing draft is never replaced");
        queue.DiscardDraft(create.ItemId);
        agenda.Reload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(agenda.Delivery);
        sheet.RefreshVerification(session, book.Events);
        var draft = queue.Drafts.Single();
        check(draft.Data == create.Data && draft.RetryOf == create.RequestId && draft.RequestId != create.RequestId &&
            queue.Find(create.RequestId) is { State: DispatchState.Failed, Attempts: 1 } &&
            queue.Item(create.ItemId) == null && queue.Outstanding.Count == 0 && book.Events.Count == 0 &&
            agenda.Fields.IsEnabled && agenda.Save.IsEnabled && agenda.Point.IsChecked == true &&
            agenda.Subject.Text == create.Data.Title && sheet.ReviewChanges.Visibility == Visibility.Visible &&
            server.PutCount == 0, "Reload restores one editable draft with its alarm and no automatic PUT");
        sheet.ReviewChanges.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(sheet.ReviewId == id, "Draft review preserves the original ID after the optimistic calendar row is removed");
        agenda.Subject.Text = "Amended";
        check(agenda.FlushChanges() && queue.DraftRevision(create.ItemId) == 2, "A changed draft invalidates automation retry");
        server.Override = null;
        agenda.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(agenda.Delivery);
        check(server.PutCount == 1 && server.Address == rejected && queue.Drafts.Count == 0 &&
            queue.Find(draft.RequestId)?.State == DispatchState.Confirmed &&
            session.CanEdit(session.Edit(id)) && book.Events.Single() is { Title: "Amended", ReminderMinutes: 30 } item &&
            item.Start == item.End && item.Start == time, "A fresh user save uses the original conditional URI exactly once");
        agenda.Close();

        var other = create with { ItemId = Guid.NewGuid(), RequestId = Guid.NewGuid() };
        session.Apply(other, DateTimeOffset.UtcNow);
        var attempt = queue.BeginDelivery(source, other.RequestId, DateTimeOffset.UtcNow)!;
        var collision = queue.FinishDelivery(attempt, new(Delivery.Conflict), DateTimeOffset.UtcNow);
        var match = same with { Id = target.Address.AbsolutePath + collision.CreationUid + ".ics",
            UniqueId = collision.CreationUid };
        Verify(Snapshot(match));
        check(queue.Find(other.RequestId) is { State: DispatchState.Confirmed, ConfirmedRevision: 2, Attempts: 1 } &&
            queue.Item(other.ItemId)?.Value.Link?.Base == match && server.PutCount == 1,
            "An exact original after a refusal is confirmed read-only under the same request");
    }

    private static void AutoReview(string path, Action<bool, string> check)
    {
        var server = new FakeServer { OnlyStored = true };
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(path));
        var alerts = new List<string>();
        var warnings = new SyncWarnings { Show = alerts.Add };
        EventSheet? sheet = null;
        AgendaWindow? agenda = null;
        var picker = new ICloudWindow((_, _, _) => { }, owner.DetachCalendars,
            (user, pass, region) => new ICloudClient(user, pass, region, server))
        {
            VerifyPending = owner.VerifyPendingAsync, Warnings = warnings,
            WaitingForCalendar = () => sheet?.WaitingForCalendar == true || agenda?.WaitingForCalendar == true
        };
        EditorSession Current()
        {
            var applied = picker.Applied!.Value;
            return owner.CalendarEditor(applied.Client, applied.Books, () => true, Refresh);
        }
        void Refresh()
        {
            owner.TrackCalendarChanges(picker, warnings);
            sheet?.RefreshVerification(Current(), book.Events);
            agenda?.RefreshVerification(Current());
        }
        picker.TrackedRead += (selection, snapshot, from, until) =>
        {
            owner.ReadCalendars(selection, snapshot, from, until);
            Refresh();
        };
        picker.TrackingEnded += () => owner.StopSharing(SourceKind.ICloud);
        void Proceed()
        {
            picker.Proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var stop = DateTime.UtcNow.AddSeconds(5);
            while (!picker.Proceed.IsEnabled && DateTime.UtcNow < stop)
                picker.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (!picker.Proceed.IsEnabled) throw new TimeoutException("Receipt fixture");
        }
        picker.Account.Text = "fixture";
        picker.Secret.Password = "fixture-only";
        Proceed();
        ((CheckBox)picker.Books.Children[0]).IsChecked = true;
        ((CheckBox)picker.Books.Children[1]).IsChecked = true;
        picker.Confirm.IsChecked = true;
        picker.Track.IsChecked = true;
        Proceed();
        var editor = Current();
        var start = new DateTimeOffset(DateTime.Today.AddHours(11)).ToUniversalTime();
        var item = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0,
            new(editor.Calendar!, "Initial", When: new(start, start.AddHours(1), "UTC")));
        string id = item.ItemId.ToString("N");
        var creation = editor.Apply(item, DateTimeOffset.UtcNow);
        check(Pump(editor.DeliverAsync(creation, default)).State == DispatchState.Confirmed, "Created fixture for review");
        Operation LoseReply(string title)
        {
            var session = Current();
            var prior = session.Edit(id);
            int puts = server.PutCount;
            server.Override = r => r.Method == HttpMethod.Get && server.PutCount > puts ?
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
            var edit = session.Apply(prior with { Data = prior.Data with { Title = title } }, DateTimeOffset.UtcNow);
            var result = Pump(session.DeliverAsync(edit, default));
            server.Override = null;
            check(result.State == DispatchState.NeedsReview && picker.ReviewScheduled &&
                picker.ReviewInterval.TotalSeconds == 2, "Lost reply schedules a single early read on this selection");
            return result;
        }
        var before = (server.Stored, server.Tag);
        var operation = LoseReply("Revised");
        var after = (server.Stored, server.Tag);
        bool conflicting = false;
        picker.EditorRequested += (_, _, request) =>
        {
            sheet = new EventSheet(Current(), request, book.Events.Single(), book.Events);
            check(sheet.WaitingForCalendar && sheet.SourceNotice.Visibility == Visibility.Collapsed &&
                sheet.Edit.Visibility == Visibility.Collapsed, "Passive details give no manual reload instructions");
            if (!conflicting)
            {
                agenda = new AgendaWindow(Current(), owner.Backup);
                agenda.Open(request);
                (server.Stored, server.Tag) = before;
                Pump(picker.ReviewDueAsync());
                Refresh();
                check(picker.ReviewScheduled && picker.ReviewInterval.TotalSeconds == 5 &&
                    sheet.WaitingForCalendar && agenda.WaitingForCalendar && server.PutCount == 2,
                    "Stale read keeps the same locked preview and backs off without repeating a write");
                server.Override = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                Pump(picker.ReviewDueAsync());
                server.Override = null;
                check(picker.ReviewScheduled && picker.ReviewInterval.TotalSeconds == 15 &&
                    sheet.WaitingForCalendar && !owner.CanOpenCalendars, "Network failure suspends access and retries silently");
                (server.Stored, server.Tag) = after;
                Pump(picker.ReviewDueAsync());
                warnings.Flush();
                check(!sheet.WaitingForCalendar && sheet.Edit.Visibility == Visibility.Visible &&
                    sheet.Subject.Text == "Revised" && agenda.Fields.IsEnabled && agenda.Subject.Text == "Revised" &&
                    !picker.ReviewScheduled && alerts.Count == 0 && server.PutCount == 2 &&
                    editor.Queue.Find(operation.Change.RequestId)?.ConfirmedRevision == Current().Edit(id).ExpectedRevision,
                    "The active detail and calendar editor regain editing at the confirmed revision");
                agenda.Close();
                agenda = null;
                int count = server.Sent;
                Pump(picker.RefreshSelectionAsync(true));
                check(server.Sent == count, "Polling does not replace an unlocked editor");
            }
            else
            {
                Pump(picker.ReviewDueAsync());
                warnings.Flush();
                Refresh();
                warnings.Flush();
                check(sheet.ReviewChanges.Visibility == Visibility.Visible && !picker.ReviewScheduled &&
                    sheet.Edit.Visibility == Visibility.Collapsed && alerts.Count == 1 && alerts[0].Contains("核对修改") &&
                    Current().Pending(item.ItemId)?.State == DispatchState.Conflict && server.PutCount == 3,
                    "A divergent edit to the same field raises one actionable conflict, never another PUT");
                sheet.ReviewChanges.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                check(sheet.ReviewId == id, "Conflict action routes the same local identity to review");
            }
            if (!conflicting) sheet.Close();
            sheet = null;
        };
        check(picker.TryOpenEditor(new(Id: id)), "Readback runs while a passive detail sheet is open");
        conflicting = true;
        LoseReply("Local");
        server.Stored = server.Stored!.Replace("SUMMARY:Local", "SUMMARY:Other");
        server.Tag = "\"concurrent\"";
        check(picker.TryOpenEditor(new(Id: id)), "Conflict can be reviewed without going to settings");
        var review = new AgendaWindow(Current(), owner.Backup, _ => ReviewAction.Latest);
        review.Open(new(Id: id, Recover: true));
        check(review.Subject.Text == "Local" && editor.Queue.Drafts.Single().Data.Title == "Local" &&
            editor.Queue.Item(item.ItemId)?.Value.Data.Title == "Other" && server.PutCount == 3,
            "Both versions survive handoff to the existing conflict editor");
        review.ReviewRecoveredCalendar();
        check(review.Subject.Text == "Other" && editor.Queue.Drafts.Count == 0 && server.PutCount == 3,
            "Keeping the latest value clears the draft with no extra remote write");
        review.Close();
        picker.Watch.IsChecked = false;
        var timed = LoseReply("Timer");
        var stop = DateTime.UtcNow.AddSeconds(8);
        while (editor.Queue.Find(timed.Change.RequestId)?.State == DispatchState.NeedsReview && DateTime.UtcNow < stop)
            Pump(Task.Delay(40));
        check(editor.Queue.Find(timed.Change.RequestId)?.State == DispatchState.Confirmed &&
            server.PutCount == 4 && !picker.ReviewScheduled && alerts.Count == 1,
            "The real receipt timer works without a manual refresh or general polling");
        var last = LoseReply("Stay local");
        int sent = server.Sent;
        picker.Track.IsChecked = false;
        Pump(picker.ReviewDueAsync());
        check(!picker.ReviewScheduled && !owner.CanOpenCalendars && server.Sent == sent &&
            editor.Queue.Find(last.Change.RequestId)?.State == DispatchState.NeedsReview,
            "Revoking tracking stops the receipt reader and preserves the original request");
        picker.Close();
    }

    private static void Pump(Task operation)
    {
        var stop = DateTime.UtcNow.AddSeconds(5);
        while (!operation.IsCompleted && DateTime.UtcNow < stop)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!operation.IsCompleted) throw new TimeoutException("Calendar fixture");
        operation.GetAwaiter().GetResult();
    }

    private static T Pump<T>(Task<T> operation)
    {
        Pump((Task)operation);
        return operation.GetAwaiter().GetResult();
    }
}
