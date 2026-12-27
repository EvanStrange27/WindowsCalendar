using System.Net;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed partial class ICloudClient
{
    private static Uri MoveAddress(CloudCalendar target, Operation op) =>
        DavTransport.Child(target.Address, $"wcal-move-{op.Id:N}.ics");

    public static bool MatchesMove(CloudCalendar target, Operation op, RemoteItem old, RemoteItem item) =>
        op.Change.MoveTo == item.Data.SourceId && item.Id == MoveAddress(target, op).AbsolutePath &&
        item.UniqueId == old.UniqueId && item.Data == (old.Data with { SourceId = item.Data.SourceId }) &&
        EventDocument.CanDelete(item);

    private async Task<DeliveryReceipt> MoveAsync(CalendarSelection selection, DeliveryAttempt attempt, CancellationToken ct)
    {
        var source = attempt.Target;
        var op = attempt.Operation;
        var change = op.Change;
        if (op.State != DispatchState.Sending || op.Id == Guid.Empty || change.Delete || !change.StrictVersion ||
            change.ExpectedRevision <= 0 || change.ItemId == Guid.Empty || change.RequestId == Guid.Empty ||
            source.Kind != SourceKind.ICloud || attempt.Destination is not { Kind: SourceKind.ICloud } destination ||
            change.MoveTo != destination.Id || change.Data.SourceId != source.Id || destination.Id == source.Id ||
            attempt.Remote is not { UniqueId: { Length: > 0 } uid } prior || prior.Data != change.Data ||
            change.Baseline != change.Data || !EventDocument.Strong(prior.Version) || !EventDocument.CanDelete(prior))
            return new(Delivery.Conflict);

        bool Check(CalendarSelection scope, out CloudCalendar from, out CloudCalendar to)
        {
            from = scope.Visible.SingleOrDefault(c => c.Id == source.Identity && c.Name == source.Name)!;
            to = scope.Visible.SingleOrDefault(c => c.Id == destination.Identity && c.Name == destination.Name)!;
            return from != null && to != null && from.AccountKey == accountKey && from.CanMoveTo(to);
        }

        CloudCalendar from, to;
        Uri oldPath, newPath;
        try
        {
            if (!Check(selection, out _, out _) ||
                !Check(selection.Rebind(await DiscoverAsync(ct)), out from, out to)) return new(Delivery.Conflict);
            oldPath = DavTransport.Child(from.Address, prior.Id);
            newPath = MoveAddress(to, op);
            if (oldPath.AbsolutePath != prior.Id) return new(Delivery.Conflict);
            var current = await ReadOriginalAsync(from, source.Id, prior.Id, uid, ct, deleting: true);
            if (current != prior || !EventDocument.CanDelete(current)) return new(Delivery.Conflict);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) { return new(Delivery.NotSent); }

        // Only an explicit lack of MOVE support allows a second strategy. A timeout,
        // conflict or authorization failure must never cause another submission.
        try
        {
            using var response = await transport.MoveAsync(from.Address, prior.Id, to.Address,
                newPath.AbsolutePath, prior.Version, ct);
            if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                // Revalidate the original before copying, and preserve the complete iCalendar
                // document. No field projection, generated UID, overwrite or compensating delete.
                if (!Check(selection.Rebind(await DiscoverAsync(ct)), out _, out _) ||
                    await ReadOriginalAsync(from, source.Id, prior.Id, uid, ct, deleting: true) != prior)
                    return new(Delivery.Conflict);
                using var put = await transport.ResourceAsync(to.Address, newPath.AbsolutePath, ct, prior.Original!);
                if ((int)put.StatusCode is >= 400 and < 500 and not 408) return new(Delivery.Conflict);
                if (put.StatusCode != HttpStatusCode.Created) return new(Delivery.Uncertain);
                if (!Check(selection.Rebind(await DiscoverAsync(ct)), out _, out _)) return new(Delivery.Uncertain);
                var copy = await ReadOriginalAsync(to, destination.Id, newPath.AbsolutePath, uid, ct, deleting: true);
                if (!MatchesMove(to, op, prior, copy) ||
                    copy.Original?.ReplaceLineEndings() != prior.Original?.ReplaceLineEndings() ||
                    put.Headers.ETag is { } tag && tag.ToString() != copy.Version ||
                    await ReadOriginalAsync(from, source.Id, prior.Id, uid, ct, deleting: true) != prior)
                    return new(Delivery.Uncertain);
                ct.ThrowIfCancellationRequested();
                using var remove = await transport.DeleteAsync(from.Address, prior.Id, prior.Version, ct,
                    newPath, copy.Version);
                if (remove.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
                    return new(Delivery.Uncertain);
            }
            else if ((int)response.StatusCode is >= 300 and < 500 and not 408) return new(Delivery.Conflict);
        }
        catch (Exception) { }
        finally { cache.Remove(oldPath); cache.Remove(newPath); }
        try
        {
            var moved = await ReadOriginalAsync(to, destination.Id, newPath.AbsolutePath, uid, ct, deleting: true);
            using var old = await transport.ResourceAsync(from.Address, prior.Id, ct);
            if (old.StatusCode == HttpStatusCode.NotFound && MatchesMove(to, op, prior, moved) &&
                Check(selection.Rebind(await DiscoverAsync(ct)), out _, out _))
                return new(Delivery.Verified, moved);
        }
        catch (Exception) { }
        return new(Delivery.Uncertain);
    }
}
