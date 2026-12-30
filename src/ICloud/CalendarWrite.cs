using System.Net;
using System.Text;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed partial class ICloudClient
{
    // A range miss could be a rescheduled event or an unsupported document.
    // Only a direct 404 in the same freshly verified calendar can release a refusal.
    public async Task<bool> CreationMissingAsync(CalendarSelection selection, SourceBinding source, Operation op,
        CancellationToken ct)
    {
        if (op is not { State: DispatchState.Conflict, Attempts: > 0, Change: { ExpectedRevision: 0,
                Delete: false, WholeSeries: false, MoveTo: null, Data.When: not null } } ||
            op.Change.Data.SourceId != source.Id || source.Kind != SourceKind.ICloud ||
            !calendars.TryGetValue(source.Identity, out var target) || target.AccountKey != accountKey ||
            target.Name != source.Name || !target.CanWrite ||
            !selection.Visible.Any(c => c.Id == target.Id && c.Address == target.Address && c.AccountKey == accountKey &&
                c.CanWrite && c.Name == source.Name)) return false;
        using var response = await transport.ResourceAsync(target.Address, op.CreationUid + ".ics", ct);
        return response.StatusCode == HttpStatusCode.NotFound;
    }

    public static bool MatchesCreation(Operation operation, RemoteItem item, CloudCalendar target) =>
        IsCreationTarget(operation, item, target) && EventDocument.Strong(item.Version) &&
        item.CanEditHere && item.Data == operation.Change.Data;

    public static bool IsCreationTarget(Operation operation, RemoteItem item, CloudCalendar target)
    {
        string uid = operation.CreationUid;
        return operation.Change.ExpectedRevision == 0 && !operation.Change.Delete &&
            item.Id == DavTransport.Child(target.Address, uid + ".ics").AbsolutePath +
                (operation.Change.Data.Options?.Repeat == null ? "" : "#" + EventDocument.StartKey(operation.Change.Data.When!)) &&
            item.UniqueId == uid;
    }

    private async Task<RemoteItem> ReadOriginalAsync(CloudCalendar calendar, string source, string path,
        string uid, CancellationToken ct, string? occurrenceKey = null)
    {
        using var response = await transport.ResourceAsync(calendar.Address, path, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new ChangeRejected("NOT_FOUND");
        if ((int)response.StatusCode is 408 or 429 or >= 500)
            throw new CalDavException("暂时无法核对原日程。", true, DavTransport.RetryDelay(response));
        if (response.StatusCode != HttpStatusCode.OK || response.Headers.Contains("Schedule-Tag") ||
            response.Headers.ETag is not { IsWeak: false, Tag: not "*" } tag)
            throw new ChangeRejected("CONFLICT");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 128 * 1024) throw new ChangeRejected("UNSUPPORTED");
        var original = new UTF8Encoding(false, true).GetString(bytes);
        if (occurrenceKey != null)
        {
            var series = EventDocument.OccurrenceSet.TryRead(calendar, source, path, tag.ToString(), uid, original);
            return series?.Get(occurrenceKey) is { CanMoveSeries: true } itemInSeries
                ? itemInSeries with { Original = original }
                : throw new ChangeRejected("CONFLICT");
        }
        var item = EventDocument.Read(calendar, source, path, tag.ToString(), original);
        if (item.UniqueId != uid || !item.Editable) throw new ChangeRejected("CONFLICT");
        return item;
    }

    private async Task<DeliveryReceipt> DeleteVerifiedAsync(CloudCalendar target, RemoteItem latest, CancellationToken ct)
    {
        cache.Remove(DavTransport.Child(target.Address, latest.Id));
        try
        {
            using var response = await transport.DeleteAsync(target.Address, latest.Id, latest.Version, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new(Delivery.NotSent, RetryAfter: DavTransport.RetryDelay(response));
            if ((int)response.StatusCode is >= 300 and < 500 and not 408) return new(Delivery.Conflict);
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
                return new(Delivery.Uncertain);

            // A missing resource alone could mean a different writer or a vanished collection.
            // Require an acknowledged conditional DELETE and the same accessible calendar.
            using var read = await transport.ResourceAsync(target.Address, latest.Id, ct);
            if (read.StatusCode != HttpStatusCode.NotFound) return new(Delivery.Uncertain);
            var fresh = await DiscoverAsync(ct);
            if (fresh.Any(c => c.Id == target.Id && c.Name == target.Name && c.CanDelete))
                return new(Delivery.Verified);
        }
        catch (Exception)
        {
            // Never retry a possibly delivered deletion, including when the response was lost.
        }
        return new(Delivery.Uncertain);
    }

    public async Task<DeliveryReceipt> SaveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct = default)
    {
        var source = attempt.Target;
        var operation = attempt.Operation;
        var change = operation.Change;
        var desired = change.Data;
        var prior = attempt.Remote;
        if (change.WholeSeries && (change.Delete ||
            !change.StrictVersion || prior == null)) return new(Delivery.Conflict);
        if (change.MoveTo != null || attempt.Destination != null) return await MoveAsync(selection, attempt, ct);
        if (change.WholeSeries || prior?.Recurring == true || prior == null && desired.Options?.Repeat != null)
            return await SaveOccurrenceAsync(selection, attempt, ct);
        if (source.Kind != SourceKind.ICloud || operation.State != DispatchState.Sending ||
            operation.Id == Guid.Empty || change.ItemId == Guid.Empty || change.RequestId == Guid.Empty ||
            change.Data.SourceId != source.Id || change.Data.When == null ||
            change.Delete && (prior == null || !change.StrictVersion || change.Baseline != prior.Data ||
                desired != prior.Data || !EventDocument.CanDelete(prior)) ||
            change.ExpectedRevision < 0 || (change.ExpectedRevision == 0) != (prior == null))
            return new(Delivery.Conflict);
        CloudCalendar target;
        string path, uid, text;
        ItemData first;
        string? version = null;
        try
        {
            desired.Validate();
            // A creation already has an exact source binding, whether explicitly selected or
            // resolved from the default. Both the selected and freshly read target must allow it.
            if (!selection.Visible.Any(c => c.Id == source.Identity && c.Name == source.Name && c.CanWrite))
                return new(Delivery.Conflict);
            var fresh = await DiscoverAsync(ct);
            var bound = selection.Rebind(fresh);
            var calendar = bound.Visible.SingleOrDefault(c => c.Id == source.Identity);
            if (calendar == null || calendar.Name != source.Name || !calendar.CanWrite ||
                change.Delete && !calendar.CanDelete)
                return new(Delivery.Conflict);
            target = calendar;
            if (prior == null)
            {
                uid = operation.CreationUid;
                path = DavTransport.Child(target.Address, uid + ".ics").AbsolutePath;
                first = BeforeUploads(null, desired);
                text = EventDocument.Create(uid, first, DateTimeOffset.UtcNow);
            }
            else
            {
                if (prior.Data.SourceId != source.Id || prior.Recurring || !prior.Editable || !EventDocument.Strong(prior.Version) ||
                    string.IsNullOrWhiteSpace(prior.UniqueId)) return new(Delivery.Conflict);
                path = DavTransport.Child(target.Address, prior.Id).AbsolutePath;
                if (path != prior.Id) return new(Delivery.Conflict);
                uid = prior.UniqueId;
                var latest = await ReadOriginalAsync(target, source.Id, path, uid, ct);
                if (change.StrictVersion && (latest.Version != prior.Version || latest.Data != prior.Data))
                    return new(Delivery.Conflict, latest);
                if (change.Delete)
                {
                    if (latest.Original != prior.Original || !EventDocument.CanDelete(latest))
                        return new(Delivery.Conflict, latest);
                    ct.ThrowIfCancellationRequested();
                    return await DeleteVerifiedAsync(target, latest, ct);
                }
                var comparison = ItemMerge.Compare(change.Baseline ?? prior.Data, desired, latest.Data);
                if (comparison.HasConflict) return new(Delivery.Conflict, latest);
                desired = comparison.Resolve()!;
                if (desired == latest.Data) return new(Delivery.Verified, latest);
                first = BeforeUploads(latest.Data, desired);
                if (first == latest.Data)
                {
                    CheckUploadSize(first, desired, latest.Original!);
                    return await SaveFilesAsync(target, latest, desired,
                        () => ReadOriginalAsync(target, source.Id, path, uid, ct), false, ct);
                }
                text = EventDocument.Patch(latest, first, DateTimeOffset.UtcNow);
                version = latest.Version;
            }

            // Prove that the exact serialized change still projects to the approved fields before PUT.
            var probe = EventDocument.Read(target, source.Id, path, "\"local\"", text);
            CheckUploadSize(first, desired, text);
            if (!probe.Editable || probe.UniqueId != uid || probe.Data != first)
                return new(Delivery.Conflict);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            if (error is CalDavException { Retryable: true } unavailable)
                return new(Delivery.NotSent, RetryAfter: unavailable.RetryAfter);
            return new(error is OperationCanceledException or HttpRequestException ? Delivery.NotSent : Delivery.Conflict);
        }

        bool stale = false;
        try
        {
            using var response = await transport.ResourceAsync(target.Address, path, ct, text, version);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new(Delivery.NotSent, RetryAfter: DavTransport.RetryDelay(response));
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                if (prior == null) return new(Delivery.Conflict, RefusalStatus: (int)response.StatusCode);
                stale = true;
            }
            else if ((int)response.StatusCode is >= 300 and < 500 and not 408)
                return new(Delivery.Conflict, RefusalStatus: (int)response.StatusCode);
        }
        catch (Exception)
        {
            // The server may have saved the object. Only a GET can resolve that ambiguity.
        }

        cache.Remove(DavTransport.Child(target.Address, path));
        if (ct.IsCancellationRequested) return new(stale ? Delivery.Conflict : Delivery.Uncertain);
        try
        {
            var saved = await ReadOriginalAsync(target, source.Id, path, uid, ct);
            if (stale) return new(Delivery.Conflict, saved);
            if (saved.Data == first)
                return first == desired ? new(Delivery.Verified, saved) :
                    await SaveFilesAsync(target, saved, desired, () => ReadOriginalAsync(target, source.Id, path, uid, ct),
                        true, ct);
        }
        catch (Exception) { }
        return new(stale ? Delivery.Conflict : Delivery.Uncertain);
    }
}
