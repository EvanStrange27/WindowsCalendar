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
        var data = new ItemData(source.Id, "sample");
        DeliveryAttempt Attempt(ItemData value, RemoteItem? previous = null, bool delete = false)
        {
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), previous == null ? 0 : 1,
                value, delete, previous?.Data);
            return new(source, new Operation(Guid.NewGuid(), change, DispatchState.Sending, DateTimeOffset.UtcNow, 1),
                previous);
        }
        Task<DeliveryReceipt> Write(DeliveryAttempt attempt) => reader.SaveAsync(folder, attempt);
        var create = Attempt(data);
        check((await Write(create with { Target = source with { Identity = "other" } })).Result == Delivery.Conflict,
            "Pin source before asking for COM");
        check((await Write(Attempt(data with { Notes = "unverified" }))).Result == Delivery.Conflict &&
            (await Write(Attempt(data with { Completed = true }))).Result == Delivery.Conflict &&
            (await Write(Attempt(data with { DueDate = new(2031, 10, 1) }))).Result == Delivery.Conflict &&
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
        check((await Write(update)).Result == Delivery.Conflict, "Task with alarm");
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
    }
}
