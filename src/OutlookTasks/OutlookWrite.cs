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

    private static RemoteItem Read(object raw, FolderKey key, string id, string source)
    {
        VerifyTask(raw, key);
        dynamic task = raw;
        Require((string)task.EntryID == id && (bool)task.Saved);
        var item = OutlookScan.Project(raw, id, true).ForSync(source);
        Require(item.Editable);
        return item;
    }

    private static void VerifyChange(OutlookTaskFolder folder, DeliveryAttempt attempt)
    {
        var change = attempt.Operation.Change;
        var desired = change.Data;
        Require(attempt.Target.Kind == SourceKind.Outlook && folder.Identity == attempt.Target.Identity &&
            desired.SourceId == attempt.Target.Id && attempt.Operation.State == DispatchState.Sending &&
            change.ItemId != Guid.Empty && change.RequestId != Guid.Empty && change.ExpectedRevision >= 0 &&
            !change.Delete && desired.When == null && desired.RemindAt == null && desired.Notes == null &&
            desired.DueDate == null && !desired.UnresolvedReminder && desired.Title.Length <= 255);
        desired.Validate();
        if (attempt.Remote is { } previous)
            Require(change.ExpectedRevision > 0 && previous.Editable &&
                previous.Data.SourceId == desired.SourceId && !string.IsNullOrEmpty(previous.Id));
        else Require(change.ExpectedRevision == 0 && !desired.Completed);
    }

    internal static DeliveryReceipt Run(Func<object> connect, OutlookTaskFolder folder, DeliveryAttempt attempt,
        CancellationToken token)
    {
        bool modified = false;
        try
        {
            VerifyChange(folder, attempt);
            token.ThrowIfCancellationRequested();
            var key = folder.Key;
            var change = attempt.Operation.Change;
            var desired = change.Data;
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
                using var task = new Lease(session.Value.GetItemFromID(id, key.StoreId));
                RemoteItem latest = Read(task.Value, key, id, desired.SourceId);
                if (change.StrictVersion && (latest.Version != prior.Version || latest.Data != prior.Data))
                    return new(Delivery.Conflict, latest);
                var comparison = ItemMerge.Compare(change.Baseline ?? prior.Data, desired, latest.Data);
                if (comparison.HasConflict) return new(Delivery.Conflict, latest);
                desired = comparison.Resolve()!;
                if (desired == latest.Data) return new(Delivery.Verified, latest);
                token.ThrowIfCancellationRequested();
                modified = true;
                if (latest.Data.Title != desired.Title) task.Value.Subject = desired.Title;
                if (latest.Data.Completed != desired.Completed) task.Value.Complete = desired.Completed;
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
                task.Value.Subject = desired.Title;
                task.Value.ReminderSet = false;
                task.Value.Save();
                id = task.Value.EntryID;
                Require(!string.IsNullOrWhiteSpace(id));
            }
            using var saved = new Lease(session.Value.GetItemFromID(id, key.StoreId));
            RemoteItem actual = Read(saved.Value, key, id, desired.SourceId);
            return actual.Data == desired ? new(Delivery.Verified, actual) : new(Delivery.Uncertain);
        }
        catch (Exception error)
        {
            if (modified) return new(Delivery.Uncertain);
            return new(error is Mismatch or ChangeRejected ? Delivery.Conflict : Delivery.NotSent);
        }
    }
}
