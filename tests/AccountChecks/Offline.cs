using System.Text;

namespace AccountChecks;

internal static class Offline
{
    private static int passed;
    private static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException(name);
        passed++;
    }

    private static void Refuse(Action action, string label)
    {
        try { action(); }
        catch (GuardFailure) { passed++; return; }
        throw new Exception(label);
    }

    internal static int Run()
    {
        var folder = Directory.CreateTempSubdirectory("WindowsCalendar-Fixture-");
        try
        {
            const string secret = "fictional-persisted-identifier";
            using (var first = new Receipt<string>(folder.FullName, "sample"))
            {
                first.Save(secret);
                try
                {
                    using var contender = new Receipt<string>(folder.FullName, "sample");
                    throw new Exception("Concurrent writers");
                }
                catch (IOException) { passed++; }
            }
            using (var reopened = new Receipt<string>(folder.FullName, "sample"))
                Check(reopened.Read() == secret, "Recover receipt after restart");
            Check(folder.EnumerateFiles().All(f => !Encoding.UTF8.GetString(File.ReadAllBytes(f.FullName))
                .Contains(secret)), "No plaintext receipt");
            CheckTasks(folder.FullName);
            CheckCloud(folder.FullName).GetAwaiter().GetResult();
            CheckWindow(folder.FullName);
        }
        finally { folder.Delete(true); }
        Console.WriteLine($"Passed {passed} offline account checks");
        return 0;
    }

    private static void CheckWindow(string folder)
    {
        var server = new FakeServer();
        using var receipt = new Receipt<EventRecord>(folder, "window");
        var window = new CloudWindow(receipt, server);
        window.Account.Text = "fixture";
        window.Password.Password = "fictional";
        void Press(System.Windows.Controls.Button button)
        {
            Check(button.IsEnabled, "Command enabled");
            button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!window.Form.IsEnabled && DateTime.UtcNow < timeout)
                window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
            if (!window.Form.IsEnabled) throw new TimeoutException("Incomplete WPF operation");
        }

        Press(window.Connect);
        Check(window.Account.Text.Length == 0 && window.Password.Password.Length == 0 && server.PutCount == 0,
            "Clear credentials and wait at verified calendar");
        Press(window.Create);
        Check(!window.Create.IsEnabled && window.Change.IsEnabled && server.PutCount == 1, "Disable creation");
        Press(window.Change);
        Check(!window.Change.IsEnabled && window.Inspect.IsEnabled && server.PutCount == 2, "Disable editing");
        Press(window.Inspect);
        Check(window.Notice.Text.Contains("测试地点") && server.PutCount == 2, "Inspect only");
        window.Close();
    }

    private static async Task CheckCloud(string folder)
    {
        var server = new FakeServer();
        using var file = new Receipt<EventRecord>(folder, "cloud");
        using var live = new CalendarCheck(file, "fixture", "fictional", false, server);
        var bound = await live.PrepareAsync(default);
        Check(server.PutCount == 0, "Discovery does not create a resource");
        var created = await live.CreateAsync(default);
        Check(created.Record.Operation == bound.Operation && created.Record.Stage == EventStage.Created &&
            server.PutCount == 1, "Conditional create and read-back from the bound calendar");
        Check(server.Stored!.Contains("TRANSP:TRANSPARENT") && !server.Stored.Contains("ATTENDEE") &&
            !server.Stored.Contains("VALARM"), "No invitation or alarm");
        using var restart = new CalendarCheck(file, "fixture", "fictional", false, server);
        await restart.PrepareAsync(default);
        try { await restart.CreateAsync(default); throw new Exception("Unexpected second event"); }
        catch (GuardFailure) { passed++; }
        Check(server.PutCount == 1, "A second process cannot issue the same creation");
        var start = bound.Start.ToUniversalTime();
        var moved = start.AddMinutes(15);
        server.Stored = server.Stored.Replace(WindowsCalendar.ICloud.SimpleEvent.Utc(start.AddMinutes(15)),
            WindowsCalendar.ICloud.SimpleEvent.Utc(moved.AddMinutes(15))).Replace(
            WindowsCalendar.ICloud.SimpleEvent.Utc(start), WindowsCalendar.ICloud.SimpleEvent.Utc(moved))
            .Replace("SUMMARY:", "X-FIXTURE:keep\r\nSUMMARY:");
        server.Tag = "\"moved\"";
        await StopCloud(() => live.AddLocationAsync(created, default));
        var ordinary = server.Stored;
        server.Stored = ordinary.Replace("END:VEVENT", "RRULE:FREQ=DAILY\r\nEND:VEVENT");
        await StopCloud(() => live.InspectAsync(default));
        server.Stored = ordinary.Replace("END:VEVENT", "RDATE:20310101T010000Z\r\nEND:VEVENT");
        await StopCloud(() => live.InspectAsync(default));
        server.Stored = ordinary.Replace("END:VEVENT", "BEGIN:VALARM\r\nACTION:DISPLAY\r\nEND:VALARM\r\nEND:VEVENT");
        try { await live.InspectAsync(default); throw new Exception("Unsafe alarm"); }
        catch (GuardFailure e) { Check(e.Message.Contains("提醒") && !e.Message.Contains(bound.Code), "Redacted alarm cause"); }
        server.Stored = ordinary.Replace("BEGIN:VEVENT", "BEGIN:VTIMEZONE\r\nBEGIN:STANDARD\r\n" +
            "RRULE:FREQ=YEARLY\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\nBEGIN:VEVENT");
        var changed = await live.InspectAsync(default);
        Check(changed.Start == moved && server.PutCount == 1, "Stale version after remote reschedule");
        var updated = await live.AddLocationAsync(changed, default);
        Check(updated.Record.Stage == EventStage.Updated && updated.Start == moved && updated.HasLocation &&
            server.Stored.Contains("X-FIXTURE:keep") && server.Stored.Contains("RRULE:FREQ=YEARLY") &&
            server.PutCount == 2, "Preserve remote time, zone rules and unknown fields");
        await StopCloud(() => live.AddLocationAsync(updated, default));
        server.Stored = server.Stored.Replace("SUMMARY:", "ATTENDEE:fixture\r\nSUMMARY:");
        await StopCloud(() => live.InspectAsync(default));
        server.WorkId = "replacement";
        await StopCloud(() => live.PrepareAsync(default));
        Check(server.PutCount == 2, "No replacement or repeated update");

        var lost = new FakeServer { LoseResponse = true };
        using var second = new Receipt<EventRecord>(folder, "cloud-loss");
        using var missing = new CalendarCheck(second, "fixture", "fictional", false, lost);
        await missing.PrepareAsync(default);
        try { await missing.CreateAsync(default); throw new Exception("Expected lost response"); }
        catch (OperationCanceledException) { passed++; }
        await StopCloud(() => missing.CreateAsync(default));
        var saved = await missing.InspectAsync(default);
        Check(saved.Record.Stage == EventStage.Created && lost.PutCount == 1, "Reconcile by resource and UID");
        lost.Conflict = true;
        await StopCloud(() => missing.AddLocationAsync(saved, default));
        Check(!lost.Stored!.Contains("LOCATION") && lost.PutCount == 2, "Preserve conflicting copy");
    }

    private static async Task StopCloud(Func<Task> run)
    {
        try { await run(); }
        catch (GuardFailure) { passed++; return; }
        throw new Exception("Unsafe calendar operation");
    }

    private static void CheckTasks(string folder)
    {
        var mailbox = new FixtureMailbox();
        using var file = new Receipt<TaskRecord>(folder, "task");
        var check = new TaskCheck(file, mailbox);
        var code = check.Run("prepare").Code;
        Refuse(() => check.Run("create", "invalid"), "Unconfirmed run");
        Check(mailbox.Saves == 0, "Prepare is read-only");
        check.Run("create", code);
        var original = mailbox.Item!.Id;
        Refuse(() => check.Run("create", code), "Duplicate create");
        foreach (var step in new[] { "rename", "complete", "reopen", "inspect" })
            check.Run(step, code);
        Check(mailbox.Item.Id == original && !mailbox.Item.Complete && mailbox.Saves == 4,
            "One creation, rename, completion and reopening of the original");
        mailbox.Target = "replacement";
        Refuse(() => check.Run("inspect", code), "Folder changed");
        using var second = new Receipt<TaskRecord>(folder, "timeout");
        var uncertain = new FixtureMailbox { LoseReply = true };
        var retry = new TaskCheck(second, uncertain);
        var other = retry.Run("prepare").Code;
        try { retry.Run("create", other); throw new Exception("Expected response loss"); }
        catch (TimeoutException) { passed++; }
        Refuse(() => retry.Run("create", other), "Retry after unknown creation");
        Check(uncertain.Saves == 1 && second.Read()!.InFlight == TaskStage.Created, "Persist uncertain write");
        using var third = new Receipt<TaskRecord>(folder, "conflict");
        var remote = new FixtureMailbox();
        var external = new TaskCheck(third, remote);
        var last = external.Run("prepare").Code;
        external.Run("create", last);
        remote.Item = remote.Item! with { Complete = true };
        Refuse(() => external.Run("rename", last), "User change not overwritten");
        Check(remote.Saves == 1 && external.Run("inspect", last) is { Changed: true, Completed: true },
            "Read the change to the same task");
    }
}
