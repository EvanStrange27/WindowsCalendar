using System.Diagnostics;
using WindowsCalendar.Core;
using WindowsCalendar.Storage;
using WindowsCalendar.Updater;

internal static class ActivationChecks
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static string Folder(Guid id) => Path.Combine(Path.GetTempPath(), $"WindowsCalendar-Trial-{id:N}");

    private static ActivationSlot Create(DirectoryInfo root, int minor)
    {
        var slot = new ActivationSlot(Guid.NewGuid(), new Version(0, minor, 0), new string('f', 40));
        Directory.CreateDirectory(slot.Program(root));
        foreach (string file in new[] { "WindowsCalendar.exe", "wcal.exe" })
            File.WriteAllText(Path.Combine(slot.Program(root), file), "inert test fixture");
        return slot;
    }

    private static void Prepare(DirectoryInfo root, ActivationSlot from, ActivationSlot to)
    {
        Directory.CreateDirectory(to.Data(root));
        File.Copy(from.Database(root) + ".lastgood", to.Database(root));
    }

    internal static async Task Interrupt(Guid id)
    {
        var root = new DirectoryInfo(Folder(id));
        using var journal = ActivationJournal.Open(root);
        var next = Create(root, 5);
        Prepare(root, journal.Active, next);
        await journal.TrialAsync(next, _ =>
        {
            Environment.Exit(73);
            return Task.FromResult(false);
        }, Budget);
    }

    internal static async Task ProveStage(DirectoryInfo root, ActivationSlot staged, Action<bool, string> check)
    {
        var old = Create(root, 0);
        Directory.CreateDirectory(old.Data(root));
        using (var db = new WorkspaceStore(old.Database(root))) db.CreateRecoveryPoint();
        Prepare(root, old, staged);
        using (var journal = ActivationJournal.Initialize(root, old))
        {
            bool success = await journal.TrialAsync(staged, _ =>
            {
                using var db = new WorkspaceStore(staged.Database(root));
                var queue = new ChangeQueue(db);
                return Task.FromResult(queue.Items.Count == 0 && journal.Active == staged);
            }, Budget);
            check(success && journal.Active == staged, "Staged application and private snapshot selected together");
        }
        using var reopened = ActivationJournal.Open(root);
        check(reopened.Active == staged && File.Exists(old.Database(root)), "Committed stage persisted alongside previous data");
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var id = Guid.NewGuid();
        var root = Directory.CreateDirectory(Folder(id));
        try
        {
            var old = Create(root, 1);
            var draft = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, new("list", "Unsaved test"));
            var request = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, new("list", "Unknown test"));
            Directory.CreateDirectory(old.Data(root));
            using (var db = new WorkspaceStore(old.Database(root)))
            {
                var queue = new ChangeQueue(db);
                queue.SaveDraft(draft);
                queue.Submit(request, Now);
                check(queue.BeginNext("list", Now) != null, "A write was in flight");
                db.CreateRecoveryPoint();
            }
            var candidate = Create(root, 2);
            using (var journal = ActivationJournal.Initialize(root, old))
            {
                check(journal.Active == old, "Initial slot");
                try { using var other = ActivationJournal.Open(root); throw new Exception("Allowed concurrent upgrade"); }
                catch (IOException) { check(true, "Exclusive writer"); }
                async Task Reject(ActivationSlot next, string label)
                {
                    try { await journal.TrialAsync(next, _ => Task.FromResult(true), Budget); }
                    catch (InvalidDataException) { check(journal.Active == old, label); return; }
                    throw new Exception(label);
                }
                await Reject(candidate, "Missing data");
                Prepare(root, old, candidate);
                await Reject(old, "Same slot");
                await Reject(candidate with { Version = old.Version }, "No downgrade or duplicate");
                await Reject(candidate with { Commit = "../" }, "Invalid metadata");
                await Reject(candidate with { Id = old.Id }, "No data reuse");
                if (OperatingSystem.IsWindows())
                {
                    using var held = File.OpenRead(Path.Combine(root.FullName, "activation.json"));
                    try
                    {
                        await journal.TrialAsync(candidate, _ => throw new Exception("Ran a blocked trial"), Budget);
                        throw new Exception("Replaced an occupied pointer");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        check(journal.Active == old && journal.BlockedThrough == null,
                            "Occupied pointer leaves original pair intact");
                    }
                }
                try
                {
                    await journal.TrialAsync(candidate, _ =>
                    {
                        using var db = new WorkspaceStore(candidate.Database(root));
                        var queue = new ChangeQueue(db);
                        check(queue.Drafts.Single() == draft && queue.Find(request.RequestId)?.State == DispatchState.NeedsReview,
                            "Trial sees consistent protected snapshot");
                        queue.SaveDraft(draft with { Data = new("list", "Migrated copy") });
                        throw new FormatException("Simulated migration failure");
                    }, Budget);
                    throw new Exception("Swallowed migration failure");
                }
                catch (FormatException) { check(journal.Active == old, "Rollback after migration failure"); }
                await Reject(candidate, "No repeated failure");
                var bad = Create(root, 3);
                Prepare(root, old, bad);
                check(!await journal.TrialAsync(bad, _ => Task.FromResult(false), Budget) && journal.Active == old,
                    "Health rejection rolls back");
                var slow = Create(root, 4);
                Prepare(root, old, slow);
                var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    await journal.TrialAsync(slow, _ => late.Task, TimeSpan.FromMilliseconds(80));
                    throw new Exception("Ignored deadline");
                }
                catch (TimeoutException) { check(journal.Active == old, "Unresponsive health check"); }
                late.SetResult(true);
                var cancelled = Create(root, 4) with { Version = new Version(0, 4, 1) };
                Prepare(root, old, cancelled);
                using var stop = new CancellationTokenSource();
                try
                {
                    await journal.TrialAsync(cancelled, _ =>
                    {
                        stop.Cancel();
                        return Task.FromResult(true);
                    }, Budget, stop.Token);
                    throw new Exception("Committed after cancellation");
                }
                catch (OperationCanceledException) { check(journal.Active == old, "Cancelled trial rolls back"); }
                var lost = Create(root, 4) with { Version = new Version(0, 4, 2) };
                Prepare(root, old, lost);
                try
                {
                    await journal.TrialAsync(lost, _ =>
                    {
                        File.Delete(lost.Database(root));
                        return Task.FromResult(true);
                    }, Budget);
                    throw new Exception("Committed despite missing data");
                }
                catch (InvalidDataException) { check(journal.Active == old, "Recheck the new database before commit"); }
            }
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Updater.Tests.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--stop-in-trial", id.ToString("N") }
            };
            using (var child = Process.Start(info)!)
                check(child.WaitForExit(20_000) && child.ExitCode == 73, "Interrupted during trial");
            using (var journal = ActivationJournal.Open(root))
            {
                check(journal.Active == old && journal.BlockedThrough == new Version(0, 5, 0), "Crash rollback on next open");
                using (var db = new WorkspaceStore(journal.Active.Database(root)))
                {
                    var queue = new ChangeQueue(db);
                    check(queue.Drafts.Single() == draft, "Original draft unchanged");
                    check(queue.Find(request.RequestId)?.State == DispatchState.NeedsReview &&
                        queue.BeginNext("list", Now.AddDays(1)) == null, "No automatic replay");
                    db.CreateRecoveryPoint();
                }
                var healthy = Create(root, 6);
                Prepare(root, old, healthy);
                check(await journal.TrialAsync(healthy, _ => Task.FromResult(true), Budget) &&
                    journal.Active == healthy && journal.BlockedThrough == null, "Commit only after health check");
            }
            using (var journal = ActivationJournal.Open(root))
            {
                check(journal.Active.Version == new Version(0, 6, 0), "Committed version survives restart");
                using var db = new WorkspaceStore(journal.Active.Database(root));
                var queue = new ChangeQueue(db);
                check(queue.Drafts.Single() == draft && queue.BeginNext("list", Now.AddDays(2)) == null,
                    "Healthy upgrade retains data and never repeats uncertain work");
            }
            check(File.Exists(old.Database(root)) && File.Exists(candidate.Database(root)), "Both generations retained");
            var file = Path.Combine(root.FullName, "activation.json");
            check(!File.ReadAllText(file).Contains(draft.Data.Title), "Pointer excludes draft content");
            File.WriteAllText(file, """{"Format":2,"Active":null}""");
            ManifestChecks.ExpectRejected(() => ActivationJournal.Open(root).Dispose(), check, "Bad journal fails closed");
        }
        finally { root.Delete(true); }
    }
}
