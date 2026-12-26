using WindowsCalendar.Core;
using WindowsCalendar.Storage;

internal static class QueueChecks
{
    internal static int Interrupt()
    {
        var id = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"WindowsCalendar-Interrupt-{id:N}"));
        try
        {
            var boot = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Storage.Tests.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "--interrupt-fixture", id.ToString("N") }
            };
            using var child = System.Diagnostics.Process.Start(boot)!;
            if (!child.WaitForExit(20_000) || child.ExitCode != 73) throw new Exception("Child failed");
            using var db = new WorkspaceStore(Path.Combine(folder.FullName, "child.sqlite"));
            var queue = new ChangeQueue(db);
            if (queue.Find(id)?.State != DispatchState.NeedsReview || queue.Items.Count != 1 ||
                queue.BeginNext("fixture", DateTimeOffset.UtcNow.AddDays(1)) != null)
                throw new Exception("Replayed a write after process exit");
            return 1;
        }
        finally { folder.Delete(true); }
    }

    internal static int Run(string path, string marker)
    {
        int passed = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new Exception(name);
            passed++;
        }
        void Reject(Action op, string reason)
        {
            try { op(); }
            catch (ChangeRejected error) when (error.Code == reason) { passed++; return; }
            throw new Exception("Expected " + reason);
        }

        var start = new DateTimeOffset(2031, 3, 9, 0, 0, 0, TimeSpan.Zero);
        var task = new ItemData("list_fixture", marker, DueDate: new DateOnly(2031, 3, 9));
        var create = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, task);
        Guid operation;
        using (var store = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(store);
            queue.SaveDraft(create);
            Check(queue.Drafts.Single() == create && queue.Items.Count == 0, "Draft never enters pending work");
        }
        using (var store = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(store);
            var queued = queue.Submit(queue.Drafts.Single(), start);
            operation = queued.Id;
            Check(queued.State == DispatchState.Queued && queue.Items.Single().Value.Data == task &&
                queue.Drafts.Count == 0, "Submit draft, entry and operation in one transaction");
            Check(queue.Submit(create, start).Id == operation && queue.Items.Count == 1, "Same request, same result");
            Reject(() => queue.Submit(create with { Data = task with { Title = "other" } }, start),
                "IDEMPOTENCY_MISMATCH");
            Reject(() => queue.Submit(create with { RequestId = Guid.NewGuid() }, start), "CONFLICT");
            Reject(() => queue.Submit(new(Guid.NewGuid(), create.ItemId, 1, task with { SourceId = "other" }), start),
                "TARGET_REQUIRED");
        }
        using (var store = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(store);
            Check(queue.Submit(create, start).Id == operation && queue.Items.Single().Revision == 1,
                "Idempotency and item version survive restart");
            Check(queue.BeginNext(task.SourceId, start, paused: true) == null, "Pause blocks delivery");
            var claim = queue.BeginNext(task.SourceId, start)!;
            Check(claim.Id == operation && claim.State == DispatchState.Sending && claim.Attempts == 1,
                "Claim before calling a provider");
            queue.Submit(new(Guid.NewGuid(), create.ItemId, 1, task with { Completed = true }), start);
            Check(queue.BeginNext(task.SourceId, start) == null, "Serialize mutations of the same item");
        }
        using (var store = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(store);
            Check(queue.Find(create.RequestId)?.State == DispatchState.NeedsReview &&
                queue.BeginNext(task.SourceId, start) == null, "Never replay an unanswered write on restart");
            var first = queue.Find(create.RequestId)!;
            Reject(() => queue.Complete(first, Delivery.NotSent, start), "NEEDS_REVIEW");
            var separate = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, task with { SourceId = "another" });
            queue.Submit(separate, start);
            var independent = queue.BeginNext("another", start)!;
            Check(independent.Change == separate, "Other source works during reconciliation");
            queue.Complete(independent, Delivery.NotSent, start);
            Check(queue.BeginNext("another", start.AddSeconds(4)) == null, "Backoff delay");
            var retry = queue.BeginNext("another", start.AddSeconds(6))!;
            Check(retry.Attempts == 2 && retry.Id == independent.Id, "Retry uses the same identity");
            Reject(() => queue.Complete(independent, Delivery.Verified, start), "CONFLICT");
            queue.Complete(retry, Delivery.Verified, start);
            queue.Complete(first, Delivery.Verified, start);
            var follow = queue.BeginNext(task.SourceId, start)!;
            Check(follow.Change.Data.Completed && queue.Item(create.ItemId)?.Revision == 2,
                "A later edit survives confirmation of the original");
            queue.Complete(follow, Delivery.Uncertain, start);
            Check(queue.BeginNext(task.SourceId, start.AddDays(1)) == null, "Timeout cannot be retried");
            var deletion = new ItemChange(Guid.NewGuid(), separate.ItemId, 1, separate.Data, Delete: true);
            queue.Submit(deletion, start);
            Check(queue.Item(separate.ItemId)!.Value.Deleted &&
                queue.BeginNext("another", start.AddSeconds(9)) == null, "Undo time is reserved");
        }
        using (var store = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(store);
            var deletion = queue.Outstanding.Single(o => o.Change.Delete);
            queue.UndoDelete(deletion.Change.RequestId, start.AddSeconds(9));
            var restored = queue.Item(deletion.Change.ItemId)!;
            Check(!restored.Value.Deleted && restored.Revision == 3 &&
                queue.Find(deletion.Change.RequestId)?.State == DispatchState.Cancelled,
                "Undo after restart restores a newer version");
            var final = deletion.Change with { RequestId = Guid.NewGuid(), ExpectedRevision = restored.Revision };
            queue.Submit(final, start);
            Reject(() => queue.UndoDelete(final.RequestId, start.AddSeconds(10)), "CONFLICT");
            var dispatched = queue.BeginNext("another", start.AddSeconds(10))!;
            Check(dispatched.Change == final, "Only the confirmed deletion can leave the queue");
            var scratch = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, task with { SourceId = "scratch" });
            queue.Submit(scratch, start);
            queue.Submit(scratch with { RequestId = Guid.NewGuid(), ExpectedRevision = 1, Delete = true }, start);
            Check(queue.BeginNext("scratch", start) == null, "Don't send a pending create during delete undo");
            Check(queue.BeginNext("scratch", start.AddSeconds(15)) == null &&
                !queue.Outstanding.Any(o => o.Change.ItemId == scratch.ItemId), "Cancel unsent create and delete locally");
            var demo = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, task with { SourceId = "demo" });
            queue.Submit(demo, start, localOnly: true);
            Check(queue.BeginNext("demo", start) == null, "Local changes are never submitted to a provider");
            Reject(() => queue.Submit(demo with { RequestId = Guid.NewGuid(), ItemId = Guid.NewGuid(),
                Data = task with { When = new(start, start.AddHours(1), "UTC") } }, start), "INVALID_INPUT");
        }
        return passed;
    }
}
