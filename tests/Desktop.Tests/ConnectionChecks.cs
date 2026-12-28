using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

internal static class ConnectionChecks
{
    internal static void Run(string path, Action<bool, string> check)
    {
        var saved = new SavedConnections(path);
        check(saved.LoadICloud() == null && saved.LoadOutlook() == null && !Directory.Exists(path),
            "First run does not persist anything");
        var initial = new SavedICloud("fixture-account", "fixture-secret", true,
            ["fixture-visible"], "fixture-default", false);
        var list = new SavedOutlook("fixture-tasks", true);
        saved.SaveICloud(initial);
        saved.SaveOutlook(list);
        var files = Directory.GetFiles(path);
        check(files.Length == 2 && !initial.ToString().Contains("fixture") && !list.ToString().Contains("fixture"),
            "One encrypted file per connection, no diagnostic record dump");
        foreach (var pathName in files)
        {
            byte[] data = File.ReadAllBytes(pathName);
            check(data.AsSpan().IndexOf("fixture"u8) < 0 && data.AsSpan().IndexOf(Encoding.Unicode.GetBytes("fixture")) < 0,
                "No cleartext connection data");
        }
        var cloudFile = files.Single(f => Path.GetFileName(f).StartsWith("icloud"));
        var taskFile = files.Single(f => f != cloudFile);
        File.Copy(taskFile, cloudFile, true);
        try { saved.LoadICloud(); throw new Exception("Accepted another provider's file"); }
        catch (CryptographicException) { check(saved.LoadOutlook() == list, "Separate DPAPI contexts"); }
        saved.SaveICloud(initial);
        using (File.Open(cloudFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { saved.SaveICloud(initial with { Account = "new" }); throw new Exception("Replaced a locked file"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        check(Directory.GetFiles(path).Length == 2 && saved.LoadICloud()?.Account == initial.Account,
            "Failed replacement leaves old connection intact and no temporary file");
        saved.ForgetICloud();
        saved.ForgetOutlook();
        check(!Directory.EnumerateFileSystemEntries(path).Any(), "Forgetting both does not leave a recovery copy");
        CheckSessions(path, check);
        CheckBackgroundPulls(Path.Combine(path, "background"), check);
        SubscriptionChecks.Run(Path.Combine(path, "subscriptions"), check);
        MultiCloudChecks.Run(Path.Combine(path, "cloud-accounts"), check);
    }

    private static void CheckSessions(string path, Action<bool, string> check)
    {
        var saved = new SavedConnections(path);
        var calendar = new FakeServer { OnlyStored = true };
        var tasks = new TaskServer();
        int calls = 0, clients = 0;
        using var reader = new OutlookTaskReader(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new COMException(null, unchecked((int)0x800401E3));
            return tasks.Connect();
        });
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        using var account = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(path, "synthetic.sqlite")), saved);
        ICloudWindow Cloud(SavedConnections store)
        {
            var picker = new ICloudWindow((_, _, _) => throw new Exception("Expected a tracked read"),
                account.DetachCalendars, (user, password, region) =>
                {
                    clients++;
                    return new ICloudClient(user, password, region, calendar);
                }, store);
            picker.TrackedRead += account.ReadCalendars;
            picker.TrackingEnded += () => account.StopSharing(SourceKind.ICloud);
            picker.Closed += (_, _) => account.StopSharing(SourceKind.ICloud);
            return picker;
        }
        OutlookWindow Outlook(SavedConnections store)
        {
            var picker = new OutlookWindow(reader, account.ReadOutlook, account.DetachOutlook, store,
                TimeSpan.FromMilliseconds(15));
            picker.TrackingEnded += () => account.StopSharing(SourceKind.Outlook);
            picker.Closed += (_, _) => account.StopSharing(SourceKind.Outlook);
            return picker;
        }
        bool waited = false;
        var sessions = new AccountConnections(saved, Cloud, Outlook, (source, text) =>
        {
            if (source == SourceKind.Outlook && text?.Contains("等待") == true) waited = true;
        });
        sessions.SetActive(true);
        check(sessions.Cloud == null && sessions.Outlook == null, "No saved sources, no background pickers");
        sessions.SetActive(false);
        using var client = new ICloudClient("fixture", "fixture-only", false, calendar);
        var discovery = client.DiscoverAsync();
        PumpUntil(() => discovery.IsCompleted);
        var work = CalendarSelection.SuggestDefault(discovery.GetAwaiter().GetResult())!;
        saved.SaveICloud(new("fixture", "fixture-only", false, [work.Id], work.Id, true));
        saved.SaveOutlook(new(tasks.Selection.Identity, true));
        sessions.SetActive(false);
        sessions.Show(SourceKind.Outlook, null);
        sessions.Show(SourceKind.ICloud, null);
        check(clients == 0 && calls == 0, "Paused and private sessions cannot reconnect");
        sessions.SetActive(true);
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenCalendars && account.CanOpenTasks);
        check(waited && clients == 1 && calls == 3 && sessions.Cloud?.IsVisible == false &&
            sessions.Outlook?.IsVisible == false, "Retry a late Outlook once without duplicating iCloud or showing UI");
        check(account.Access.Available.Count == 2 && account.Access.Granted.Count == 0 &&
            !account.Access.HasWrite, "Restoring both sources grants no assistant access");
        var source = account.Access.Available.Single(s => s.Kind == SourceKind.ICloud);
        account.Permissions.Apply(account.Access.Available.ToArray(), false, true, [source.Id]);
        var cloud = sessions.Cloud!;
        var outlook = sessions.Outlook!;
        cloud.Close();
        outlook.Close();
        check(sessions.Cloud == cloud && sessions.Outlook == outlook && account.Access.Granted.Count == 2,
            "Dismissing both pickers preserves the verified assistant grants");
        var prior = account.Access.Granted.ToDictionary(s => s.Id, s => s.LastRead);
        cloud.Poll();
        outlook.Poll();
        PumpUntil(() => account.Access.Granted.Count == 2 && account.Access.Granted.All(s => s.LastRead > prior[s.Id]));
        account.EnableRefresh((target, run) => target.Kind == SourceKind.ICloud
            ? sessions.Cloud!.UseVerified((channel, selection, token) => run(
                account.CalendarEditor(channel, selection, () => true, () => { }, target.Id), token))
            : sessions.Outlook!.UseVerified((channel, selection, token) => run(
                account.OutlookEditor(channel, selection, () => true, () => { }, target.Id), token)));
        var service = new ReadService(book, scope: account.Access);
        JsonElement Query(string name) => JsonElement.Parse(service.Handle(
            JsonSerializer.Serialize(new { name, arguments = new { } }), false, false));
        check(Query("source_list").GetProperty("data").GetProperty("items").GetArrayLength() == 2 &&
            account.Access.CanWrite(source.Id) && !account.Access.Notes && account.Access.Locations,
            "CLI and MCP retain only the authorized sources, fields and approval scope across background polls");
        prior = account.Access.Granted.ToDictionary(s => s.Id, s => s.LastRead);
        check(Query("sync_refresh").GetProperty("data").GetProperty("state").ValueEquals("requested"),
            "A background assistant request can still reach both verified readers");
        PumpUntil(() => account.Access.PendingRefresh.IsCompleted);
        check(account.Access.Granted.Count == 2 && account.Access.Granted.All(s =>
            !s.RefreshFailed && s.LastRead > prior[s.Id]) && !cloud.IsVisible && !outlook.IsVisible,
            "Assistant refresh completes without reopening a picker or changing the grant");
        var preferences = new CalendarVisibility(saved);
        var list = account.Access.Granted.Single(s => s.Kind == SourceKind.Outlook);
        var draftSession = account.OutlookEditor(reader, outlook.Applied!.Value.Lists, () => true, () => { });
        var local = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, new(list.Id, "Draft", "Private note"));
        draftSession.Queue.SaveDraft(local);
        bool editing = true, refreshed = false;
        LocalCopy[] Copies(AccessSource selected) => account.LocalCopies(selected, (_, _) => { }, () => editing,
            () => refreshed = true).ToArray();
        var before = Copies(list).Single();
        check(before.Title == "Draft" && before.State == "draft" && before.Discard != null && Copies(source).Length == 0,
            "Draft inspection is limited to the granted source");
        try { before.Discard!(); throw new Exception("An open editor was discarded"); }
        catch (ChangeRejected failure) when (failure.Code == "BUSY") { }
        editing = false;
        draftSession.Queue.SaveDraft(local with { Data = local.Data with { Notes = "New" } });
        var after = Copies(list).Single();
        check(before.Revision != after.Revision && !refreshed, "Unpublished field changes invalidate draft handles");
        after.Discard!();
        check(Copies(list).Length == 0 && refreshed && account.CanOpenTasks, "Discard never submits to Outlook");
        SourceSettings Current(AccessSource selected) => account.Preferences(selected, sessions, preferences, () => { });
        check(Current(source).IsDefault && Current(list).IsDefault && Current(source).Refresh && Current(list).Refresh,
            "Both pickers report verified defaults and independent watchers");
        Current(source).Change(false, null, null);
        check(!Current(source).Visible && account.CanOpenCalendars && account.Access.CanWrite(source.Id),
            "Presentation visibility keeps the verified range");
        Current(source).Change(true, null, null);
        Current(source).Change(null, false, false);
        Current(list).Change(null, false, false);
        check(saved.LoadICloud()?.DefaultId == null && saved.LoadOutlook() is { Additional.Length: 0, DefaultIdentity: null } &&
            !Current(source).Refresh && !Current(list).Refresh && !Current(source).IsDefault && !Current(list).IsDefault &&
            !account.Access.CanWrite(source.Id) && cloud.Confirm.IsChecked == false && outlook.NewList.SelectedIndex == 0,
            "Clearing defaults never silently grants a new write destination");
        Current(source).Change(null, true, true);
        Current(list).Change(null, true, true);
        check(saved.LoadICloud()?.DefaultId == work.Id && saved.LoadOutlook()?.Additional == null &&
            Current(source).Refresh && Current(list).Refresh && Current(source).IsDefault && Current(list).IsDefault &&
            account.Access.CanWrite(source.Id) && cloud.Confirm.IsChecked == true && outlook.NewList.SelectedIndex == 1,
            "Both defaults survive the round trip with the original verified grants");
        var lastScan = book.EventsReadAt;
        calendar.Override = _ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        var missed = cloud.RefreshSelectionAsync(manual: true);
        PumpUntil(() => missed.IsCompleted);
        missed.GetAwaiter().GetResult();
        check(lastScan != null && lastScan == book.EventsReadAt && !account.CanOpenCalendars &&
            !account.Access.CanWrite(source.Id) && account.CanOpenTasks,
            "One transient calendar outage preserves the last desktop snapshot but revokes live writes");
        calendar.Override = null;
        sessions.SetActive(false);
        check(sessions.Cloud == null && sessions.Outlook == null && !account.CanOpenCalendars &&
            !account.CanOpenTasks && account.Access.Granted.Count == 0 && !account.Access.Locations &&
            !Query("source_list").GetProperty("ok").GetBoolean(),
            "Pause closes both hidden windows and suspends sharing");
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenCalendars && account.CanOpenTasks);
        check(account.Access.Granted.Count == 2 && account.Access.CanWrite(source.Id) && account.Access.Locations &&
            !account.Access.Notes, "Verified reconnection restores the saved permissions after a pause");
        sessions.SetActive(false);
        calendar.Duplicate = true;
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenCalendars && account.CanOpenTasks);
        var original = account.Access.Granted.Single(s => s.Kind == SourceKind.ICloud);
        check(original.Id == source.Id && !original.IsDefault && !account.Access.HasWrite &&
            account.Access.Granted.Any(s => s.Kind == SourceKind.Outlook),
            "A hidden namesake preserves the original read grant but a lost default cannot restore write access");
        var current = sessions.Cloud!;
        var choices = current.Books.Children.OfType<CheckBox>().Where(c => ((CloudCalendar)c.Tag).Name == work.Name).ToArray();
        var hidden = choices.Single(c => c.IsChecked != true);
        var sibling = (CloudCalendar)hidden.Tag;
        check(choices.Length == 2 && sibling.DisplayName != original.DisplayName && sibling.Id != work.Id,
            "Same-account calendar labels distinguish even an unselected sibling");
        hidden.IsChecked = true;
        current.Proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => current.Proceed.IsEnabled);
        var calendars = account.Access.Available.Where(s => s.Kind == SourceKind.ICloud).ToArray();
        var other = calendars.Single(s => s.Id != source.Id);
        check(calendars.Length == 2 && calendars.All(s => s.Name == work.Name && account.Access.Grantable.ContainsKey(s.Id))
            && other.DisplayName == sibling.DisplayName && !other.CanWrite &&
            account.Access.Granted.Single(s => s.Kind == SourceKind.ICloud).Id == source.Id,
            "Both namesakes can be chosen separately and showing a new one does not grant it");
        account.Permissions.Apply([other], false, false, []);
        calendar.Queried.Clear();
        check(Query("sync_refresh").GetProperty("data").GetProperty("state").ValueEquals("requested"),
            "The newly selected read-only namesake accepts a scoped refresh");
        PumpUntil(() => account.Access.PendingRefresh.IsCompleted);
        check(calendar.Queried.SetEquals([FakeServer.Home + "other/"]) &&
            account.Access.Granted.Single() is { RefreshFailed: false, CanWrite: false } grant && grant.Id == other.Id,
            "The refresh never queries the writable sibling or adds write access");
        sessions.SetActive(false);
        account.Permissions.Revoke();
        check(saved.HasICloud && saved.HasOutlook, "Revoking access while paused leaves connection settings alone");
        File.WriteAllBytes(Directory.GetFiles(path, "icloud.*").Single(), [1, 2, 3]);
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenTasks);
        check(!account.CanOpenCalendars && clients == 3 && sessions.Cloud!.Notice.Text.Contains("加密") &&
            account.Access.Granted.Count == 0, "Damaged login cannot send credentials or prevent Outlook restoration");
        sessions.SetActive(false);
        check(tasks.Added == 0 && tasks.Saves == 0 && calendar.PutCount == 0, "Reconnect never sends a change");
    }

    private static void CheckBackgroundPulls(string path, Action<bool, string> check)
    {
        var saved = new SavedConnections(path);
        var start = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(10)).ToUniversalTime();
        using var calendar = new FakeServer
        {
            OnlyStored = true,
            Address = new Uri("https://caldav.icloud.com/test/calendars/work/sample.ics"),
            Stored = EventDocument.Create("sample", new("fixture", "before",
                When: new(start, start.AddHours(1), "UTC")), start)
        };
        using var client = new ICloudClient("fixture", "fixture-only", false, calendar);
        var discovery = client.DiscoverAsync();
        PumpUntil(() => discovery.IsCompleted);
        var work = CalendarSelection.SuggestDefault(discovery.GetAwaiter().GetResult())!;
        var tasks = new TaskServer();
        new TaskServer.TaskObject(tasks) { Subject = "before" }.Save();
        saved.SaveICloud(new("fixture", "fixture-only", false, [work.Id], null, false));
        saved.SaveOutlook(new(tasks.Selection.Identity, false));

        string? appointment = null, task = null;
        int cloudReads = 0, taskReads = 0;
        using var reader = new OutlookTaskReader(tasks.Connect);
        var sessions = new AccountConnections(saved,
            store => new ICloudWindow((data, _, _) =>
            {
                appointment = data.Events.Single().Title;
                cloudReads++;
            }, () => { }, (login, secret, region) => new ICloudClient(login, secret, region, calendar), store),
            store => new OutlookWindow(reader, (batch, tracked) =>
            {
                if (tracked) throw new InvalidOperationException("Unexpected Outlook storage");
                task = batch.Snapshots.Single().Tasks.Single().Title;
                taskReads++;
            }, () => { }, store), (_, _) => { });
        sessions.SetActive(true);
        PumpUntil(() => appointment == "before" && task == "before");
        var cloud = sessions.Cloud!;
        var outlook = sessions.Outlook!;
        check(cloud.PollInterval == TimeSpan.FromMinutes(2) && outlook.PollInterval == TimeSpan.FromMinutes(1) &&
            cloud.Watch.IsChecked == true && outlook.Watch.IsChecked == true && !cloud.IsVisible && !outlook.IsVisible &&
            cloud.Track.IsChecked == false && outlook.Track.IsChecked == false,
            "Background reads start at two and one minute intervals without saving local copies");

        // Exercise both ways the real picker HWNDs can close. Keep this fixture off screen and inactive.
        var settings = new Window { ShowInTaskbar = false, ShowActivated = false };
        _ = new WindowInteropHelper(settings).EnsureHandle();
        foreach (var picker in new Window[] { cloud, outlook })
        {
            picker.ShowInTaskbar = picker.ShowActivated = false;
            picker.WindowStartupLocation = WindowStartupLocation.Manual;
            picker.Left = picker.Top = -32000;
        }
        sessions.Show(SourceKind.ICloud, settings);
        sessions.Show(SourceKind.Outlook, settings);
        check(cloud.IsVisible && outlook.IsVisible, "Show the existing connections in settings");
        cloud.AddAccount.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        cloud.Account.Text = "unfinished";
        cloud.Secret.Password = "fixture-only";
        cloud.Close();
        settings.Close();
        check(!cloud.IsVisible && !outlook.IsVisible && sessions.Cloud == cloud && sessions.Outlook == outlook &&
            cloudReads == 1 && taskReads == 1, "Closing a picker or its owner keeps one live connection per source");
        check(cloud.Secret.Password.Length == 0 && cloud.Account.Text.Length == 0 &&
            cloud.Choices.Visibility == Visibility.Visible, "Hiding an unfinished login clears the form and resumes the prior selection");

        calendar.Stored = calendar.Stored.Replace("SUMMARY:before", "SUMMARY:after");
        calendar.Tag = "\"after\"";
        tasks.Item!.Subject = "after";
        cloud.PollInterval = outlook.PollInterval = TimeSpan.FromMilliseconds(35);
        PumpUntil(() => appointment == "after" && task == "after");
        check(cloudReads >= 2 && taskReads >= 2 && !cloud.IsVisible && !outlook.IsVisible &&
            saved.LoadICloud()?.Track == false && saved.LoadOutlook()?.Track == false,
            "Real dispatcher timers refresh both hidden read-only views without enabling storage");

        cloud.Watch.IsChecked = false;
        PumpUntil(() => cloud.Proceed.IsEnabled);
        int lastCloud = cloudReads, lastTasks = taskReads;
        PumpUntil(() => taskReads >= lastTasks + 2);
        check(cloudReads == lastCloud, "Turning off iCloud polling leaves Outlook running");
        outlook.Watch.IsChecked = false;
        PumpUntil(() => outlook.RefreshButton.IsEnabled);
        lastTasks = taskReads;
        var manual = sessions.RefreshAllAsync();
        PumpUntil(() => manual.IsCompleted);
        manual.GetAwaiter().GetResult();
        check(taskReads == lastTasks + 1 && cloudReads == lastCloud + 1 &&
            cloud.Watch.IsChecked == false && outlook.Watch.IsChecked == false &&
            !cloud.IsVisible && !outlook.IsVisible && !saved.LoadOutlook()!.Track && !saved.LoadICloud()!.Track,
            "Tray refresh updates only applied selections without changing polling or storage");
        lastTasks = taskReads;
        cloud.Watch.IsChecked = true;
        PumpUntil(() => cloudReads >= lastCloud + 2);
        check(taskReads == lastTasks, "Turning off Outlook polling leaves iCloud running");
        outlook.Watch.IsChecked = true;
        sessions.SetActive(false);
        lastCloud = cloudReads;
        lastTasks = taskReads;
        var delay = Task.Delay(120);
        PumpUntil(() => delay.IsCompleted);
        check(sessions.Cloud == null && sessions.Outlook == null && lastCloud == cloudReads && lastTasks == taskReads,
            "Pause destroys both background connections and prevents subsequent ticks");
        sessions.SetActive(true);
        PumpUntil(() => cloudReads > lastCloud && taskReads > lastTasks);
        check(sessions.Cloud != cloud && sessions.Outlook != outlook && sessions.Cloud!.Watch.IsChecked == true &&
            sessions.Outlook!.Watch.IsChecked == true && calendar.PutCount == 0 && tasks.Saves == 1 && tasks.Added == 0,
            "Resume creates fresh polling connections without remote writes");
        sessions.SetActive(false);
    }

    private static void PumpUntil(Func<bool> ready)
    {
        var stop = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < stop)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!ready()) throw new TimeoutException("Restoring synthetic connections");
    }
}
