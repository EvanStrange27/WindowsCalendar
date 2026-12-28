using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class EventAttachmentChecks
{
    // No Internet access. The DAV member and signed download have separate
    // transports in production and deliberately different auth requirements.
    private sealed class FileServer : HttpMessageHandler
    {
        internal readonly FakeServer Dav = new() { OnlyStored = true };
        private readonly HttpMessageInvoker dav;
        private readonly Dictionary<Uri, byte[]> data = [];
        internal int Posts, Reads, Unsafe;
        internal bool Corrupt, LoseResponse;
        internal HttpStatusCode? Refuse;
        internal FileServer() => dav = new(Dav);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var uri = r.RequestUri!;
            if (uri.Host == "gateway.icloud.com")
            {
                if (r.Headers.Authorization != null || r.Headers.Contains("Cookie") || r.Method != HttpMethod.Get)
                    Unsafe++;
                Reads++;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Corrupt ? [1, 2, 3] : data[uri]) };
            }
            if (r.Method != HttpMethod.Post) return await dav.SendAsync(r, ct);
            Posts++;
            if (r.Headers.Authorization?.Scheme != "Basic" || uri.GetLeftPart(UriPartial.Path) != Dav.Address?.AbsoluteUri ||
                r.Headers.IfMatch.Single().ToString() != Dav.Tag) Unsafe++;
            if (Refuse != null) return new(Refuse.Value);
            var body = Dav.Stored!;
            var lines = EventDocument.Lines(body).ToArray();
            var id = "unit-" + Posts;
            var rid = uri.Query.Split("&rid=").ElementAtOrDefault(1);
            if (uri.Query.StartsWith("?action=attachment-add"))
            {
                var bytes = await r.Content!.ReadAsByteArrayAsync(ct);
                var headers = r.Content.Headers;
                if (!headers.ContentMD5!.AsSpan().SequenceEqual(MD5.HashData(bytes))) Unsafe++;
                var name = headers.ContentDisposition!.FileName!.Trim('"');
                var location = new Uri($"https://gateway.icloud.com/caldav/member/attach/{id}/file/key");
                data.Add(location, bytes);
                var line = EventDocument.Fold($"ATTACH;FMTTYPE={headers.ContentType};FILENAME=\"{name}\";" +
                    $"MANAGED-ID={id};SIZE={bytes.Length}:{location}");
                var anchor = rid == null ? "BEGIN:VEVENT" : "RECURRENCE-ID:" + rid;
                if (!body.Contains(anchor)) throw new InvalidOperationException("Incorrect recurrence");
                Dav.Stored = body.Replace(anchor + "\r\n", anchor + "\r\n" + line + "\r\n");
            }
            else
            {
                if (r.Content != null || !uri.Query.StartsWith("?action=attachment-remove&managed-id=")) Unsafe++;
                var remove = uri.Query.Split("managed-id=")[1].Split('&')[0];
                var line = lines.Single(l => EventDocument.ParseAttachment(l)?.ManagedId == remove);
                Dav.Stored = body.Replace(line.Raw + "\r\n", "");
            }
            Dav.Tag = $"\"post{Posts}\"";
            if (LoseResponse) throw new HttpRequestException("Lost response");
            return new(HttpStatusCode.OK);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) dav.Dispose();
            base.Dispose(disposing);
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        using var server = new FileServer();
        using var client = new ICloudClient("test", "test", false, server);
        var calendar = CalendarSelection.SuggestDefault(await client.DiscoverAsync())!;
        var source = new SourceBinding("local", SourceKind.ICloud, calendar.Id, calendar.Name);
        var selection = new CalendarSelection([calendar]);
        var date = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var sample = new ItemData(source.Id, "附件示例", When: new(date, date.AddHours(1), "UTC"));
        var text = EventDocument.Create("example", sample, date);
        RemoteItem Parse(string line) => EventDocument.Read(calendar, source.Id, "/item", "\"1\"",
            text.Replace("END:VEVENT", line + "\r\nEND:VEVENT"));
        const string inline = "ATTACH;ENCODING=BASE64;VALUE=BINARY;FILENAME=\"样本;1.txt\";FMTTYPE=text/plain:SG\r\n k=";
        var item = Parse(inline);
        check(item.Editable && item.Data.Files.Single() is { Name: "样本;1.txt", Size: 2 } embedded &&
            "Hi"u8.SequenceEqual(embedded.Bytes()) && EventDocument.CanDelete(item), "Folded inline attachment");
        var patch = EventDocument.Patch(item, item.Data with { Title = "新标题" }, date);
        check(patch.Contains(inline) && EventDocument.Read(calendar, source.Id, "/item", "\"2\"", patch).Data.Files.Count == 1,
            "Preserve a physical ATTACH when patching another field");
        check(!EventDocument.Patch(item, sample, date).Contains("ATTACH"), "Explicit inline removal");
        check(Parse("ATTACH:https://example.org/asset").Data.Files.Single().Kind == EventFileKind.Link &&
            !Parse("ATTACH:file:///item").Editable && !Parse(inline + "\r\n" + inline).Editable &&
            !Parse("ATTACH;ENCODING=BASE64;VALUE=BINARY:!").Editable, "Missing and malformed metadata are not editable");
        var before = Parse("ATTACH;FILENAME=\"" + Encoding.Latin1.GetString("日程.txt"u8) + "\":https://example.org/asset");
        check(before.Editable && before.Data.Files.Single().Name == "日程.txt" &&
            !Parse("COMMENT:\u0081").Editable, "Repair old filename encoding only within the filename parameter");
        var linked = ICloudClient.CopyEventLink(before.Data.Files.Single());
        var clone = EventDocument.Create("copy", sample.WithFiles([linked]), date);
        check(EventDocument.Read(calendar, source.Id, "/copy", "\"copy\"", clone).Data.Files.Single() == linked,
            "Copy a URI without a GET or an unvalidated parameter");
        var bySlot = EventDocument.SeriesFiles(item.Original!.Replace("END:VCALENDAR",
            "BEGIN:VEVENT\r\nUID:example\r\nRECURRENCE-ID:20310103T000000Z\r\nEND:VEVENT\r\nEND:VCALENDAR"));
        check(bySlot("20310102T000000Z")?.Items.Single().Bytes().Length == 2 && bySlot("20310103T000000Z") == null,
            "Even a read-only expanded series shows attachments only on their own slots");
        var normalized = JsonSerializer.Deserialize<ItemData>(JsonSerializer.Serialize(item.Data));
        check(normalized == item.Data && normalized!.GetHashCode() == item.Data.GetHashCode(), "Value semantics across draft recovery");
        var moved = item.Data with { When = new(date.AddHours(2), date.AddHours(3), "UTC") };
        check(ItemMerge.Compare(item.Data, sample, moved).Resolve() == (moved with { Options = null }) &&
            ItemMerge.Compare(item.Data, sample, before.Data).Fields.SequenceEqual([ChangeField.Attachments]),
            "Schedule edits merge independently and competing file changes conflict");
        foreach (var address in new[] { "http://gateway.icloud.com", "https://gateway.icloud.com.cn",
            "https://gateway.icloud.com.evil.example", "https://gateway.icloud.com:1234", "https://user@gateway.icloud.com" })
            check(!DavTransport.Gateway(calendar.Address, new(address + "/caldav/a/attach/b/c/d")), "File service scoping");
        foreach (var badName in new[] { "foo/../bad", "A..", "foo:bar", "x\r\nName", "CON.txt", "ab\u202ename" })
            check(!EventFile.ValidName(badName), "Reject unsafe names");
        var bytes = Encoding.UTF8.GetBytes("样例\n");
        var upload = EventFile.Upload("中文; 测试, 1.txt", bytes);
        var data = sample.WithFiles([upload]);
        DeliveryAttempt Make(ItemData desired, RemoteItem? prior = null) =>
            new(source, new Operation(Guid.NewGuid(), new ItemChange(Guid.NewGuid(), Guid.NewGuid(), prior == null ? 0 : 1,
                desired, Baseline: prior?.Data, StrictVersion: true), DispatchState.Sending, date), prior);
        server.LoseResponse = true;
        var create = await client.SaveAsync(selection, Make(data));
        var first = create.Item;
        check(create.Result == Delivery.Verified && first?.Data.Files.Single().Name == upload.Name &&
            create.Uploads is [{ Key: var confirmed }] && confirmed == upload.Key && server.Posts == 1 &&
            server.Dav.Stored!.Contains(upload.Name), "A lost HTTP reply is recovered using a fresh read and byte verification");
        var stored = first!.Data.Files.Single();
        var downloaded = await client.FileAsync(selection, source, first, stored);
        check(bytes.SequenceEqual(downloaded) && server.Unsafe == 0, "Anonymous download and authorized upload do not share credentials");
        var view = new CloudEvent(calendar, sample.Title, date, date.AddHours(1), false)
            .Browse(first with { Data = first.Data with { SourceId = calendar.Id } });
        var untracked = await view.ReadFileAsync(client, selection, stored, default);
        check(view.FileHandle != null && untracked.SequenceEqual(bytes) &&
            !JsonSerializer.Serialize(view).Contains(view.FileHandle), "An untracked browser needs no durable source or URL");
        var edit = await client.SaveAsync(selection, Make(first.Data with { Title = "Updated" }, first));
        check(edit.Result == Delivery.Verified && edit.Item!.Data.Files.Single() == stored && server.Posts == 1,
            "Title edit leaves the attachment intact");
        server.LoseResponse = false;
        var next = edit.Item!;
        var replacement = EventFile.Upload("a.txt", [1, 2, 3], replace: stored);
        var attempt = Make(next.Data.WithFiles([replacement]), next);
        server.Refuse = HttpStatusCode.TooManyRequests;
        check((await client.SaveAsync(selection, attempt)).Result == Delivery.NotSent &&
            server.Dav.Tag == next.Version, "429 before first change can be retried");
        server.Refuse = null;
        var replace = await client.SaveAsync(selection, attempt);
        check(replace.Result == Delivery.Verified && replace.Item?.Data.Files.Single().Name == "a.txt" &&
            server.Posts == 4 && server.Unsafe == 0, "Replacement is checked before original removal");
        check((await client.SaveAsync(selection, attempt)).Result == Delivery.Conflict && server.Posts == 4,
            "Do not retry stale replacements");
        var clear = await client.SaveAsync(selection, Make(next.Data.WithFiles([]), replace.Item));
        check(clear.Result == Delivery.Verified && clear.Item!.Data.Files.Count == 0 && !server.Dav.Stored!.Contains("ATTACH"),
            "Last attachment removed from the server");
        var other = await client.SaveAsync(selection, Make(data, clear.Item));
        server.Corrupt = true;
        var rejected = await client.SaveAsync(selection, Make(sample.WithFiles([
            EventFile.Upload("bad.txt", [8, 9, 0], replace: other.Item!.Data.Files.Single())]), other.Item));
        check(rejected.Result == Delivery.Uncertain && EventDocument.Lines(server.Dav.Stored!).Count(l => l.Name == "ATTACH") == 2,
            "Mismatching same-length data is not confirmed and cannot trigger deletion of the prior file");
        server.Corrupt = false;
        server.Dav.Address = null;
        server.Dav.Stored = null;
        var recurring = sample with { Options = new(Repeat: "FREQ=DAILY;INTERVAL=1") };
        var series = await client.SaveAsync(selection, Make(recurring.WithFiles([EventFile.Upload("weekly.txt", bytes)])));
        check(series.Item is { Recurring: true } occurrence && occurrence.Data.Files.Single().Name == "weekly.txt" &&
            series.Result == Delivery.Verified, "New series includes a verified managed attachment");
        var plus = await client.SaveAsync(selection, Make(series.Item!.Data.WithFiles(
            [.. series.Item.Data.Files, EventFile.Upload("one.txt", bytes)]), series.Item));
        check(plus.Result == Delivery.Verified && plus.Item!.Data.Files.Count == 2 &&
            plus.Item.SeriesMaster!.Files.Count == 1 && server.Unsafe == 0, "Single-occurrence file leaves the series master unchanged");
    }
}
