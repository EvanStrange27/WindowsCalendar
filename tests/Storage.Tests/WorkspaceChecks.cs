using WindowsCalendar.Core;
using WindowsCalendar.Storage;

internal static class WorkspaceChecks
{
    internal static int Run(string path, string marker)
    {
        int passed = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new Exception(label);
            passed++;
        }
        var today = new DateOnly(2031, 10, 1);
        var clock = new DateTimeOffset(2031, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var book = new CalendarBook(true, today);
        var addition = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 0, new("list_demo", marker));
        Guid delete;
        using (var db = new WorkspaceStore(path))
        {
            var workspace = new DemoWorkspace(book, db);
            Check(book.Events.Count == 6 && book.Tasks.Count == 4, "Seed local samples once");
            workspace.Apply(addition, clock);
            var task = book.Tasks.Single(t => t.Title == marker);
            Check(task.Revision == 1 && workspace.Edit(task.Id).ItemId == addition.ItemId, "Create task in the same view");
            workspace.Toggle(task, clock);
            Check(book.Tasks.Single(t => t.Id == task.Id) is { Revision: 2, Completed: true }, "Completion updates read version");
            var edit = workspace.Edit(book.Events[0].Id);
            workspace.Queue.SaveDraft(edit with { Data = edit.Data with { Title = "still typing" } });
            workspace.Apply(edit with { Data = edit.Data with { Location = marker } }, clock);
            Check(workspace.Queue.Drafts.Count == 0, "Commit latest keystrokes and retire the previous autosave");
            var unrelated = workspace.Edit(book.Tasks.First(t => t.Title != marker).Id);
            workspace.Queue.SaveDraft(unrelated);
            workspace.Toggle(book.Tasks.Single(t => t.Id == unrelated.ItemId.ToString("N")), clock);
            Check(workspace.Queue.Drafts.SequenceEqual([unrelated]), "A panel action cannot discard an editor draft");
            workspace.Queue.DiscardDraft(unrelated.ItemId);
            Check(book.Events.Single(e => e.Location == marker).Revision == 2, "Edit original event");
            delete = workspace.Delete(task.Id, clock).Change.RequestId;
            Check(!book.Tasks.Any(t => t.Title == marker), "Hide pending deletion");
        }
        using (var db = new WorkspaceStore(path))
        {
            var next = new CalendarBook(true, today);
            var workspace = new DemoWorkspace(next, db);
            workspace.Undo(delete, clock.AddSeconds(3));
            Check(next.Tasks.Single(t => t.Title == marker) is { Completed: true, Revision: 4 } &&
                next.Events.Count == 6 && next.Events.Count(e => e.Location == marker) == 1,
                "Retain identity and restore deletion after restart");
            Check(workspace.Queue.Outstanding.Count == 0, "Editing demo must not target real providers");
            var task = next.Tasks.Single(t => t.Title == marker);
            var before = workspace.Edit(task.Id);
            var draft = before with { Data = before.Data with { Title = "kept" } };
            workspace.Queue.SaveDraft(draft);
            workspace.Toggle(task, clock);
            try { _ = new DemoWorkspace(new CalendarBook(false, today), db); throw new Exception("Account exposed"); }
            catch (InvalidOperationException) { passed++; }
        }
        using (var db = new WorkspaceStore(path))
        {
            var model = new DemoWorkspace(book, db);
            var draft = model.Queue.Drafts.Single();
            var review = model.Review(draft)!;
            Check(review.Comparison.Baseline.Title == marker && !review.Comparison.HasConflict,
                "Protect the baseline across restarts");
            var merged = model.Resolve(review);
            Check(merged.ExpectedRevision == 5 && merged.Data is { Title: "kept", Completed: false },
                "Merge panel completion into editor title");
            model.Apply(merged, clock);
            Check(model.Queue.Drafts.Count == 0 && book.Tasks.Single(t => t.Title == "kept").Revision == 6,
                "Discard only the submitted draft after rebase");
            try { model.Resolve(review); throw new Exception("Accepted a stale review"); }
            catch (ChangeRejected error) when (error.Code == "CONFLICT") { passed++; }
            string id = draft.ItemId.ToString("N");
            var original = model.Edit(id);
            var mine = original with { Data = original.Data with { Title = "mine" } };
            model.Queue.SaveDraft(mine);
            model.Apply(model.Edit(id) with { Data = original.Data with { Title = "theirs", Notes = "remote" } }, clock);
            var conflict = model.Review(mine)!;
            Check(conflict.Comparison.HasConflict && model.Queue.Drafts.Count == 1, "Hold conflicting draft");
            Check(model.Resolve(conflict, ConflictChoice.Local).Data is { Title: "mine", Notes: "remote" },
                "Do not replace unrelated fields");
            model.Delete(id, clock);
            var removal = model.Review(mine)!;
            try { model.Resolve(removal, ConflictChoice.Local); throw new Exception("Resurrected a deletion"); }
            catch (ChangeRejected error) when (error.Code == "CONFLICT") { passed++; }
            var copy = model.CopyDeletedDraft(removal);
            Check(copy.ItemId != mine.ItemId && copy.RequestId != mine.RequestId && copy.ExpectedRevision == 0 &&
                model.Queue.Drafts.Single() == copy && model.Queue.Item(mine.ItemId)!.Value.Deleted,
                "Explicitly move draft to a new identity after deletion");
            Check(book.Tasks.All(t => t.Title != "mine"), "A copied draft is still private");
        }
        return passed;
    }
}
