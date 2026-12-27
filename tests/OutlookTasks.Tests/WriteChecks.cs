using System.Runtime.InteropServices;
using WindowsCalendar.Core;
using WindowsCalendar.OutlookTasks;

internal static class WriteChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var server = new TaskServer();
        using var reader = new OutlookTaskReader(server.Connect);
        var folder = server.Selection;
        var source = new SourceBinding(Guid.NewGuid().ToString("N"), SourceKind.Outlook, folder.Identity, "Tasks");
        var data = new ItemData(source.Id, "sample", Priority: TaskPriority.Normal);
        DeliveryAttempt Attempt(ItemData value, RemoteItem? previous = null, bool delete = false)
        {
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), previous == null ? 0 : 1,
                value, delete, previous?.Data);
            return new(source, new Operation(Guid.NewGuid(), change, DispatchState.Sending, DateTimeOffset.UtcNow, 1),
                previous);
        }
        Task<DeliveryReceipt> Write(DeliveryAttempt attempt) => reader.SaveAsync(folder, attempt);
        var tests = new TaskServer();
        using (var isolated = new OutlookTaskReader(tests.Connect))
        {
            var day = new DateOnly(2031, 1, 4);
            var alarm = new DateTimeOffset(2031, 1, 3, 8, 45, 17, TimeSpan.FromHours(8));
            var timed = data with { DueDate = day, RemindAt = alarm, Priority = TaskPriority.High };
            Task<DeliveryReceipt> Save(ItemData value, RemoteItem? item = null) =>
                isolated.SaveAsync(tests.Selection, Attempt(value, item));
            var added = await Save(timed);
            check(added is { Result: Delivery.Verified, Item.Data.Priority: TaskPriority.High } &&
                tests.Item!.Alarm == alarm.LocalDateTime && tests.Item.Importance == 2 &&
                tests.Item.DueDate == new DateTime(2031, 1, 4), "Separate due, alarm and importance");
            tests.Item!.MyDay = new DateTime(2031, 1, 2);
            var entry = (await isolated.ReadForSyncAsync(tests.Selection)).ForSync(source).Single();
            timed = timed with { MyDay = new(2031, 1, 2) };
            check(entry.CreatedAt == new DateTime(2030, 12, 31) && entry.Data.MyDay == new DateOnly(2031, 1, 2) && entry.Data == timed && tests.Item.BodyReads == 0,
                "My Day is not a due date, priority or reminder");
            check(await isolated.ReadTaskNotesAsync(tests.Selection, entry, default) == "Fixture task notes" &&
                tests.Item.BodyReads == 1, "Read notes only for one matching task");
            var done = await Save(timed with { Completed = true, Title = "finished" }, entry);
            check(done.Item?.Data.MyDay == entry.Data.MyDay && done.Item?.Data.RemindAt == alarm &&
                tests.Item.BodyReads == 1 && tests.Item.Importance == 2, "Completion preserves schedule, notes and My Day");
            var restored = await Save(timed with { DueDate = null, Priority = TaskPriority.Low }, done.Item);
            check(restored.Item?.Data.DueDate == null && tests.Item.DueDate.Year == 4501 &&
                tests.Item.ReminderSet && !tests.Item.Complete && tests.Item.Importance == 0,
                "Clear only due date, reopen and set low priority");
            var joined = await Save(restored.Item!.Data with { MyDay = DateOnly.FromDateTime(DateTime.Today) }, restored.Item);
            check(joined.Result == Delivery.Verified && tests.Item.MyDay == DateTime.Today &&
                tests.Item.ReminderSet, "Set the nominal day and preserve reminder");
            var left = await Save(joined.Item!.Data with { MyDay = null }, joined.Item);
            check(left.Result == Delivery.Verified && tests.Item.MyDay == null && tests.Item.ReminderSet,
                "Remove only CommittedDay");
            var back = await Save(joined.Item.Data, left.Item);
            var withDay = data with { MyDay = joined.Item.Data.MyDay };
            var reset = await Save(withDay, back.Item);
            check(reset.Result == Delivery.Verified && !tests.Item.ReminderSet && tests.Item.MyDay != null,
                "Disabling an alarm ignores stale ReminderTime and keeps My Day");
            check((await Save(data with { RemindAt = alarm.AddTicks(1) }, reset.Item)).Result == Delivery.Conflict,
                "No silent sub-second truncation");
            var second = new TaskServer("second", "Other");
            tests.Siblings = [second];
            var dest = new SourceBinding("second", SourceKind.Outlook, second.Selection.Identity, second.Folder.Name);
            var move = Attempt(withDay, reset.Item);
            move = move with { Destination = dest, Operation = move.Operation with
                { Change = move.Operation.Change with { MoveTo = dest.Id, StrictVersion = true } } };
            check((await isolated.SaveAsync(tests.Selection, move)).Result == Delivery.Conflict && tests.Item != null,
                "Cannot move without the selected destination");
            var moved = await isolated.SaveAsync(tests.Selection, move, destination: second.Selection);
            check(moved.Result == Delivery.Verified && moved.Item?.Data.SourceId == dest.Id &&
                tests.Item == null && second.Item?.MyDay != null, "Move keeps original fields and verifies the destination");
        }
        var create = Attempt(data);
        check((await Write(create with { Target = source with { Identity = "other" } })).Result == Delivery.Conflict,
            "Pin source before asking for COM");
        check((await Write(Attempt(data with { Notes = "unverified" }))).Result == Delivery.Conflict &&
            (await Write(Attempt(data with { Completed = true }))).Result == Delivery.Conflict &&
            (await Write(Attempt(data with { DueDate = new(4501, 1, 1) }))).Result == Delivery.Conflict &&
            server.Added == 0, "No unsupported fields or pre-completed creations");
        server.Mode = 400;
        check((await Write(create)).Result == Delivery.NotSent && server.Added == 0, "Never write offline");
        server.Mode = 700;
        var saved = await Write(create);
        check(saved is { Result: Delivery.Verified, Item.Id: "fixture-entry" } && saved.Item.Data == data &&
            server.Added == 1 && server.Saves == 1 && server.Sta, "STA create and physical read-back");
        var first = saved.Item!;
        var rename = Attempt(data with { Title = "desktop" }, first);
        server.Item!.Complete = true;
        var strict = rename with { Operation = rename.Operation with {
            Change = rename.Operation.Change with { StrictVersion = true } } };
        check((await Write(strict)).Result == Delivery.Conflict && server.Saves == 1,
            "Approved previews cannot rebase even a distinct field");
        server.Item.Complete = false;
        server.Item.LastModificationTime = server.Item.LastModificationTime.AddSeconds(1);
        check((await Write(strict)).Result == Delivery.Conflict && server.Saves == 1,
            "A changed remote version invalidates approval");
        server.Item.Complete = true;
        var combined = await Write(rename);
        check(combined.Item?.Data is { Title: "desktop", Completed: true } && server.Saves == 2,
            "Read fresh state and keep independent completion even within the same timestamp");
        var after = combined.Item!;
        var open = await Write(Attempt(after.Data with { Completed = false }, after));
        check(open.Item?.Data.Completed == false && server.Saves == 3 && server.Added == 1,
            "Reopen the matching original");
        var current = open.Item!;
        var update = Attempt(current.Data with { Title = "proposal" }, current);
        server.Item.Subject = "phone";
        var conflict = await Write(update);
        check(conflict is { Result: Delivery.Conflict, Item.Data.Title: "phone" } && server.Saves == 3,
            "Changing the same field blocks the write");
        server.Item.Subject = current.Data.Title;
        server.Item.IsRecurring = true;
        check((await Write(update)).Result == Delivery.Conflict, "Recurring task");
        server.Item.IsRecurring = false;
        server.Item.ReminderSet = true;
        check((await Write(update)).Result == Delivery.Conflict, "Task with unreadable alarm");
        server.Item.ReminderSet = false;
        server.Item.Parent = new TaskServer.TaskFolder(server, "moved");
        check((await Write(update)).Result == Delivery.Conflict, "Moved task");
        server.Item.Parent = server.Folder;
        server.Item.Recipients = new TaskServer.Collection(new object());
        check((await Write(update)).Result == Delivery.Conflict, "Never send to a recipient");
        server.Item.Recipients = new TaskServer.Collection();
        server.Item.PercentOverride = 50;
        check((await Write(update)).Result == Delivery.Conflict, "Preserve in-progress task");
        server.Item.PercentOverride = null;
        server.Item.Saved = false;
        check((await Write(update)).Result == Delivery.Conflict, "Unsaved external editor");
        server.Item.Saved = true;
        check((await Write(Attempt(current.Data, current, true))).Result == Delivery.Conflict && server.Saves == 3,
            "Refuse unverified deletion");
        server.LoseReply = true;
        check((await Write(update)).Result == Delivery.Uncertain && server.Saves == 4 && server.Item.Subject == "proposal",
            "Save failed after submission is not automatically retried");
        server.LoseReply = false;
        server.LoseRead = true;
        check((await Write(create)).Result == Delivery.Uncertain && server.Saves == 5 && server.Added == 2,
            "Post-save read failure is uncertain");
        server.LoseRead = false;
        server.Mode = 500;
        check((await Write(update)).Result == Delivery.NotSent && server.Saves == 5, "Header-only is not ready");
        server.Mode = 800;
        server.Account = "changed";
        check((await Write(create)).Result == Delivery.Conflict && server.Added == 2, "Account changed");
        server.Account = "fixture";
        async Task<DeliveryAttempt> DeleteAttempt()
        {
            var row = (await reader.ReadForSyncAsync(folder)).ForSync(source).Single();
            var attempt = Attempt(row.Data, row, true);
            return attempt with { Operation = attempt.Operation with {
                Change = attempt.Operation.Change with { StrictVersion = true } } };
        }

        var delete = await DeleteAttempt();
        var task = server.Item!;
        server.TrashId = folder.Key.EntryId;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete from Deleted Items");
        server.TrashId = "trash";
        server.InTrash = true;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete from a folder moved to Deleted Items");
        server.InTrash = false;
        server.DuringEnumeration = () => server.InTrash = true;
        check((await Write(delete)).Result == Delivery.Conflict && server.Deletes == 0,
            "Recheck a list moved to Deleted Items during enumeration");
        server.InTrash = false;
        server.DuringEnumeration = () => server.Folder.Name = "Renamed";
        check((await Write(delete)).Result == Delivery.Conflict && server.Deletes == 0,
            "Recheck a list renamed during enumeration");
        server.Folder.Name = source.Name;
        server.DuringEnumeration = () => server.Account = "changed";
        check((await Write(delete)).Result == Delivery.Conflict && server.Deletes == 0,
            "Recheck the account after enumerating task IDs");
        server.Account = "fixture";
        server.DuringEnumeration = null;
        task.Parent = new TaskServer.TaskFolder(server, "moved");
        check((await Write(delete)).Result == Delivery.Conflict, "Deletion requires the original folder");
        task.Parent = server.Folder;
        task.Ownership = 1;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete an assigned task");
        task.Ownership = 0;
        task.DelegationState = 1;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a delegated task");
        task.DelegationState = 0;
        task.Recipients = new TaskServer.Collection(new object());
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a task with recipients");
        task.Recipients = new TaskServer.Collection();
        task.IsRecurring = true;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a series");
        task.IsRecurring = false;
        task.ReminderSet = true;
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a task with an alarm");
        task.ReminderSet = false;
        task.StartDate = new DateTime(2030, 1, 1);
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a task with a start date");
        task.StartDate = new DateTime(4501, 1, 1);
        task.Attachments = new TaskServer.Collection(new object());
        check((await Write(delete)).Result == Delivery.Conflict, "Never delete a task with attachments");
        task.Attachments = new TaskServer.Collection();
        task.ChangeKey![0]++;
        check((await Write(delete)).Result == Delivery.Conflict, "A same-second change key mismatch blocks deletion");
        task.ChangeKey = null;
        check((await Write(await DeleteAttempt())).Result == Delivery.Conflict && server.Deletes == 0,
            "A timestamp without an Exchange change key cannot authorize deletion");
        task.ChangeKey = new byte[22];
        delete = await DeleteAttempt();
        var other = new TaskServer("second");
        new TaskServer.TaskObject(other) { Subject = task.Subject }.Save();
        server.Siblings = [other];
        check(await Write(delete) is { Result: Delivery.Verified, Item: null } &&
            server.Item == null && server.Deletes == 1 && other.Item != null && other.Deletes == 0 && server.Sta,
            "Verified disappearance only in the selected list, with no extra writes");
        check((await Write(delete)).Result == Delivery.Conflict && server.Deletes == 1, "Missing task is never deleted again");
        foreach (string fault in new[] { "ignored", "reply", "read" })
        {
            new TaskServer.TaskObject(server) { Subject = "delete fixture" }.Save();
            var request = await DeleteAttempt();
            int count = server.Deletes;
            server.IgnoreDelete = fault == "ignored";
            server.LoseReply = fault == "reply";
            server.LoseDeleteRead = fault == "read";
            check((await Write(request)).Result == Delivery.Uncertain && server.Deletes == count + 1,
                "Deletion without a reliable read-back is never retried: " + fault);
            server.IgnoreDelete = server.LoseReply = server.LoseDeleteRead = false;
        }
    }
}
