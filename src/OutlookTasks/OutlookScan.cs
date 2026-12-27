using System.Runtime.InteropServices;
using WindowsCalendar.Core;

namespace WindowsCalendar.OutlookTasks;

// One scan, one STA. Re-discover the selected folder by account, store and folder IDs
// before touching Items. An identically named replacement is never a fallback.
internal sealed class OutlookScan(OutlookTaskFolder? selection, CancellationToken token, bool versions = false)
{
    internal const int MaxItems = 500;
    private const int OlFolderTasks = 13, OlTaskItem = 3, OlTask = 48;
    private const string FolderType = "http://schemas.microsoft.com/mapi/proptag/0x36010003";
    private readonly List<OutlookTaskFolder> _folders = [];
    private readonly List<OutlookTask> _tasks = [];
    private readonly HashSet<FolderKey> _seen = [];
    private bool _offline;
    private bool _partial;
    private bool _read;
    private int _scannedItems;
    private int _remainingFolders = 1_000;

    public OutlookSnapshot Run(object application)
    {
        using var app = new Lease(application);
        using var session = new Lease(app.Value.Session);
        using var accounts = new Lease(session.Value.Accounts);
        int count = accounts.Value.Count;
        if (count == 0)
            return Snapshot(OutlookState.NotConfigured, "请先在经典 Outlook 配置账户。");

        for (int i = 1; i <= count && !_read; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var account = new Lease(accounts.Value[i]);
                if ((int)account.Value.AccountType != 0) continue; // olExchange
                string name = account.Value.DisplayName;
                if (selection != null && name != selection.Key.Account) continue;
                using var store = new Lease(account.Value.DeliveryStore);
                if (!store.Exists || (int)store.Value.ExchangeStoreType is not (0 or 4)) continue;
                string storeId = store.Value.StoreID;
                if (selection != null && storeId != selection.Key.StoreId) continue;
                int mode = account.Value.ExchangeConnectionMode;
                _offline |= mode is 100 or 200 or 300 or 400;
                // Header-only, trickle and unknown connections do not prove a full source snapshot.
                if (versions && mode is not (700 or 800)) _partial = true;
                using var primary = new Lease(store.Value.GetDefaultFolder(OlFolderTasks));
                if (primary.Exists && _remainingFolders-- <= 0)
                {
                    _partial = true;
                    break;
                }
                if (primary.Exists) VisitTaskFolder(primary, name, storeId, "", 0, true);
                if (_read) break;
                using var root = new Lease(store.Value.GetRootFolder());
                VisitChildren(root, name, storeId, "", 0);
            }
            catch (COMException e) when (!OutlookTaskReader.IsBusy(e))
            {
                _partial = true;
            }
        }

        token.ThrowIfCancellationRequested();
        if (selection != null)
        {
            if (!_read)
                return _partial
                    ? Snapshot(OutlookState.Unavailable, "未能读取所选清单，请重试。")
                    : Snapshot(OutlookState.FolderChanged, "原账户或清单已变化，请重新选择。");
            if (_tasks.Count != 0)
                return Snapshot(OutlookState.TasksFound, $"已读取 {_tasks.Count} 项普通待办（只读）。");
            if (_partial)
                return Snapshot(OutlookState.Unavailable, "未能完整读取清单，请重试。");
            return Snapshot(OutlookState.Empty, _scannedItems == 0 ? "所选清单为空。" : "清单中没有可显示的普通待办。");
        }

        if (_folders.Count > 0)
            return Snapshot(OutlookState.FoldersFound, "请核对账户并选择个人任务清单。");
        return _partial
            ? Snapshot(OutlookState.Unavailable, "未能完整读取任务目录，请重试。")
            : Snapshot(OutlookState.NoFolders, "未找到 Exchange 账户的普通任务清单。");
    }

    private void VisitTaskFolder(Lease folder, string account, string storeId, string path, int depth, bool isDefault)
    {
        if ((int)folder.Value.DefaultItemType != OlTaskItem || (string)folder.Value.StoreID != storeId) return;
        using var accessor = new Lease(folder.Value.PropertyAccessor);
        if ((int)accessor.Value.GetProperty(FolderType) != 1) return; // FOLDER_GENERIC only
        string id = folder.Value.EntryID;
        var key = new FolderKey(account, storeId, id);
        if (string.IsNullOrEmpty(id) || !_seen.Add(key)) return;
        string name = folder.Value.Name;
        _folders.Add(new OutlookTaskFolder(key, path, name, isDefault));
        if (key == selection?.Key) ReadItems(folder);
        else VisitChildren(folder, account, storeId, path + name + " / ", depth + 1);
    }

    private void VisitChildren(Lease parent, string account, string storeId, string path, int depth)
    {
        // Only inspect root folder metadata and task subtrees. Never descend into mail folders.
        using var folders = new Lease(parent.Value.Folders);
        int count = folders.Value.Count;
        for (int i = 1; i <= count && !_read; i++)
        {
            token.ThrowIfCancellationRequested();
            if (_remainingFolders-- <= 0 || depth >= 20)
            {
                _partial = true;
                break;
            }

            try
            {
                using var child = new Lease(folders.Value[i]);
                VisitTaskFolder(child, account, storeId, path, depth, false);
            }
            catch (COMException e) when (!OutlookTaskReader.IsBusy(e))
            {
                _partial = true;
            }
        }
    }

    private void ReadItems(Lease folder)
    {
        using var items = new Lease(folder.Value.Items);
        int count = items.Value.Count;
        _read = true;
        _partial |= count > MaxItems;
        _scannedItems = Math.Min(count, MaxItems);
        var ids = new HashSet<string>();
        for (int i = 1; i <= _scannedItems; i++)
        {
            token.ThrowIfCancellationRequested();
            using var item = new Lease(items.Value[i]);
            if ((int)item.Value.Class != OlTask || (string)item.Value.MessageClass != "IPM.Task"
                || (int)item.Value.Ownership != 0 || (bool)item.Value.IsRecurring)
                continue;
            string id = item.Value.EntryID;
            if (string.IsNullOrEmpty(id) || !ids.Add(id))
            {
                _partial = true;
                continue;
            }
            _tasks.Add(Project(item.Value, id, versions));
        }
        _partial |= count != (int)items.Value.Count;
    }

    private static (DateTimeOffset? Time, bool Unresolved) ReadAlarm(object value, TimeZoneInfo zone)
    {
        try
        {
            dynamic task = value;
            if (!(bool)task.ReminderSet) return (null, false);
            if (task.ReminderTime is not DateTime time || time.Year < 1601 || time.Date == new DateTime(4501, 1, 1))
                return (null, true);
            if (time.Kind == DateTimeKind.Utc) return (new DateTimeOffset(time), false);
            // COM DATE carries no zone. Do not guess an offset during a gap or a repeated hour.
            var wall = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
            if (zone.IsAmbiguousTime(wall) || zone.IsInvalidTime(wall)) return (null, true);
            return (new DateTimeOffset(wall, zone.GetUtcOffset(wall)), false);
        }
        catch (Exception ex) when (ex is COMException or ArgumentOutOfRangeException or InvalidCastException)
        {
            return (null, true);
        }
    }

    // PR_CHANGE_KEY is opaque. Some stores do not expose it; a timestamp alone cannot authorize deletion.
    private static string? ReadChangeKey(object value)
    {
        try
        {
            using var accessor = new Lease(((dynamic)value).PropertyAccessor);
            object key = accessor.Value.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x65E20102");
            return key is byte[] { Length: >= 17 and <= 24 } bytes ? Convert.ToHexString(bytes) : null;
        }
        catch (COMException) { return null; }
    }

    // This optional To Do named property contains a calendar day, not a notification instant.
    internal const string MyDayProperty = "http://schemas.microsoft.com/mapi/string/{6F305800-7B8B-41AF-B73B-84DE53A69D3D}/CommittedDay";

    internal static DateOnly? ReadMyDay(object value, bool requireKnown = false)
    {
        try
        {
            using var accessor = new Lease(((dynamic)value).PropertyAccessor);
            if (accessor.Value.GetProperty(MyDayProperty) is DateTime { Year: > 1601 and < 4501 } date)
                return DateOnly.FromDateTime(date);
            if (requireKnown) throw new InvalidCastException();
            return null;
        }
        catch (COMException e) when (e.HResult == unchecked((int)0x8004010F)) { return null; }
        catch (Exception e) when (!requireKnown && e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    private static DateTime? Created(object value)
    {
        try { return ((dynamic)value).CreationTime is DateTime created ? created : null; }
        catch (Exception e) when (e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    private static TaskPriority? ReadPriority(object value)
    {
        try
        {
            int level = (int)((dynamic)value).Importance;
            return level is >= 0 and <= 2 ? (TaskPriority)level : null;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    internal static OutlookTask Project(object value, string id, bool readVersion, TimeZoneInfo? zone = null)
    {
        dynamic task = value;
        var due = DateOnly.FromDateTime((DateTime)task.DueDate);
        DateOnly? dueDate = due == new DateOnly(4501, 1, 1) ? null : due;
        string subject = task.Subject ?? "";
        bool complete = task.Complete;
        var alarm = ReadAlarm(value, zone ?? TimeZoneInfo.Local);
        var priority = ReadPriority(value);
        var myDay = ReadMyDay(value);
        var created = Created(value);
        if (!readVersion) return new OutlookTask(id, subject, complete, dueDate)
            { RemindAt = alarm.Time, UnresolvedReminder = alarm.Unresolved, Priority = priority, MyDay = myDay, CreatedAt = created };
        using var recipients = new Lease(task.Recipients);
        var ordinary = !alarm.Unresolved && (int)recipients.Value.Count == 0 &&
            (int)task.Status == (complete ? 2 : 0) && (int)task.PercentComplete == (complete ? 100 : 0);
        return new OutlookTask(id, subject, complete, dueDate)
        {
            RemindAt = alarm.Time, UnresolvedReminder = alarm.Unresolved,
            Priority = priority, MyDay = myDay, CreatedAt = created, Modified = ((DateTime)task.LastModificationTime).Ticks,
            ChangeKey = ordinary ? ReadChangeKey(value) : null,
            Editable = ordinary && subject.Length <= 255
        };
    }

    private OutlookSnapshot Snapshot(OutlookState state, string message) =>
        new(state, (_offline ? "Outlook 离线，仅显示缓存。" : "") + message
            + (_partial ? "部分内容未读取。" : ""), _offline, _partial,
            selection == null ? _folders.AsReadOnly() : [], _tasks.AsReadOnly())
        { VerifiedIdentity = versions && _read ? selection?.Identity : null };

    internal readonly struct Lease(object? value) : IDisposable
    {
        public bool Exists => value != null;
        public dynamic Value => value ?? throw new COMException();
        public void Dispose()
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
    }
}
