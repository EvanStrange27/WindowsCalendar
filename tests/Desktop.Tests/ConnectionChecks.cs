using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
            picker.Closed += (_, _) => account.StopSharing(SourceKind.ICloud);
            return picker;
        }
        OutlookWindow Outlook(SavedConnections store)
        {
            var picker = new OutlookWindow(reader, account.ReadOutlook, account.DetachOutlook, store,
                TimeSpan.FromMilliseconds(15));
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
        sessions.SetActive(false);
        check(sessions.Cloud == null && sessions.Outlook == null && !account.CanOpenCalendars &&
            !account.CanOpenTasks && account.Access.Granted.Count == 0 && !account.Access.Locations,
            "Pause closes both hidden windows and suspends sharing");
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenCalendars && account.CanOpenTasks);
        check(account.Access.Granted.Count == 2 && account.Access.CanWrite(source.Id) && account.Access.Locations &&
            !account.Access.Notes, "Verified reconnection restores the saved permissions after a pause");
        sessions.SetActive(false);
        calendar.Duplicate = true;
        sessions.SetActive(true);
        PumpUntil(() => account.CanOpenCalendars && account.CanOpenTasks);
        check(account.Access.Granted.Single().Kind == SourceKind.Outlook && !account.Access.HasWrite,
            "A new duplicate in the calendar catalog blocks sharing even if it is hidden");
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

    private static void PumpUntil(Func<bool> ready)
    {
        var stop = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < stop)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!ready()) throw new TimeoutException("Restoring synthetic connections");
    }
}
