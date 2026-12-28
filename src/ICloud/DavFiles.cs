using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

internal sealed partial class DavTransport
{
    private readonly HttpClient files;

    // A managed link is already signed. Never send the calendar Basic header,
    // cookies, or any caller-supplied URL to the file service.
    internal static bool Gateway(Uri root, Uri address)
    {
        var region = root.IdnHost.EndsWith(".cn", StringComparison.Ordinal) ? ".cn" : "";
        return address.IsAbsoluteUri && address.Scheme == "https" && address.IsDefaultPort &&
            address.UserInfo.Length == 0 && address.IdnHost == "gateway.icloud.com" + region &&
            address.Fragment.Length == 0 && address.Query.Length == 0 &&
            address.Segments is ["/", "caldav/", _, "attach/", _, _, _] &&
            !address.AbsolutePath.EndsWith('/') && !address.OriginalString.Contains('\\') &&
            !Regex.IsMatch(address.AbsolutePath, @"%(?:00|0[dDaA]|5[cC])");
    }

    internal async Task<byte[]> DownloadAsync(EventDocument.Attachment attachment, CancellationToken ct)
    {
        if (attachment.File.Kind == EventFileKind.Inline) return attachment.File.Bytes();
        if (attachment is not { ManagedId: not null, Address: { } url, File.Kind: EventFileKind.Managed } ||
            !Gateway(Root, url) || attachment.File.Size is > EventFiles.MaxBytes)
            throw new CalDavException("无法确认附件下载地址或大小。");
        using var result = await files.GetAsync(url, ct).ConfigureAwait(false);
        if (result.StatusCode != HttpStatusCode.OK)
            throw new CalDavException("附件已更改或暂时无法下载。");
        var data = await result.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (data.Length > EventFiles.MaxBytes || attachment.File.Size is { } size && data.Length != size)
            throw new CalDavException("附件大小与日程记录不符。");
        return data;
    }

    internal static string TransferName(EventFile upload)
    {
        if (upload.Name.All(c => char.IsAscii(c) && c is not (';' or ',' or '%' or '^'))) return upload.Name;
        // Some gateways ignore filename* and store UTF-8 octets as Latin-1.
        // A temporary ASCII name is replaced in the versioned iCalendar data.
        var ext = Path.GetExtension(upload.Name);
        return "file-" + upload.Key + (ext.Length <= 16 && ext.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') ? ext : "");
    }

    internal async Task<HttpResponseMessage> ChangeAttachmentAsync(Uri collection, string path, string version,
        EventFile? upload, string? managedId, CancellationToken ct, string? occurrence = null)
    {
        if (!EventDocument.Strong(version) || upload == null && managedId == null ||
            managedId != null && !Regex.IsMatch(managedId, @"\A[a-zA-Z0-9_.+-]{1,256}\z") ||
            occurrence != null && !Regex.IsMatch(occurrence, @"\A(?:M|[0-9]{8}(?:T[0-9]{6}Z?)?)\z"))
            throw new ChangeRejected("CONFLICT");
        var member = Child(Resolve(Root, collection.AbsoluteUri), path);
        var action = upload == null ? "remove" : managedId == null ? "add" : "update";
        var query = "?action=attachment-" + action;
        if (managedId != null) query += "&managed-id=" + Uri.EscapeDataString(managedId);
        if (occurrence != null) query += "&rid=" + occurrence;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(member, query));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(version));
        request.Headers.UserAgent.ParseAdd("WindowsCalendar/" + typeof(ICloudClient).Assembly.GetName().Version!.ToString(3));
        request.Headers.Add("Prefer", "return=representation");
        if (upload != null)
        {
            if (upload.Kind != EventFileKind.Upload || !EventFile.ValidName(upload.Name) ||
                !EventFile.ValidType(upload.MediaType)) throw new ChangeRejected("INVALID_INPUT");
            var data = upload.Bytes();
            request.Content = new ByteArrayContent(data);
            request.Content.Headers.ContentLength = data.Length;
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(upload.MediaType);
            // iCloud requires the HTTP Content-MD5 transport checksum. Integrity
            // of the stored object is checked separately by byte-for-byte readback.
            request.Content.Headers.ContentMD5 = MD5.HashData(data);
            request.Content.Headers.TryAddWithoutValidation("Content-Disposition", "attachment; filename=\"" +
                TransferName(upload) + "\"");
        }
        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }
}
