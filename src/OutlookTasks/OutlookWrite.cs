using WindowsCalendar.Core;
using Lease = WindowsCalendar.OutlookTasks.OutlookScan.Lease;

namespace WindowsCalendar.OutlookTasks;

internal static class OutlookWrite
{
    private sealed class Mismatch : Exception;
    private sealed class Offline : Exception;
    private static void Require(bool condition)
    {
        if (!condition) throw new Mismatch();
    }

    private static void VerifyAccount(object session, FolderKey key)
    {
        using var accounts = new Lease(((dynamic)session).Accounts);
        int matches = 0;
        int count = accounts.Value.Count;
        for (int i = 1; i <= count; i++)
        {
            using var account = new Lease(accounts.Value[i]);
            if ((int)account.Value.AccountType != 0 || (string)account.Value.DisplayName != key.Account) continue;
            using var store = new Lease(account.Value.DeliveryStore);
            if (store.Exists && (string)store.Value.StoreID == key.StoreId)
            {
                Require((int)store.Value.ExchangeStoreType is 0 or 4);
                if ((int)account.Value.ExchangeConnectionMode is not (700 or 800)) throw new Offline();
                matches++;
            }
        }
        Require(matches == 1);
    }

    private static void VerifyFolder(object raw, FolderKey key)
    {
        dynamic folder = raw;
        Require((string)folder.StoreID == key.StoreId && (string)folder.EntryID == key.EntryId &&
            (int)folder.DefaultItemType == 3);
        using var accessor = new Lease(folder.PropertyAccessor);
        Require((int)accessor.Value.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x36010003") == 1);
    }

    private static void VerifyTask(object raw, FolderKey key)
    {
        dynamic task = raw;
        Require((int)task.Class == 48 && (string)task.MessageClass == "IPM.Task" &&
            (int)task.Ownership == 0 && !(bool)task.IsRecurring);
        using var parent = new Lease(task.Parent);
        VerifyFolder(parent.Value, key);
    }

    internal static string ReadNotes(Func<object> connect, OutlookTaskFolder folder, RemoteItem original)
    {
        using var app = new Lease(connect());
        using var session = new Lease(app.Value.Session);
        VerifyAccount(session.Value, folder.Key);
        using var task = new Lease(session.Value.GetItemFromID(original.Id, folder.Key.StoreId));
        VerifyTask(task.Value, folder.Key);
        Require((string)task.Value.EntryID == original.Id && (bool)task.Value.Saved &&
            OutlookScan.Project((object)task.Value, original.Id, true).ForSync(original.Data.SourceId) == original);
        return (string?)task.Value.Body ?? "";
    }

    private static RemoteItem Read(object raw, FolderKey key, string id, string source, bool deleting = false)
    {
        VerifyTask(raw, key);
        dynamic task = raw;
        Require((string)task.EntryID == id && (bool)task.Saved);
        var projection = OutlookScan.Project(raw, id, true);
        if (deleting)
        {
            using var attachments = new Lease(task.Attachments);
            Require(projection.ChangeKey != null && (int)task.DelegationState == 0 &&
                ((DateTime)task.StartDate).Date == new DateTime(4501, 1, 1) && (int)attachments.Value.Count == 0);
        }
        var item = projection.ForSync(source);
        Require(item.Editable);
        return item;
    }

    // Delete on an item already in Deleted Items is permanent. Check the store's actual folder IDs
    // and the entire parent chain, without opening any mail folder's Items collection.
    private static void VerifyDeleteFolder(object raw, FolderKey key)
    {
        using var store = new Lease(((dynamic)raw).Store);
        using var root = new Lease(store.Value.GetRootFolder());
        using var trash = new Lease(store.Value.GetDefaultFolder(3)); // olFolderDeletedItems
        Require(root.Exists && trash.Exists && (string)store.Value.StoreID == key.StoreId &&
            (string)trash.Value.StoreID == key.StoreId && (string)root.Value.StoreID == key.StoreId);
        string rootId = root.Value.EntryID;
        string trashId = trash.Value.EntryID;
        Require(!string.IsNullOrWhiteSpace(rootId) && !string.IsNullOrWhiteSpace(trashId));
        void CheckParent(object item, int depth)
        {
            dynamic folder = item;
            string id = folder.EntryID;
            Require(depth <= 21 && (string)folder.StoreID == key.StoreId && !string.IsNullOrWhiteSpace(id) &&
                !id.Equals(trashId, StringComparison.OrdinalIgnoreCase));
            if (id == rootId) { Require(depth > 0); return; }
            using var parent = new Lease(folder.Parent);
            CheckParent((object)parent.Value, depth + 1);
        }
        CheckParent(raw, 0);
    }

    private static HashSet<string> ReadFolderIds(object raw, CancellationToken token)
    {
        using var items = new Lease(((dynamic)raw).Items);
        int count = items.Value.Count;
        Require(count is >= 0 and <= OutlookScan.MaxItems);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i <= count; i++)
        {
            token.ThrowIfCancellationRequested();
            using var item = new Lease(items.Value[i]);
            string id = item.Value.EntryID;
            Require(!string.IsNullOrWhiteSpace(id) && ids.Add(id));
        }
        Require(count == (int)items.Value.Count);
        return ids;
    }

    private static void VerifyChange(OutlookTaskFolder folder, DeliveryAttempt attempt)
    {
        var change = attempt.Operation.Change;
        var desired = change.Data;
        Require(attempt.Target.Kind == SourceKind.Outlook && folder.Identity == attempt.Target.Identity &&
            desired.SourceId == attempt.Target.Id && attempt.Operation.State == DispatchState.Sending &&
            change.ItemId != Guid.Empty && change.RequestId != Guid.Empty && change.ExpectedRevision >= 0 &&
            desired.When == null);
        desired.ValidateOutlook();
        if (change.Delete)
            Require(change.StrictVersion && change.Baseline == desired &&
                attempt.Remote is { Recurring: false } original && original.Data == desired);
        if (attempt.Remote is { } previous)
            Require(change.ExpectedRevision > 0 && previous.Editable &&
                previous.Data.SourceId == desired.SourceId && !string.IsNullOrEmpty(previous.Id));
        else Require(change.ExpectedRevision == 0 && !desired.Completed);
    }

    private static readonly DateTime NoDate = new(4501, 1, 1);

    private static void SetTaskFields(object raw, ItemData? before, ItemData desired)
    {
        dynamic task = raw;
        if (before?.MyDay != desired.MyDay)
        {
            using var accessor = new Lease(task.PropertyAccessor);
            if (desired.MyDay is { } day)
                accessor.Value.SetProperty(OutlookScan.MyDayProperty, day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            else accessor.Value.DeleteProperty(OutlookScan.MyDayProperty);
        }
        if (before?.Title != desired.Title) task.Subject = desired.Title;
        if (desired.Priority is { } level && before?.Priority != level) task.Importance = (int)level;
        if (before != null && before.Completed != desired.Completed) task.Complete = desired.Completed;
        if (before?.DueDate != desired.DueDate)
            task.DueDate = desired.DueDate?.ToDateTime(TimeOnly.MinValue) ?? NoDate;
        if (before == null || before.RemindAt != desired.RemindAt)
        {
            if (desired.RemindAt is { } at)
            {
                task.ReminderSet = true;
                task.ReminderTime = DateTime.SpecifyKind(at.LocalDateTime, DateTimeKind.Unspecified);
            }
            else task.ReminderSet = false;
        }
    }

    internal static DeliveryReceipt Run(Func<object> connect, OutlookTaskFolder folder, DeliveryAttempt attempt,
        CancellationToken token, OutlookTaskFolder? destination = null)
    {
        bool modified = false;
        try
        {
            VerifyChange(folder, attempt);
            bool moving = attempt.Operation.Change.MoveTo != null;
            Require(moving == (destination != null) && moving == (attempt.Destination != null));
            if (moving) Require(attempt.Remote != null && !attempt.Operation.Change.Delete &&
                attempt.Operation.Change.StrictVersion && attempt.Operation.Change.MoveTo == attempt.Destination!.Id &&
                attempt.Destination.Kind == SourceKind.Outlook && attempt.Destination.Identity == destination!.Identity &&
                folder.CanMoveTo(destination) && attempt.Operation.Change.Baseline == attempt.Remote.Data &&
                attempt.Operation.Change.Data == attempt.Remote.Data);
            token.ThrowIfCancellationRequested();
            var key = folder.Key;
            var change = attempt.Operation.Change;
            var desired = change.Data;
            bool dayChanged = change.Baseline?.MyDay != desired.MyDay;
            if (dayChanged) Require(desired.MyDay == null || desired.MyDay == DateOnly.FromDateTime(DateTime.Today));
            using var app = new Lease(connect());
            using var session = new Lease(app.Value.Session);
            VerifyAccount(session.Value, key);
            using var target = new Lease(session.Value.GetFolderFromID(key.EntryId, key.StoreId));
            VerifyFolder(target.Value, key);
            Require((string)target.Value.Name == attempt.Target.Name);
            token.ThrowIfCancellationRequested();
            string id;
            if (attempt.Remote is { } prior)
            {
                id = prior.Id;
                HashSet<string>? remaining = null;
                if (change.Delete || moving)
                {
                    VerifyDeleteFolder(target.Value, key);
                    remaining = ReadFolderIds(target.Value, token);
                    Require(remaining.Remove(id));
                    // Enumeration may span hundreds of COM calls. Reopen the bound folder before
                    // reading the final task version, in case the list moved or was renamed.
                    VerifyAccount(session.Value, key);
                    using var current = new Lease(session.Value.GetFolderFromID(key.EntryId, key.StoreId));
                    VerifyFolder(current.Value, key);
                    Require((string)current.Value.Name == attempt.Target.Name);
                    VerifyDeleteFolder(current.Value, key);
                    token.ThrowIfCancellationRequested();
                }
                using var task = new Lease(session.Value.GetItemFromID(id, key.StoreId));
                RemoteItem latest = Read(task.Value, key, id, desired.SourceId, change.Delete);
                if (change.StrictVersion && (latest.Version != prior.Version || latest.Data != prior.Data))
                    return new(Delivery.Conflict, latest);
                if (moving)
                {
                    var to = destination!.Key;
                    var binding = attempt.Destination!;
                    VerifyAccount(session.Value, to);
                    using var into = new Lease(session.Value.GetFolderFromID(to.EntryId, to.StoreId));
                    VerifyFolder(into.Value, to);
                    VerifyDeleteFolder(into.Value, to);
                    Require((string)into.Value.Name == binding.Name && (int)task.Value.DelegationState == 0 &&
                        prior == latest && latest.Version.Contains(':'));
                    token.ThrowIfCancellationRequested();
                    modified = true;
                    using var moved = new Lease(task.Value.Move(into.Value));
                    string movedId = moved.Value.EntryID;
                    Require(!string.IsNullOrWhiteSpace(movedId));
                    using var result = new Lease(session.Value.GetItemFromID(movedId, to.StoreId));
                    RemoteItem savedTask = Read(result.Value, to, movedId, binding.Id);
                    Require(savedTask.Data == (desired with { SourceId = binding.Id }) &&
                        remaining!.SetEquals(ReadFolderIds(target.Value, token)));
                    return new(Delivery.Verified, savedTask);
                }
                if (change.Delete)
                {
                    VerifyTask(task.Value, key);
                    token.ThrowIfCancellationRequested();
                    modified = true;
                    task.Value.Delete();
                    VerifyAccount(session.Value, key);
                    using var reopened = new Lease(session.Value.GetFolderFromID(key.EntryId, key.StoreId));
                    VerifyFolder(reopened.Value, key);
                    Require((string)reopened.Value.Name == attempt.Target.Name);
                    VerifyDeleteFolder(reopened.Value, key);
                    Require(remaining!.SetEquals(ReadFolderIds(reopened.Value, token)));
                    return new(Delivery.Verified);
                }
                if (dayChanged) Require(OutlookScan.ReadMyDay((object)task.Value, requireKnown: true) == change.Baseline?.MyDay);
                var comparison = ItemMerge.Compare(change.Baseline ?? prior.Data, desired, latest.Data);
                if (comparison.HasConflict) return new(Delivery.Conflict, latest);
                desired = comparison.Resolve()!;
                if (desired == latest.Data) return new(Delivery.Verified, latest);
                desired.ValidateOutlook();
                // A new due date earlier than an existing start can implicitly change the start.
                if (latest.Data.DueDate != desired.DueDate)
                {
                    DateTime start = task.Value.StartDate;
                    Require(start.Date == NoDate || desired.DueDate is { } due && due >= DateOnly.FromDateTime(start));
                }
                token.ThrowIfCancellationRequested();
                modified = true;
                SetTaskFields(task.Value, latest.Data, desired);
                task.Value.Save();
                Require((string)task.Value.EntryID == id);
            }
            else
            {
                using var items = new Lease(target.Value.Items);
                using var task = new Lease(items.Value.Add(3));
                VerifyTask(task.Value, key);
                using var recipients = new Lease(task.Value.Recipients);
                Require((int)recipients.Value.Count == 0 && string.IsNullOrEmpty((string?)task.Value.EntryID) &&
                    !(bool)task.Value.Complete && ((DateTime)task.Value.DueDate).Date == new DateTime(4501, 1, 1));
                token.ThrowIfCancellationRequested();
                modified = true;
                SetTaskFields(task.Value, null, desired);
                task.Value.Save();
                id = task.Value.EntryID;
                Require(!string.IsNullOrWhiteSpace(id));
            }
            using var saved = new Lease(session.Value.GetItemFromID(id, key.StoreId));
            RemoteItem actual = Read(saved.Value, key, id, desired.SourceId);
            if (dayChanged) Require(OutlookScan.ReadMyDay((object)saved.Value, requireKnown: true) == desired.MyDay);
            return actual.Data == desired ? new(Delivery.Verified, actual) : new(Delivery.Uncertain);
        }
        catch (Exception error)
        {
            if (modified) return new(Delivery.Uncertain);
            return new(error is Mismatch or ChangeRejected ? Delivery.Conflict : Delivery.NotSent);
        }
    }
}
