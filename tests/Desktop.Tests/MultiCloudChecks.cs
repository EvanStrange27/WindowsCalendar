using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.Storage;

internal static class MultiCloudChecks
{
    internal static void Run(string directory, Action<bool, string> check)
    {
        Directory.CreateDirectory(directory);
        var saved = new SavedConnections(directory);
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(directory, "test.sqlite")), saved);
        // Identical resource paths, names, UIDs and versions across accounts must remain independent.
        var start = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(10)).ToUniversalTime();
        FakeServer Server(string account, string title)
        {
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account}:mock-{account}"));
            return new FakeServer
            {
                OnlyStored = true, Tag = "\"start\"",
                Address = new Uri("https://caldav.icloud.com/test/calendars/work/same.ics"),
                Stored = EventDocument.Create("same", new("fixture", title, When: new(start, start.AddHours(1), "UTC")), start),
                Override = req => req.Headers.Authorization?.Parameter == auth ? null :
                    throw new InvalidOperationException("Wrong account credentials")
            };
        }
        using var first = Server("left", "Left entry");
        using var second = Server("right", "Right entry");
        int clears = 0;
        ICloudWindow Open()
        {
            var window = new ICloudWindow((_, _, _) => throw new Exception("Expected tracked selection"),
                () => { clears++; owner.DetachCalendars(); }, (user, password, mainland) => new ICloudClient(user, password, mainland,
                    user switch { "left" => first, "right" => second, _ => throw new Exception("Unexpected login") }), saved);
            window.TrackedRead += owner.ReadCalendars;
            window.TrackingEnded += () => owner.StopSharing(SourceKind.ICloud);
            window.Closed += (_, _) => owner.StopSharing(SourceKind.ICloud);
            Wait(window.RestoreAsync());
            return window;
        }
        var picker = Open();
        CheckBox Choice(int index) => (CheckBox)picker.Books.Children[index];
        void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(() => picker.Proceed.IsEnabled);
        }
        void Login(string account)
        {
            picker.Account.Text = account;
            picker.Secret.Password = "mock-" + account;
            Click(picker.Proceed);
        }
        check(!picker.SelectAllBooks.IsEnabled, "An empty calendar selection cannot be toggled");
        Login("left");
        Choice(1).IsChecked = true;
        Click(picker.AddAccount);
        check(picker.Credentials.Visibility == Visibility.Visible && picker.Secret.Password.Length == 0,
            "Adding an account does not prefill its password");
        Login("right");
        check(picker.Accounts.Items.Count == 2 && picker.Books.Children.Count == 6 &&
            Choice(1).IsChecked == true && Choice(4).IsChecked == false, "A second login keeps prior checkboxes");
        picker.Books.Measure(new Size(395, double.PositiveInfinity));
        picker.Books.Arrange(new Rect(new Point(), picker.Books.DesiredSize));
        check(picker.Books.Children.OfType<CheckBox>().All(c => c.ActualHeight >= 32) &&
            picker.Books.ActualHeight >= 32 * 6, "All calendar lists have distinct, comfortably spaced hit targets");
        var sent = first.Sent + second.Sent;
        var invalidations = clears;
        check(picker.SelectAllBooks.IsChecked == null, "A rebuilt catalog shows its partial selection");
        picker.SelectAllBooks.ToggleSelection();
        check(picker.SelectAllBooks.IsChecked == true && picker.Books.Children.OfType<CheckBox>().All(b => b.IsChecked == true) &&
            picker.Confirm.IsChecked == false && !saved.LoadAccounts().Any(l => l.Visible.Length > 0) &&
            clears == invalidations + 1 && first.Sent + second.Sent == sent,
            "Select all calendars including read-only books without saving, reading or confirming a default");
        picker.SelectAllBooks.ToggleSelection();
        check(picker.SelectAllBooks.IsChecked == false && clears == invalidations + 2 &&
            picker.Books.Children.OfType<CheckBox>().All(b => b.IsChecked == false),
            "Clearing the calendar selection invalidates the snapshot once");
        Choice(1).IsChecked = true;
        var left = (CloudCalendar)Choice(1).Tag;
        var right = (CloudCalendar)Choice(4).Tag;
        check(left.Name == "工作" && right.Name == left.Name && left.Id != right.Id &&
            left.DisplayName == "账户 1 · 工作" && right.DisplayName == "账户 2 · 工作" &&
            left.Address == right.Address, "Account labels distinguish matching books at the same path");
        var firstGroup = picker.AccountChoices.Children.OfType<SelectAllBox>().Single(box => (string)box.Tag == left.AccessAccountId);
        var otherChecked = Choice(4).IsChecked;
        firstGroup.ToggleSelection();
        check(Choice(0).IsChecked == true && Choice(1).IsChecked == true && Choice(4).IsChecked == otherChecked,
            "Batch calendar connection selection is limited to its account");
        firstGroup.ToggleSelection();
        Choice(1).IsChecked = true;
        Choice(0).IsChecked = Choice(4).IsChecked = true;
        picker.DefaultBook.SelectedItem = right;
        picker.Confirm.IsChecked = picker.Track.IsChecked = true;
        Click(picker.Proceed);
        check(owner.CanOpenCalendars && book.Events.Count == 2 &&
            first.Queried.SetEquals([FakeServer.Home + "private/", FakeServer.Home + "work/"]) &&
            second.Queried.SetEquals([FakeServer.Home + "work/"]) && first.PutCount + second.PutCount == 0,
            "Only checked books are read and merged across accounts");
        var a = book.Events.Single(e => e.Title == "Left entry");
        var b = book.Events.Single(e => e.Title == "Right entry");
        check(a.SourceId != b.SourceId && a.Id != b.Id && a.SourceName != b.SourceName &&
            owner.Access.Available.Single(s => s.IsDefault).Id == b.SourceId && owner.Access.Granted.Count == 0,
            "Two local events and exactly one default without implicit grants");
        var logins = saved.LoadAccounts();
        check(logins is [{ Account: "left", Track: true, DefaultId: null, Visible.Length: 2 },
            { Account: "right", Track: true, Visible.Length: 1 }] && logins[0].Visible.Contains(left.Id) &&
            logins[1].Visible[0] == right.Id && logins[1].DefaultId == right.Id,
            "Each login stores only its own selected identities");

        var allowed = owner.Access.Available.Single(s => s.Id != a.SourceId && s.Id != b.SourceId);
        owner.Permissions.Apply([allowed], false, false, []);
        owner.EnableRefresh((source, run) => picker.UseVerified((session, selected, ct) =>
            run(owner.CalendarEditor(session, selected, () => true, () => { }, source.Id), ct)));
        var service = new ReadService(book, scope: owner.Access);
        JsonElement Query(string name, object arguments) => JsonElement.Parse(
            service.Handle(JsonSerializer.Serialize(new { name, arguments }), false, false));
        bool Call(string name, object arguments) => Query(name, arguments).GetProperty("ok").GetBoolean();
        first.Queried.Clear();
        int before = second.Sent;
        check(!Call("event_get", new { id = b.Id }) && !Call("sync_refresh", new { sourceId = a.SourceId }) &&
            Call("sync_refresh", new { sourceId = allowed.Id }), "Only a granted book accepts an automation pull");
        Wait(owner.Access.PendingRefresh);
        check(first.Queried.SetEquals([FakeServer.Home + "private/"]) && second.Sent == before &&
            !owner.Access.Granted.Single().RefreshFailed && book.Events.Count == 2,
            "Scoped refresh contacts one account and leaves the rest visible");

        var dialog = new AccessWindow(owner.Permissions);
        string Account(string id) => owner.Access.Available.Single(s => s.Id == id).AccountId!;
        CheckBox Read(string id) => dialog.Choices.Children.OfType<CheckBox>().Single(c => ((AccessSource)c.Tag).Id == Account(id));
        CheckBox Write(string id) => dialog.WriteChoices.Children.OfType<CheckBox>().Single(c => (string)c.Tag == Account(id));
        static string Label(CheckBox box) => System.Windows.Automation.AutomationProperties.GetName(box);
        check(dialog.Choices.Children.Count == 2 && Read(a.SourceId) == Read(allowed.Id) &&
            Read(a.SourceId).IsChecked == null, "Previously granting one calendar leaves the account partially checked");
        Click(dialog.Apply);
        check(owner.Access.Granted.Single().Id == allowed.Id && !saved.LoadAccess()!.Sources.Single().WholeAccount,
            "Saving unrelated choices cannot expand a legacy grant to an entire account");
        foreach (var entry in new[] { a, b })
        {
            var read = Read(entry.SourceId);
            check(read.IsEnabled && read.IsChecked != true && Label(read).Contains(entry == a ? "账户 1" : "账户 2") &&
                !Write(entry.SourceId).IsEnabled &&
                Label(Write(entry.SourceId)) == Label(read).Replace("查询 ·", "修改 ·") &&
                Label(read).EndsWith("  默认") == (entry == b),
                "Only the default calendar has a marker after the desktop label");
        }
        Read(allowed.Id).IsChecked = false;
        Read(a.SourceId).IsChecked = true;
        Click(dialog.Apply);
        first.Queried.Clear();
        check(Call("event_get", new { id = a.Id }) && !Call("event_get", new { id = b.Id }) &&
            !Call("sync_refresh", new { sourceId = b.SourceId }) && Call("sync_refresh", new { sourceId = a.SourceId }),
            "Granting one namesake cannot expose events or refresh the other");
        Wait(owner.Access.PendingRefresh);
        check(first.Queried.SetEquals([FakeServer.Home + "work/"]) && second.Sent == before &&
            owner.Access.Granted.Count == 2 && owner.Access.Granted.Any(s => s is { RefreshFailed: false, Name: "工作" }),
            "A namesake refresh contacts only the authorized account at the shared path");
        Read(b.SourceId).IsChecked = true;
        Write(b.SourceId).IsChecked = true;
        Click(dialog.Apply);
        var listed = Query("source_list", new { }).GetProperty("data").GetProperty("items").EnumerateArray()
            .ToDictionary(s => s.GetProperty("id").GetString()!, s => s.GetProperty("name").GetString());
        check(listed.Count == 3 && listed[a.SourceId] == a.SourceName && listed[b.SourceId] == b.SourceName &&
            !owner.Access.CanWrite(a.SourceId) && owner.Access.CanWrite(b.SourceId),
            "Source listing matches both labels and only the second grant permits a write request");
        check(saved.LoadAccess() is { Sources.Length: 2 } access && access.Sources.All(s => s.WholeAccount) &&
            access.Sources.Single(s => s.Write).Id == Account(b.SourceId),
            "Encrypted grants retain the original names and distinct local IDs, never the transient labels");
        dialog.Close();

        EditorSession? active = null;
        picker.EditorRequested += (session, selected, _) => active = owner.CalendarEditor(session, selected, () => true, () => { });
        Click(picker.Editor);
        var editor = active ?? throw new Exception("Expected calendar editor");
        ItemChange Create(string source) => new(Guid.NewGuid(), Guid.NewGuid(), 0,
            new(source, "Draft", When: new(start, start.AddHours(1), "UTC")));
        check(editor.Calendar == b.SourceId && editor.Name(a.SourceId) != editor.Name(b.SourceId) &&
            editor.CanEdit(Create(b.SourceId)) && editor.CanEdit(Create(a.SourceId)),
            "Both named accounts accept creation while the second remains the default");
        void Rename(Appointment item, string title)
        {
            var draft = editor.Edit(item.Id);
            var op = editor.Apply(draft with { Data = draft.Data with { Title = title } }, DateTimeOffset.UtcNow);
            var sent = editor.DeliverAsync(op, default);
            Wait(sent);
            check(sent.Result.State == DispatchState.Confirmed, "Scoped write verified by its provider");
        }
        Rename(a, "Updated left");
        check(first.PutCount == 1 && second.Sent == before && first.Stored!.Contains("SUMMARY:Updated left"),
            "An edit on the non-default account stays there");
        before = first.Sent;
        Rename(b, "Updated right");
        check(second.PutCount == 1 && first.Sent == before && second.Stored!.Contains("SUMMARY:Updated right"),
            "The other identical path is written through its own account");
        picker.Close();
        saved.SaveAccounts([logins[1], logins[0]]);
        picker = Open();
        check(owner.Access.Granted.Count == 3 && owner.Access.CanWrite(b.SourceId) && !owner.Access.CanWrite(a.SourceId) &&
            owner.Access.Granted.Single(s => s.Id == b.SourceId).DisplayName == left.DisplayName &&
            owner.Access.Granted.Single(s => s.Id == a.SourceId).DisplayName == right.DisplayName,
            "Reversing account order swaps labels without moving authorization or write access");
        owner.Permissions.Apply([owner.Access.Available.Single(s => s.Id == b.SourceId)], false, false, []);
        sent = first.Sent + second.Sent;
        invalidations = clears;
        picker.SelectAllBooks.ToggleSelection();
        picker.SelectAllBooks.ToggleSelection();
        var cleared = saved.LoadAccounts();
        check(picker.Confirm.IsChecked == true && (picker.DefaultBook.SelectedItem as CloudCalendar)?.Id == right.Id &&
            cleared.All(l => l.Visible.Length == 0) && cleared.Single(l => l.Account == "right").DefaultId == right.Id &&
            first.Sent + second.Sent == sent && clears == invalidations + 2 && !owner.CanOpenCalendars,
            "Clearing restored calendars revokes only visibility and keeps the original confirmed default");
        picker.Close();
        saved.SaveAccounts(logins);
        var auth = second.Override;
        second.Override = _ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        picker = Open();
        check(owner.CanOpenCalendars && book.Events.Count == 1 && book.Events[0].Id == a.Id && owner.Access.Granted.Count == 0 &&
            picker.Confirm.IsChecked == false && saved.LoadAccounts()[1].DefaultId == right.Id,
            "One unavailable login does not block its sibling or redirect the saved default");
        before = second.Sent;
        var prior = first.Sent;
        picker.Poll();
        Pump(() => picker.Proceed.IsEnabled);
        check(first.Sent > prior && second.Sent == before && book.Events.Single().Id == a.Id &&
            saved.LoadAccounts()[1].DefaultId == right.Id, "Poll the healthy account without retrying a rejected password");
        picker.Close();
        second.Override = _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        picker = Open();
        check(book.Events.Single().Id == a.Id, "Partial startup keeps the verified account during transient failures");
        second.Override = auth;
        picker.Poll();
        Pump(() => picker.Proceed.IsEnabled);
        check(book.Events.Count == 2 && book.Events.Any(e => e.Id == b.Id) && picker.Confirm.IsChecked == true &&
            (picker.DefaultBook.SelectedItem as CloudCalendar)?.Id == right.Id,
            "A transiently unavailable login rejoins the next poll with its original default");
        picker.Close();
        picker = Open();
        check(picker.Accounts.Items.Count == 2 && Choice(0).IsChecked == true && Choice(1).IsChecked == true &&
            Choice(4).IsChecked == true && picker.Confirm.IsChecked == true &&
            (picker.DefaultBook.SelectedItem as CloudCalendar)?.Id == right.Id &&
            book.Events.Single(e => e.Id == a.Id).Title == "Updated left" &&
            book.Events.Single(e => e.Id == b.Id).Title == "Updated right",
            "Reopening restores exact accounts, default and stable item identities");
        check(owner.Access.Granted.Single().Id == b.SourceId && !owner.Access.HasWrite,
            "Reopening does not extend an explicit read grant");
        picker.Accounts.SelectedIndex = 1;
        Click(picker.Forget);
        check(saved.LoadAccounts() is [{ Account: "left", Visible.Length: 2, DefaultId: null }] &&
            picker.Accounts.Items.Count == 1 && picker.Confirm.IsChecked == false,
            "Forgetting one account removes its default without selecting a namesake");
        picker.Close();
        before = second.Sent;
        picker = Open();
        check(book.Events.Single().Id == a.Id && owner.Access.Granted.Count == 0 && second.Sent == before &&
            first.PutCount == 1 && second.PutCount == 1,
            "The forgotten account stays disconnected and neither write replays");
        picker.Close();
    }

    private static void Pump(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!ready()) throw new TimeoutException("Synthetic multi-account operation");
    }

    private static void Wait(Task operation)
    {
        Pump(() => operation.IsCompleted);
        operation.GetAwaiter().GetResult();
    }
}
