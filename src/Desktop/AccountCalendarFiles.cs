using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed partial class AccountWorkspace
{
    // A cancelled POST, failed GET or process exit can leave an otherwise
    // successful upload without a receipt. Recovery is exclusively read-only.
    internal async Task VerifyFilesAsync(ICloudSession session, CalendarSelection selected,
        CalendarSnapshot snapshot, CancellationToken ct)
    {
        foreach (var pending in Queue.Outstanding.Where(o => o.State == DispatchState.NeedsReview &&
            !o.Change.Delete && o.Change.MoveTo == null && o.Change.Data.Files.Any(f => f.Kind == EventFileKind.Upload)).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var change = pending.Change;
            if (Queue.Source(change.Data.SourceId) is not { Kind: SourceKind.ICloud } source ||
                selected.Visible.SingleOrDefault(c => c.Id == source.Identity && c.Name == source.Name) is not { } calendar)
                continue;
            var prior = Queue.Item(change.ItemId)?.Value.Link?.Base;
            var items = snapshot.ForSync(source);
            var candidate = prior == null
                ? items.FirstOrDefault(i => ICloudClient.IsCreationTarget(pending, i, calendar))
                : items.FirstOrDefault(i => i.UniqueId != null && i.UniqueId == prior.UniqueId && i.Version != prior.Version &&
                    (change.WholeSeries ? i.Id.Split('#')[0] == prior.Id.Split('#')[0] : i.Id == prior.Id));
            if (candidate is not { CanEditHere: true, UniqueId: { } uid }) continue;
            var saved = change.WholeSeries ? candidate.SeriesMaster : candidate.Data;
            var desired = change.Data;
            if (saved == null || (saved.WithFiles([]) != desired.WithFiles([]) && !Queue.HasConfirmedSeriesEdit(pending, candidate)) ||
                saved.Files.Count != desired.Files.Count ||
                desired.Files.Any(f => f.Kind != EventFileKind.Upload && !saved.Files.Contains(f))) continue;
            try
            {
                var attempt = new DeliveryAttempt(source, pending, prior);
                var removed = (change.Baseline?.Files ?? []).Except(desired.Files).Select(f => f.Key).ToHashSet();
                var extra = saved.Files.Except(desired.Files).ToList();
                if (extra.Any(f => f.Kind != EventFileKind.Managed || removed.Contains(f.Key))) continue;
                var proofs = new List<VerifiedUpload>();
                var read = candidate with { Data = saved };
                var contents = new Dictionary<string, byte[]>();
                foreach (var upload in desired.Files.Where(f => f.Kind == EventFileKind.Upload))
                {
                    var expected = upload.Bytes();
                    foreach (var file in extra.Where(upload.MatchesUpload).ToArray())
                    {
                        if (!contents.TryGetValue(file.Key, out var bytes))
                        {
                            bytes = await session.FileAsync(selected, source, read, file, ct);
                            ct.ThrowIfCancellationRequested();
                            contents.Add(file.Key, bytes);
                        }
                        if (!expected.AsSpan().SequenceEqual(bytes)) continue;
                        proofs.Add(VerifiedUpload.From(upload, file, bytes));
                        extra.Remove(file);
                        break;
                    }
                }
                if (extra.Count != 0 || Queue.Find(change.RequestId) != pending || Queue.Source(source.Id) != source) continue;
                if (change.WholeSeries)
                    Queue.FinishSeries(attempt, new(Delivery.Verified,
                        Series: new(candidate.Id.Split('#')[0], uid, candidate.Version, saved), Uploads: proofs));
                else Queue.FinishDelivery(attempt, new(Delivery.Verified, candidate, Uploads: proofs), DateTimeOffset.UtcNow);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException) && !App.IsStorageError(error))
            {
                ct.ThrowIfCancellationRequested();
                // Keep the journal and allow other events to refresh.
            }
        }
    }
}
