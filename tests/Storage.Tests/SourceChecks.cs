using WindowsCalendar.Core;
using WindowsCalendar.Storage;

internal static class SourceChecks
{
    internal static int Run(string path, string marker)
    {
        int passed = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new Exception(message);
            passed++;
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (ChangeRejected) { passed++; return; }
            throw new Exception("Accepted an invalid snapshot");
        }
        DateTimeOffset now = new(2031, 4, 7, 0, 0, 0, TimeSpan.Zero);
        SourceBinding target;
        RemoteItem first;
        Guid item;
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            target = queue.Bind(SourceKind.Outlook, marker, "Tasks");
            Check(target.Id != marker && !queue.IsCurrent(target), "Selection alone does not arm dispatch");
            var other = queue.Bind(SourceKind.Outlook, "different", "Tasks");
            Check(target.Id != other.Id, "Same display name cannot take over an identity");
            first = new RemoteItem("task", "stamp1", new(target.Id, marker), true);
            queue.Refresh(target, marker, [first, first with { Id = "other" }], now);
            Check(queue.IsCurrent(target) && queue.Items.Count == 2 && queue.Outstanding.Count == 0,
                "Same title with different keys and no echo");
            item = queue.Items.Single(r => r.Value.Link!.Base.Id == first.Id).Id;
            queue.Refresh(target, marker, [first, first with { Id = "other" }], now.AddMinutes(1));
            Check(queue.Item(item)!.Revision == 1, "Unchanged scan keeps version stable");
            Reject(() => queue.Refresh(target, marker, [first, first], now));
            Check(!queue.IsCurrent(target) && queue.Items.All(r => r.Revision == 1),
                "Reject duplicate IDs without dropping the last complete snapshot");
            Reject(() => queue.Refresh(target, "different", [first], now));
            Reject(() => queue.Refresh(other, "different", [first], now));
            Reject(() => queue.Refresh(target, marker, [], now, complete: false));
            Check(queue.Items.Count == 2 && !queue.IsCurrent(target), "Partial or offline scans cannot erase state");
        }
        using (var db = new WorkspaceStore(path))
        {
            var queue = new ChangeQueue(db);
            var again = queue.Bind(SourceKind.Outlook, marker, "Renamed");
            Check(again.Id == target.Id && !queue.IsCurrent(again), "Restart needs fresh proof of identity");
            var updated = first with { Version = "stamp2", Data = first.Data with { Completed = true } };
            queue.Refresh(again, marker, [updated], now);
            var updatedRow = queue.Item(item)!;
            Check(updatedRow is { Revision: 2, Value.Data.Completed: true }, "External completion updates the same item");
            Check(queue.Items.Single(r => r.Id != item).Value is { Deleted: false, Link.Missing: true },
                "A missing item is not proof of deletion");
            var edit = new ItemChange(Guid.NewGuid(), item, 2, updated.Data with { Title = "mine" },
                Baseline: updated.Data);
            queue.Submit(edit, now);
            var changed = updated with { Version = "stamp3", Data = updated.Data with { Notes = "phone" } };
            queue.Refresh(again, marker, [changed, first with { Id = "other" }], now);
            var local = queue.Item(item)!.Value;
            Check(local.Data.Title == "mine" && local.Link!.Base == updated && local.Link.Observed == changed,
                "Do not overwrite pending work or its baseline on refresh");
            Check(queue.Items.Count == 2 && queue.Items.All(r => !r.Value.Link!.Missing), "Matching return reuses local key");
            queue.Suspend(again);
            Check(queue.BeginNext(again.Id, now) == null, "Invalidated source blocks dispatch");
            queue.Refresh(again, marker, [changed], now);
            Check(queue.BeginNext(again.Id, now)?.Change == edit, "Only dispatch after revalidation");
        }
        return passed;
    }
}
