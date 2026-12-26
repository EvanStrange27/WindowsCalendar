namespace WindowsCalendar.OutlookTasks;

public enum OutlookState
{
    ClassicUnavailable, NotRunning, NotRegistered, NotConfigured, NoFolders, FoldersFound,
    FolderChanged, Empty, TasksFound, Busy, Unavailable
}

// Session-only identities. Never serialize these objects to logs, preferences or automation.
internal sealed record FolderKey(string Account, string StoreId, string EntryId);

public sealed class OutlookTaskFolder
{
    internal OutlookTaskFolder(FolderKey key, string parentPath, string name, bool isDefault)
    {
        Key = key;
        Name = name;
        IsDefault = isDefault;
        DisplayName = $"{key.Account} · {parentPath}{name}" + (isDefault ? "（默认）" : "");
    }

    internal FolderKey Key { get; }
    public string Name { get; }
    public bool IsDefault { get; }
    public string DisplayName { get; }
    public override string ToString() => DisplayName;
}

public sealed class OutlookTask
{
    internal OutlookTask(string entryId, string title, bool completed, DateOnly? dueDate)
    {
        EntryId = entryId;
        Title = title;
        Completed = completed;
        DueDate = dueDate;
    }

    internal string EntryId { get; }
    public string Title { get; }
    public bool Completed { get; }
    public DateOnly? DueDate { get; }
}

public sealed record OutlookSnapshot(OutlookState State, string Message, bool IsOffline, bool IsPartial,
    IReadOnlyList<OutlookTaskFolder> Folders, IReadOnlyList<OutlookTask> Tasks)
{
    internal static OutlookSnapshot Error(OutlookState state, string message) =>
        new(state, message, false, true, [], []);
}
