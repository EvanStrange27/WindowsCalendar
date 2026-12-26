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
            try { _ = new DemoWorkspace(new CalendarBook(false, today), db); throw new Exception("Account exposed"); }
            catch (InvalidOperationException) { passed++; }
        }
        return passed;
    }
}
