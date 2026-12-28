using System.Net;
using System.Text;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed partial class ICloudClient
{
    // Conditional PUT of the original series document, never a PUT or DELETE of an expanded row.
    private async Task<DeliveryReceipt> SaveOccurrenceAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct)
    {
        var op = attempt.Operation;
        var source = attempt.Target;
        var change = op.Change;
        var prior = attempt.Remote;
        if (source.Kind != SourceKind.ICloud || op.State != DispatchState.Sending ||
            op.Id == Guid.Empty || change.ItemId == Guid.Empty || change.RequestId == Guid.Empty ||
            change.Data.SourceId != source.Id || change.Data.When == null || change.Data.Options?.Repeat == null ||
            change.ExpectedRevision < 0 || (change.ExpectedRevision == 0) != (prior == null) ||
            prior != null && (prior is not { CanEditHere: true, UniqueId.Length: > 0 } ||
                (!prior.Recurring && !change.WholeSeries || prior.Recurring && prior.OccurrenceKey == null) ||
                (change.WholeSeries ? prior.SeriesMaster ?? prior.Data : prior.Data) != change.Baseline ||
                prior.Data.SourceId != source.Id || !EventDocument.Strong(prior.Version)) ||
            change.Delete && (prior == null || !change.StrictVersion || change.Data != prior.Data))
            return new(Delivery.Conflict);
        bool sent = false;
        Uri? address = null;
        try
        {
            change.Data.Validate();
            bool Permitted(CloudCalendar c) => c.Id == source.Identity && c.AccountKey == accountKey &&
                c.Name == source.Name && c.CanWrite && (!change.Delete || c.CanDelete);
            if (!selection.Visible.Any(Permitted) ||
                selection.Rebind(await DiscoverAsync(ct)).Visible.SingleOrDefault(Permitted) is not { } calendar)
                return new(Delivery.Conflict);
            string uid = prior?.UniqueId ?? CreationUid(op);
            string key = prior?.OccurrenceKey ?? EventDocument.StartKey(change.Data.When);
            string path = prior == null ? DavTransport.Child(calendar.Address, uid + ".ics").AbsolutePath :
                prior.Id.Split('#')[0];
            address = DavTransport.Child(calendar.Address, path);
            if (path != address.AbsolutePath || prior != null && prior.Id != path + (prior.Recurring ? "#" + key : ""))
                return new(Delivery.Conflict);

            async Task<EventDocument.OccurrenceSet> Fetch()
            {
                using var read = await transport.ResourceAsync(calendar.Address, path, ct);
                if (read.StatusCode != HttpStatusCode.OK || read.Headers.Contains("Schedule-Tag") ||
                    read.Headers.ETag is not { IsWeak: false } tag) throw new ChangeRejected("CONFLICT");
                var bytes = await read.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length > 128 * 1024) throw new ChangeRejected("UNSUPPORTED");
                return EventDocument.OccurrenceSet.TryRead(calendar, source.Id, path, tag.ToString(), uid,
                    new UTF8Encoding(false, true).GetString(bytes)) ?? throw new ChangeRejected("CONFLICT");
            }
            string body;
            var first = BeforeUploads(change.Baseline, change.Data);
            EventDocument.OccurrenceSet? current = null;
            if (prior == null) body = EventDocument.CreateSeries(uid, first, DateTimeOffset.UtcNow);
            else if (change.WholeSeries && !prior.Recurring)
            {
                var original = await ReadOriginalAsync(calendar, source.Id, path, uid, ct);
                if (original != prior) return new(Delivery.Conflict);
                body = EventDocument.AddRule(original, first, DateTimeOffset.UtcNow);
            }
            else
            {
                current = await Fetch();
                var latest = current.Get(key);
                if (latest != prior) return new(Delivery.Conflict, latest);
                body = change.WholeSeries ? current.ChangeMaster(first, DateTimeOffset.UtcNow) :
                    current.Change(key, change.Delete ? null : first, DateTimeOffset.UtcNow);
            }
            CheckUploadSize(first, change.Data, body);
            bool Matches(EventDocument.OccurrenceSet? set) => set != null &&
                (change.WholeSeries ? set.Master == first && (current == null || set.PreservesExceptions(current)) :
                 change.Delete ? set.Excludes(key) : set.Get(key)?.Data == first);
            if (!Matches(EventDocument.OccurrenceSet.TryRead(calendar, source.Id, path, "\"probe\"", uid, body)))
                return new(Delivery.Conflict);
            ct.ThrowIfCancellationRequested();
            sent = true;
            bool refused = false;
            try
            {
                using var put = await transport.ResourceAsync(calendar.Address, path, ct, body, prior?.Version);
                if (put.StatusCode == HttpStatusCode.PreconditionFailed) refused = true;
                else if ((int)put.StatusCode is >= 300 and < 500 and not 408) return new(Delivery.Conflict);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            if (refused && prior == null) return new(Delivery.Conflict);
            var saved = await Fetch();
            if (refused) return new(Delivery.Conflict, saved.Get(key));
            if (!Matches(saved) || saved.Proof.Version == prior?.Version) return new(Delivery.Uncertain);
            IReadOnlyList<VerifiedUpload>? uploads = null;
            if (first != change.Data)
            {
                string? fileKey = change.WholeSeries || prior == null ? null : key;
                async Task<RemoteItem> Reload()
                {
                    var next = await Fetch();
                    if (!next.SameOtherFiles(saved, fileKey)) throw new ChangeRejected("CONFLICT");
                    saved = next;
                    return next.WithFileSource(fileKey);
                }
                var receipt = await SaveFilesAsync(calendar, saved.WithFileSource(fileKey), change.Data,
                    Reload, true, ct, saved.FileRid(fileKey));
                if (receipt.Result != Delivery.Verified) return receipt;
                uploads = receipt.Uploads;
            }
            return change.WholeSeries ? new(Delivery.Verified, Series: saved.Proof, Uploads: uploads) :
                new(Delivery.Verified, change.Delete ? null : saved.Get(key), Uploads: uploads);
        }
        catch (Exception ex)
        {
            if (sent) return new(Delivery.Uncertain);
            return new(ex is HttpRequestException or OperationCanceledException ? Delivery.NotSent : Delivery.Conflict);
        }
        finally { if (sent && address != null) cache.Remove(address); }
    }
}
