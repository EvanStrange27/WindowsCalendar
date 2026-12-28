using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using WindowsCalendar.Core;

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
        DisplayName = $"{key.Account} · {parentPath}{name}" + (isDefault ? "（Outlook 默认）" : "");
    }

    internal FolderKey Key { get; }
    public string AccountLabel => Key.Account;
    public string AccessAccountId => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"WindowsCalendar.outlook.account.v1\0{Key.Account}\0{Key.StoreId}")).AsSpan(0, 16));
    public bool CanMoveTo(OutlookTaskFolder other) => Key.Account == other.Key.Account &&
        Key.StoreId == other.Key.StoreId && Key.EntryId != other.Key.EntryId;
    public string Identity => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Key.Account}\0{Key.StoreId}\0{Key.EntryId}")));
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

    // Preserve manual order between read-only polls. The list key is random and session-local.
    public string SessionId(string listKey) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(listKey + "\0" + EntryId)))[..32];
    public string Title { get; }
    public bool Completed { get; }
    public DateOnly? CompletedDate { get; internal init; }
    public DateTime? CreatedAt { get; internal init; }
    public TaskPriority? Priority { get; internal init; }
    public DateOnly? DueDate { get; }
    public DateTimeOffset? RemindAt { get; internal init; }
    public bool UnresolvedReminder { get; internal init; }
    internal long? Modified { get; init; }
    internal string? ChangeKey { get; init; }
    internal bool Editable { get; init; }

    internal RemoteItem ForSync(string source)
    {
        var data = new ItemData(source, Title, DueDate: DueDate, Completed: Completed,
            RemindAt: RemindAt, UnresolvedReminder: UnresolvedReminder, Priority: Priority);
        var editable = Editable && !UnresolvedReminder;
        try { data.ValidateOutlook(); }
        catch (ChangeRejected) { editable = false; }
        string stamp = Modified?.ToString(CultureInfo.InvariantCulture) ?? throw new ChangeRejected("SOURCE_UNAVAILABLE");
        return new RemoteItem(EntryId, ChangeKey == null ? stamp : $"{stamp}:{ChangeKey}", data, editable, CreatedAt: CreatedAt)
            { CompletedDate = CompletedDate };
    }
}

public sealed record OutlookSnapshot(OutlookState State, string Message, bool IsOffline, bool IsPartial,
    IReadOnlyList<OutlookTaskFolder> Folders, IReadOnlyList<OutlookTask> Tasks)
{
    internal string? VerifiedIdentity { get; init; }

    public IReadOnlyList<RemoteItem> ForSync(SourceBinding source)
    {
        if (IsOffline || IsPartial || State is not (OutlookState.TasksFound or OutlookState.Empty))
            throw new ChangeRejected("SOURCE_UNAVAILABLE");
        if (source.Kind != SourceKind.Outlook || VerifiedIdentity == null || source.Identity != VerifiedIdentity)
            throw new ChangeRejected("TARGET_REQUIRED");
        return Tasks.Select(t => t.ForSync(source.Id)).ToArray();
    }

    internal static OutlookSnapshot Error(OutlookState state, string message) =>
        new(state, message, false, true, [], []);
}
