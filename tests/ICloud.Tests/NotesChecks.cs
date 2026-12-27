using WindowsCalendar.ICloud.Reminders;

internal static class NotesChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string Key() => Guid.NewGuid().ToString("N");
        var account = Key();
        var folder = new CloudFolder(Key(), "Samples", null, false);
        var note = new CloudNote(Key(), folder.Id, "Example", "Sample", DateTimeOffset.UnixEpoch, false, false);
        CloudNotesResult Batch(CloudNote? selected = null) => new()
        {
            Account = account, Handle = "opaque",
            Folders = selected == null ? [folder] : [], Rows = selected == null ? [note] : [], Selected = selected
        };
        bool Rejected(Action run, string code = "input")
        {
            try { run(); return false; }
            catch (ReminderException ex) { return ex.Code == code; }
        }
        var catalog = new NotesQuery("browse");
        catalog.Validate();
        Batch().Validate(account, catalog);
        var open = new NotesQuery("open", "opaque", note.Id);
        open.Validate();
        var detail = note with { Body = "First", Version = Key(), Editable = true };
        Batch(detail).Validate(account, open);
        check(Rejected(() => Batch().Validate(Key(), catalog), "incomplete"), "Do not mix note accounts");
        check(Rejected(() => Batch(detail).Validate(account, catalog), "incomplete"), "No note bodies in metadata responses");
        check(Rejected(() => Batch(detail with { Locked = true }).Validate(account, open), "incomplete"),
            "Reject plaintext in a locked note response");
        var edit = new NotesQuery("update", "opaque", note.Id, detail.Version, Title: note.Title, Body: "Next");
        edit.Validate();
        Batch(detail with { Body = "Next", Version = Key() }).Validate(account, edit);
        check(Rejected(() => (edit with { Version = null }).Validate()), "Require update version");
        check(Rejected(() => (edit with { Action = "delete" }).Validate()), "Permanent cloud deletion is unavailable");
        check(Rejected(() => (edit with { Body = "bad\0" }).Validate()), "Reject malformed note content");
        check(Rejected(() => Batch(detail with { Body = "Next" }).Validate(account, edit), "uncertain"),
            "No acknowledgment of an unchanged revision");
        check(Rejected(() => Batch(detail with { Version = Key() }).Validate(account, edit), "uncertain"),
            "No acknowledgment when the body differs");
        var create = new NotesQuery("create", "opaque", Folder: folder.Id, Title: note.Title, Body: "First");
        create.Validate();
        Batch(detail).Validate(account, create);
        check(Rejected(() => Batch(detail with { Folder = Key() }).Validate(account, create), "uncertain"),
            "Read-back must match target folder");
        check(Rejected(() => (open with { Body = "write" }).Validate()) &&
            Rejected(() => (new NotesQuery("trash", "opaque", note.Id)).Validate()), "Strict read and trash request shapes");
        check(!edit.ToString().Contains("Next") && !detail.ToString().Contains("First"), "Never expose note text in diagnostics");
    }
}
