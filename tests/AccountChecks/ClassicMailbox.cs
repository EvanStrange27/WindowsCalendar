using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WindowsCalendar.OutlookTasks;

namespace AccountChecks;

// Short-lived COM references on the STA. Never send, sync the mailbox or quit Outlook.
internal sealed class ClassicMailbox : ITaskMailbox
{
    private readonly OutlookTaskFolder folder = Discover();
    public string Target => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{folder.Key.Account}\0{folder.Key.StoreId}\0{folder.Key.EntryId}")));

    private readonly struct Lease(object instance) : IDisposable
    {
        public dynamic Value => instance;
        public void Dispose() => Marshal.ReleaseComObject(instance);
    }

    private static OutlookTaskFolder Discover()
    {
        var info = new OutlookScan(null, default).Run(OutlookTaskReader.ConnectRunning(true));
        if (info.IsOffline || info.IsPartial || info.State != OutlookState.FoldersFound ||
            info.Folders.Where(f => f.IsDefault).ToArray() is not [{ Name: "任务" } only])
            throw new GuardFailure("DefaultNotUniqueOrOffline");
        return only;
    }

    public int CountByMarker(string marker)
    {
        var data = new OutlookScan(folder, default).Run(OutlookTaskReader.ConnectRunning(true));
        Guard.Require(!data.IsPartial && !data.IsOffline &&
            data.State is OutlookState.Empty or OutlookState.TasksFound, "IncompleteTaskScan");
        return data.Tasks.Count(t => t.Title.Contains(marker, StringComparison.Ordinal));
    }

    private void VerifyParent(object raw)
    {
        dynamic task = raw;
        Guard.Require((int)task.Class == 48 && (string)task.MessageClass == "IPM.Task" &&
            (int)task.Ownership == 0 && !(bool)task.IsRecurring, "NotAnOrdinaryTask");
        using var parent = new Lease(task.Parent);
        Guard.Require((string)parent.Value.EntryID == folder.Key.EntryId &&
            (string)parent.Value.StoreID == folder.Key.StoreId && (string)parent.Value.Name == "任务",
            "UnexpectedFolder");
        using var recipients = new Lease(task.Recipients);
        Guard.Require((int)recipients.Value.Count == 0, "AssignedTask");
    }

    private TaskView Project(object raw, string id)
    {
        VerifyParent(raw);
        dynamic task = raw;
        Guard.Require((string)task.EntryID == id, "IdMismatch");
        Guard.Require(!(bool)task.ReminderSet && ((DateTime)task.DueDate).Date == new DateTime(4501, 1, 1),
            "ReminderOrDateChanged");
        bool done = task.Complete;
        Guard.Require((int)task.Status == (done ? 2 : 0) && (int)task.PercentComplete == (done ? 100 : 0),
            "ProgressStateChanged");
        return new(id, task.Subject, done, ((DateTime)task.LastModificationTime).Ticks);
    }

    public TaskView Read(string id)
    {
        using var app = new Lease(OutlookTaskReader.ConnectRunning(true));
        using var session = new Lease(app.Value.Session);
        using var task = new Lease(session.Value.GetItemFromID(id, folder.Key.StoreId));
        return Project(task.Value, id);
    }

    public string Save(TaskView? baseline, string title, bool complete)
    {
        Guard.Require(Discover().Key == folder.Key, "FolderChangedBeforeSave");
        using var app = new Lease(OutlookTaskReader.ConnectRunning(true));
        using var session = new Lease(app.Value.Session);
        using var target = new Lease(session.Value.GetFolderFromID(folder.Key.EntryId, folder.Key.StoreId));
        Guard.Require((string)target.Value.EntryID == folder.Key.EntryId &&
            (string)target.Value.StoreID == folder.Key.StoreId && (string)target.Value.Name == "任务" &&
            (int)target.Value.DefaultItemType == 3, "FolderChangedBeforeSave");
        using var items = new Lease(target.Value.Items);
        using var task = new Lease(baseline == null ? items.Value.Add(3) :
            session.Value.GetItemFromID(baseline.Id, folder.Key.StoreId));
        if (baseline == null)
        {
            VerifyParent(task.Value);
            Guard.Require(!complete && string.IsNullOrEmpty((string?)task.Value.EntryID), "UnexpectedExistingTask");
            task.Value.Subject = title;
            task.Value.ReminderSet = false;
        }
        else
        {
            TaskView latest = Project(task.Value, baseline.Id);
            Guard.Require(latest == baseline, "ChangedBeforeSave");
            if (baseline.Title != title) task.Value.Subject = title;
            if (baseline.Complete != complete) task.Value.Complete = complete;
        }
        task.Value.Save();
        return task.Value.EntryID;
    }
}
