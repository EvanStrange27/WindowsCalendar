namespace AccountChecks;

internal sealed class GuardFailure(string reason) : Exception(reason);

internal static class Guard
{
    internal static void Require(bool ok, string reason)
    {
        if (!ok) throw new GuardFailure(reason);
    }
}

internal enum TaskStage { Prepared, Created, Renamed, Completed, Reopened }
internal sealed record TaskRecord(string Code, string Folder, TaskStage Stage = TaskStage.Prepared,
    string? Entry = null, TaskStage? InFlight = null);
internal sealed record TaskView(string Id, string Title, bool Complete, long Version);
internal sealed record TaskStatus(string Code, TaskStage Stage, bool Completed, bool Renamed, bool Changed);

internal interface ITaskMailbox
{
    string Target { get; }
    int CountByMarker(string marker);
    TaskView Read(string id);
    string Save(TaskView? baseline, string title, bool complete);
}

// Deliberately no arbitrary task ID, title, folder or deletion input.
internal sealed class TaskCheck(Receipt<TaskRecord> file, ITaskMailbox mail)
{
    private static string Title(string code, TaskStage stage) =>
        $"WindowsCalendar 往返验证 {code}" + (stage >= TaskStage.Renamed ? " · 已改名" : "");

    internal TaskStatus Run(string action, string? code = null)
    {
        var record = file.Read();
        if (record == null)
        {
            Guard.Require(action == "prepare", "PrepareRequired");
            record = new TaskRecord(Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), mail.Target);
            file.Save(record);
        }
        Guard.Require(record.Folder == mail.Target, "TargetChanged");
        if (action == "prepare") return new(record.Code, record.Stage, false, false, false);
        Guard.Require(code == record.Code, "WrongCheck");
        var before = record.Entry == null ? null : mail.Read(record.Entry);
        if (action == "inspect") return Inspect(record, before);
        Guard.Require(record.InFlight == null, "CheckBeforeRetry");
        var step = (record.Stage, action) switch
        {
            (TaskStage.Prepared, "create") => TaskStage.Created,
            (TaskStage.Created, "rename") => TaskStage.Renamed,
            (TaskStage.Renamed, "complete") => TaskStage.Completed,
            (TaskStage.Completed, "reopen") => TaskStage.Reopened,
            _ => throw new GuardFailure("StepAlreadySentOrOutOfOrder")
        };
        if (step == TaskStage.Created)
            Guard.Require(before == null && mail.CountByMarker(record.Code) == 0, "MarkerExists");
        else
            Guard.Require(!Inspect(record, before).Changed, "ExternalChange");

        record = record with { InFlight = step };
        file.Save(record);
        string id = mail.Save(before, Title(record.Code, step), step == TaskStage.Completed);
        Guard.Require(!string.IsNullOrEmpty(id) && (record.Entry == null || id == record.Entry), "EntryChanged");
        record = record with { Entry = id };
        file.Save(record);
        return Inspect(record, mail.Read(id));
    }

    private TaskStatus Inspect(TaskRecord record, TaskView? view)
    {
        if (view is null || record.Entry != view.Id) throw new GuardFailure("IdentityUnconfirmed");
        var expected = record.InFlight ?? record.Stage;
        bool renamed = view.Title == Title(record.Code, TaskStage.Renamed);
        bool changed = view.Title != Title(record.Code, expected) || view.Complete != (expected == TaskStage.Completed);
        Guard.Require(mail.CountByMarker(record.Code) == 1, "MarkerNotUnique");
        if (record.InFlight != null)
        {
            Guard.Require(!changed, "ReadBackMismatch");
            file.Save(record with { Stage = expected, InFlight = null });
        }
        return new(record.Code, expected, view.Complete, renamed, changed);
    }
}
