using System.Net;
using System.Text;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public sealed partial class ICloudClient
{
    public static EventFile CopyEventLink(EventFile link) => EventDocument.CopyLink(link);

    public async Task<byte[]> FileAsync(CalendarSelection selection, SourceBinding source, RemoteItem item, EventFile file,
        CancellationToken ct = default)
    {
        if (source.Kind != SourceKind.ICloud || item.Data.SourceId != source.Id ||
            item.UniqueId == null || !item.Data.Files.Contains(file) || !EventDocument.Strong(item.Version) ||
            !calendars.TryGetValue(source.Identity, out var owner) || owner.AccountKey != accountKey ||
            owner.Name != source.Name || !selection.Visible.Any(c => c.Id == owner.Id && c.Address == owner.Address))
            throw new ChangeRejected("TARGET_REQUIRED");
        var path = item.Id.Split('#')[0];
        if (DavTransport.Child(owner.Address, path).AbsolutePath != path) throw new ChangeRejected("CONFLICT");
        using var read = await transport.ResourceAsync(owner.Address, path, ct);
        if (read.StatusCode != HttpStatusCode.OK || read.Headers.ETag?.ToString() != item.Version)
            throw new ChangeRejected("CONFLICT");
        var bytes = await read.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length > 128 * 1024) throw new ChangeRejected("UNSUPPORTED");
        var raw = new UTF8Encoding(false, true).GetString(bytes);
        if (item.Recurring ? EventDocument.SeriesUid(raw) != item.UniqueId :
            EventDocument.Read(owner, source.Id, path, item.Version, raw) is not { } original ||
            original.UniqueId != item.UniqueId || !original.Data.Files.Contains(file)) throw new ChangeRejected("CONFLICT");
        return await transport.DownloadAsync(EventDocument.LocateFile(item with { Original = raw }, file), ct);
    }

    // The first PUT preserves all managed properties. External links and
    // inline data can only be retained verbatim or explicitly removed.
    private static ItemData BeforeUploads(ItemData? current, ItemData desired)
    {
        var old = current?.Files ?? [];
        foreach (var file in desired.Files)
        {
            if (file.Kind != EventFileKind.Upload)
            {
                if (!old.Contains(file) && (current != null || file.Kind != EventFileKind.Link ||
                    file != EventDocument.CopyLink(file))) throw new ChangeRejected("CONFLICT");
                continue;
            }
            if (old.Any(f => f.Key == file.Key) || file.Replaces != null &&
                !old.Any(f => f.Kind == EventFileKind.Managed && f.Key == file.Replaces))
                throw new ChangeRejected("CONFLICT");
            _ = file.Bytes(); // reject malformed drafts before any remote write
        }
        if (current == null) return desired.WithFiles(desired.Files.Where(f => f.Kind == EventFileKind.Link));
        return desired.WithFiles(old.Where(f => f.Kind == EventFileKind.Managed || desired.Files.Contains(f)));
    }

    private static void CheckUploadSize(ItemData first, ItemData desired, string text)
    {
        var additions = desired.Files.Where(f => f.Kind == EventFileKind.Upload).ToArray();
        if (additions.Length == 0) return;
        // Replacements must fit alongside the old version until verified.
        if (first.Files.Count + additions.Length > EventFiles.Limit ||
            first.Files.Where(f => f.Kind == EventFileKind.Managed).Sum(f => f.Size ?? 0) +
                additions.Sum(f => f.Size ?? 0) + Encoding.UTF8.GetByteCount(text) >= EventFiles.MaxBytes)
            throw new ChangeRejected("INVALID_INPUT");
    }

    // Some CalDAV providers reject attachment-update and return neither
    // Cal-Managed-ID nor ETag for add. Identify only the exact single delta on
    // the original resource, then download it before unlinking an old file.
    private async Task<DeliveryReceipt> SaveFilesAsync(CloudCalendar target, RemoteItem current, ItemData desired,
        Func<Task<RemoteItem>> reload, bool changed, CancellationToken ct, string? rid = null)
    {
        var proofs = new List<VerifiedUpload>();
        var path = current.Id.Split('#')[0];
        var removals = current.Data.Files.Except(desired.Files).ToArray();
        if (removals.Any(f => f.Kind != EventFileKind.Managed)) return new(Delivery.Uncertain);
        try
        {
            foreach (var file in desired.Files.Where(f => f.Kind == EventFileKind.Upload).Concat(removals))
            {
                bool adding = file.Kind == EventFileKind.Upload;
                string? managedId = adding ? null : EventDocument.LocateFile(current, file).ManagedId;
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var reply = await transport.ChangeAttachmentAsync(target.Address, path, current.Version,
                        adding ? file : null, managedId, ct, rid);
                    if (reply.StatusCode == HttpStatusCode.TooManyRequests && !changed)
                        return new(Delivery.NotSent, RetryAfter: DavTransport.RetryDelay(reply));
                    if ((int)reply.StatusCode is >= 300 and < 500 and not 408)
                        return new(changed ? Delivery.Uncertain : Delivery.Conflict);
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
                {
                    // A lost response is not evidence of failure. Check once,
                    // without ever replaying an unconfirmed POST.
                }
                var next = await reload();
                if (next.Id != current.Id || next.UniqueId != current.UniqueId || next.Version == current.Version ||
                    next.Data.WithFiles([]) != current.Data.WithFiles([])) return new(Delivery.Uncertain);
                if (adding)
                {
                    var delta = next.Data.Files.Except(current.Data.Files).ToArray();
                    if (delta is not [var uploaded] || uploaded.Kind != EventFileKind.Managed ||
                        next.Data.Files.Count != current.Data.Files.Count + 1 ||
                        uploaded.Name != DavTransport.TransferName(file) || uploaded.Size != file.Size)
                        return new(Delivery.Uncertain);
                    var bytes = await transport.DownloadAsync(EventDocument.LocateFile(next, uploaded), ct);
                    if (!bytes.AsSpan().SequenceEqual(file.Bytes())) return new(Delivery.Uncertain);
                    if (uploaded.Name != file.Name)
                    {
                        var text = EventDocument.RenameUploaded(next, uploaded, file.Name);
                        using var rename = await transport.ResourceAsync(target.Address, path, ct, text, next.Version);
                        if (!rename.IsSuccessStatusCode) return new(Delivery.Uncertain);
                        var revised = await reload();
                        var corrected = uploaded with { Name = file.Name };
                        if (revised.Id != next.Id || revised.UniqueId != next.UniqueId || revised.Version == next.Version ||
                            revised.Data != next.Data.WithFiles(next.Data.Files.Select(f => f == uploaded ? corrected : f)))
                            return new(Delivery.Uncertain);
                        next = revised;
                        uploaded = corrected;
                        bytes = await transport.DownloadAsync(EventDocument.LocateFile(next, uploaded), ct);
                    }
                    proofs.Add(VerifiedUpload.From(file, uploaded, bytes));
                }
                else if (next.Data != current.Data.WithFiles(current.Data.Files.Except([file])))
                    return new(Delivery.Uncertain);
                current = next;
                changed = true;
            }
            return new(Delivery.Verified, current, Uploads: proofs.Count == 0 ? null : proofs);
        }
        catch (Exception) { return new(Delivery.Uncertain); }
        finally { cache.Remove(DavTransport.Child(target.Address, path)); }
    }
}
