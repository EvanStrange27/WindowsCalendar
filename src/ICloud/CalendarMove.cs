using System.Net;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed partial class ICloudClient
{
    private static Uri MoveAddress(CloudCalendar target, Operation op) =>
        DavTransport.Child(target.Address, $"wcal-move-{op.Id:N}.ics");

    // A native iCloud MOVE can keep the original member name despite Destination.
    // Never use this alternative for a copy/delete, another owner or a series.
    // A range query alone cannot distinguish a missing resource from a rescheduled one.
    public async Task<RemoteItem?> ReadRetainedMoveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct)
    {
        var change = attempt.Operation.Change;
        if (attempt.Operation.State is not (DispatchState.Sending or DispatchState.NeedsReview) ||
            change.WholeSeries || change.Delete || !change.StrictVersion || change.ExpectedRevision <= 0 ||
            attempt.Remote is not { UniqueId.Length: > 0 } prior || !EventDocument.CanDelete(prior) ||
            !EventDocument.Strong(prior.Version) || prior.Data != change.Data || change.Baseline != change.Data ||
            attempt.Target.Id != change.Data.SourceId || attempt.Destination is not { } dest || change.MoveTo != dest.Id ||
            !Bound(attempt.Target, out var from) || !Bound(dest, out var to) || !from.CanMoveTo(to)) return null;

        var old = DavTransport.Child(from.Address, prior.Id);
        if (old.AbsolutePath != prior.Id) return null;
        var path = DavTransport.Child(to.Address, old.Segments[^1]).AbsolutePath;
        using var missing = await transport.ResourceAsync(from.Address, prior.Id, ct);
        if (missing.StatusCode != HttpStatusCode.NotFound) return null;
        var item = await ReadOriginalAsync(to, dest.Id, path, prior.UniqueId, ct);
        return item.Data == (prior.Data with { SourceId = dest.Id }) && EventDocument.CanDelete(item) ? item : null;

        bool Bound(SourceBinding binding, out CloudCalendar calendar)
        {
            calendar = calendars.GetValueOrDefault(binding.Identity)!;
            var selected = selection.Visible.SingleOrDefault(c => c.Id == binding.Identity);
            return binding.Kind == SourceKind.ICloud && calendar != null && calendar.AccountKey == accountKey &&
                calendar.Name == binding.Name && selected?.Address == calendar.Address && selected.AccountKey == accountKey;
        }
    }

    public static bool MatchesMove(CloudCalendar target, Operation op, RemoteItem old, RemoteItem item) =>
        op.Change.MoveTo == item.Data.SourceId && item.UniqueId == old.UniqueId && EventDocument.Strong(item.Version) &&
        (op.Change.WholeSeries
            ? op.Change.Data == old.SeriesMaster && op.Change.Baseline == op.Change.Data &&
                item.Id == MoveAddress(target, op).AbsolutePath + "#" + old.OccurrenceKey &&
                old.MatchesSeriesCopy(item, item.Data.SourceId)
            : item.Id == MoveAddress(target, op).AbsolutePath &&
                item.Data == (old.Data with { SourceId = item.Data.SourceId }) && EventDocument.CanDelete(item));

    internal async Task<DeliveryReceipt> MoveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct, ICloudClient? receiver = null)
    {
        var sink = receiver ?? this;
        bool crossAccount = sink != this;
        async Task<CalendarSelection> Refresh()
        {
            var catalogs = await DiscoverAsync(ct);
            if (crossAccount) catalogs = [.. catalogs, .. await sink.DiscoverAsync(ct)];
            // Verify exactly the two requested owners. A third account's default is unrelated.
            var pair = selection.Visible.Where(c => c.Id == attempt.Target.Identity || c.Id == attempt.Destination?.Identity);
            return new CalendarSelection(pair).Rebind(catalogs);
        }
        var source = attempt.Target;
        var op = attempt.Operation;
        var change = op.Change;
        if (op.State != DispatchState.Sending || op.Id == Guid.Empty || change.Delete || !change.StrictVersion ||
            change.ExpectedRevision <= 0 || change.ItemId == Guid.Empty || change.RequestId == Guid.Empty ||
            source.Kind != SourceKind.ICloud || attempt.Destination is not { Kind: SourceKind.ICloud } destination ||
            change.MoveTo != destination.Id || change.Data.SourceId != source.Id || destination.Id == source.Id ||
            attempt.Remote is not { UniqueId: { Length: > 0 } uid } prior ||
            change.Baseline != change.Data || !EventDocument.Strong(prior.Version) ||
            (change.WholeSeries ? !prior.CanMoveSeries || prior.SeriesMaster != change.Data || prior.Data.SourceId != source.Id
                : prior.Data != change.Data || !EventDocument.CanDelete(prior)))
            return new(Delivery.Conflict);

        bool Check(CalendarSelection scope, out CloudCalendar from, out CloudCalendar to)
        {
            from = scope.Visible.SingleOrDefault(c => c.Id == source.Identity && c.Name == source.Name)!;
            to = scope.Visible.SingleOrDefault(c => c.Id == destination.Identity && c.Name == destination.Name)!;
            return from != null && to != null && from.AccountKey == accountKey && to.AccountKey == sink.accountKey &&
                (from.AccountKey != to.AccountKey) == crossAccount && from.CanMoveTo(to);
        }

        // Occurrence IDs include a fragment identifying the selected slot. All
        // HTTP conditions and writes must address the enclosing resource instead.
        var key = change.WholeSeries ? prior.OccurrenceKey : null;
        var path = prior.Id.Split('#')[0];
        if (prior.Id != path + (key == null ? "" : "#" + key)) return new(Delivery.Conflict);
        CloudCalendar from, to;
        RemoteItem original;
        Uri oldPath, newPath;
        try
        {
            if (!Check(selection, out _, out _) ||
                !Check(await Refresh(), out from, out to)) return new(Delivery.Conflict);
            oldPath = DavTransport.Child(from.Address, path);
            newPath = MoveAddress(to, op);
            if (oldPath.AbsolutePath != path) return new(Delivery.Conflict);
            original = await ReadOriginalAsync(from, source.Id, path, uid, ct, key);
            if ((key == null ? original : original with { Original = null }) != prior || original.Original == null)
                return new(Delivery.Conflict);
            ct.ThrowIfCancellationRequested();
        }
        catch (ChangeRejected) { return new(Delivery.Conflict); }
        catch (Exception) { return new(Delivery.NotSent); }

        // Never send a cross-account URL, credential or conditional header to the other
        // owner. Only an explicit refusal of MOVE permits a fallback for a single owner.
        bool nativeMove = !crossAccount;
        try
        {
            using var response = crossAccount ? null : await transport.MoveAsync(from.Address, path, to.Address,
                newPath.AbsolutePath, prior.Version, ct);
            if (response == null || response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                nativeMove = false;
                // Revalidate the original before copying, and preserve the complete iCalendar
                // document. No field projection, generated UID, overwrite or compensating delete.
                if (EventDocument.Lines(original.Original).Any(l => l.Name == "ATTACH" &&
                    EventDocument.ParseAttachment(l)?.ManagedId != null)) return new(Delivery.Conflict);
                if (!Check(await Refresh(), out _, out _) ||
                    await ReadOriginalAsync(from, source.Id, path, uid, ct, key) != original)
                    return new(Delivery.Conflict);
                using var put = await sink.transport.ResourceAsync(to.Address, newPath.AbsolutePath, ct, original.Original);
                if ((int)put.StatusCode is >= 400 and < 500 and not 408) return new(Delivery.Conflict);
                if (put.StatusCode != HttpStatusCode.Created) return new(Delivery.Uncertain);
                if (!Check(await Refresh(), out _, out _)) return new(Delivery.Uncertain);
                var copy = await sink.ReadOriginalAsync(to, destination.Id, newPath.AbsolutePath, uid, ct, key);
                if (!MatchesMove(to, op, prior, copy) ||
                    copy.Original?.ReplaceLineEndings() != original.Original.ReplaceLineEndings() ||
                    put.Headers.ETag is { } tag && tag.ToString() != copy.Version ||
                    await ReadOriginalAsync(from, source.Id, path, uid, ct, key) != original)
                    return new(Delivery.Uncertain);
                // WebDAV cannot atomically test a resource on a different server.
                // Re-read that exact destination immediately before the conditional delete.
                if (crossAccount && await sink.ReadOriginalAsync(to, destination.Id, newPath.AbsolutePath,
                    uid, ct, key) != copy) return new(Delivery.Uncertain);
                ct.ThrowIfCancellationRequested();
                using var remove = await transport.DeleteAsync(from.Address, path, prior.Version, ct,
                    crossAccount ? null : newPath, crossAccount ? null : copy.Version);
                if (remove.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
                    return new(Delivery.Uncertain);
            }
            else if ((int)response.StatusCode is >= 300 and < 500 and not 408) return new(Delivery.Conflict);
        }
        catch (Exception) { }
        finally { cache.Remove(oldPath); sink.cache.Remove(newPath); }
        try
        {
            var moved = await sink.ReadOriginalAsync(to, destination.Id, newPath.AbsolutePath, uid, ct, key);
            using var old = await transport.ResourceAsync(from.Address, path, ct);
            if (old.StatusCode == HttpStatusCode.NotFound && MatchesMove(to, op, prior, moved) &&
                Check(await Refresh(), out _, out _))
                return new(Delivery.Verified, key == null ? moved : moved with { Original = null });
        }
        catch (ChangeRejected ex) when (ex.Code == "NOT_FOUND" && nativeMove && key == null && !ct.IsCancellationRequested)
        {
            try
            {
                if (await ReadRetainedMoveAsync(selection, attempt, ct) is { } retained &&
                    Check(await Refresh(), out _, out _)) return new(Delivery.Verified, retained);
            }
            catch (Exception) { }
        }
        catch (Exception) { }
        return new(Delivery.Uncertain);
    }
}
