using System.Net;
using System.Xml.Linq;

namespace WindowsCalendar.ICloud.Reminders;

// Old accounts expose the same private collections as PyiCloud via CalDAV. A matching
// display name alone never selects a collection. Every change requires a fresh match
// of the verified login, private list UUID, resource path, UID and strong ETag.
public sealed class LegacyReminderClient
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Cal = "urn:ietf:params:xml:ns:caldav";
    private readonly HttpMessageHandler? handler;
    public LegacyReminderClient() { }
    internal LegacyReminderClient(HttpMessageHandler handler) => this.handler = handler;

    public async Task<ReminderBatch> RunAsync(ReminderBatch snapshot, string region, ReminderLogin appLogin,
        ReminderChange? change, CancellationToken ct)
    {
        if (snapshot.Backend != "legacy" || region is not ("US" or "CN") || string.IsNullOrWhiteSpace(snapshot.LoginName)
            || !string.Equals(snapshot.LoginName.Trim(), appLogin.User.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ReminderException("identity");

        bool submitted = false;
        try
        {
            using var client = new ICloudClient(appLogin.User, appLogin.Password, region == "CN", handler);
            var collections = await client.DiscoverCollectionsAsync(true, ct);
            var bindings = new Dictionary<string, CloudCalendar>();
            var lists = snapshot.Lists.ToDictionary(l => l.Id);
            foreach (var folder in collections.Values)
            {
                var guid = folder.Address.Segments.Last().TrimEnd('/');
                if (!Guid.TryParseExact(guid, "D", out _)) continue;
                var id = LegacyTodo.Key(snapshot.Account, guid);
                if (!lists.TryGetValue(id, out var list)) continue;
                if (!bindings.TryAdd(id, folder)) throw new ReminderException("incomplete");
                lists[id] = list with { Writable = folder.CanWrite && folder.CanDelete };
            }
            if (bindings.Count == 0) throw new ReminderException("davList");

            var dav = client.Transport;
            var items = new Dictionary<string, LegacyTodo>();
            foreach (var (id, folder) in bindings)
                await LoadAsync(dav, folder.Address, snapshot.Account, lists[id], items, ct);

            string? changed = null;
            if (change != null)
            {
                if (!lists.TryGetValue(change.SourceId, out var list) || !list.Writable ||
                    !bindings.TryGetValue(change.SourceId, out var folder)) throw new ReminderException("readonly");
                if (change.Action == "delete" && change.Patch is { Count: > 0 }) throw new ReminderException("input");
                if (change.ParentId != null || change.ParentVersion != null) throw new ReminderException("complex");
                LegacyTodo? original = null;
                string uid, path;
                if (change.Action == "create" && change.Id == null && change.Version == null &&
                    Guid.TryParseExact(change.RequestId, "D", out var request) && request.Version == 4)
                {
                    uid = request.ToString("D").ToUpperInvariant();
                    path = uid + ".ics";
                    if (items.ContainsKey(LegacyTodo.Key(snapshot.Account, uid))) throw new ReminderException("conflict");
                }
                else if (change.Action is "edit" or "delete" && change.Id != null && change.RequestId == null)
                {
                    if (!items.TryGetValue(change.Id, out var found) || found.Item.SourceId != list.Id ||
                        found.Item.Version != change.Version) throw new ReminderException("conflict");
                    if (!found.Item.Editable) throw new ReminderException("readonly");
                    path = found.Path;
                    uid = found.Uid;
                    // Use the exact resource, not calendar-data normalized by the XML report.
                    using var get = await dav.ResourceAsync(folder.Address, path, ct);
                    if (get.StatusCode != HttpStatusCode.OK || get.Headers.ETag?.ToString() != found.Tag)
                        throw new ReminderException("conflict");
                    original = new LegacyTodo(snapshot.Account, list, path, found.Tag, await get.Content.ReadAsStringAsync(ct));
                    if (original.Uid != uid || !original.Item.Editable) throw new ReminderException("conflict");
                }
                else throw new ReminderException("input");

                changed = LegacyTodo.Key(snapshot.Account, uid);
                var delete = change.Action == "delete";
                var body = delete ? null : LegacyTodo.Render(uid, original, change.Patch, DateTimeOffset.UtcNow);
                var expected = body == null ? null :
                    new LegacyTodo(snapshot.Account, list, path, "\"pending\"", body).Item;
                ct.ThrowIfCancellationRequested();
                submitted = true;
                using var result = delete
                    ? await dav.DeleteAsync(folder.Address, path, original!.Tag, ct)
                    : await dav.ResourceAsync(folder.Address, path, ct, body, original?.Tag);
                if (result.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                {
                    submitted = false;
                    throw new ReminderException("conflict");
                }
                if (result.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))
                    throw new ReminderException("uncertain");

                if (delete)
                {
                    using var confirm = await dav.ResourceAsync(folder.Address, path, ct);
                    if (confirm.StatusCode != HttpStatusCode.NotFound) throw new ReminderException("uncertain");
                }
                foreach (var key in items.Values.Where(i => i.Item.SourceId == list.Id).Select(t => t.Item.Id).ToArray())
                    items.Remove(key);
                await LoadAsync(dav, folder.Address, snapshot.Account, list, items, ct);
                var saved = items.GetValueOrDefault(changed);
                if (delete ? saved != null : saved == null || !EventDocument.Strong(saved.Tag) ||
                    saved.Item.SourceId != list.Id || !Matches(saved.Item, expected!, change.Patch!.Keys))
                    throw new ReminderException("uncertain");
            }
            var tasks = snapshot.Tasks.Where(t => !bindings.ContainsKey(t.SourceId))
                .Concat(items.Values.Select(v => v.Item)).ToArray();
            if (tasks.DistinctBy(t => t.Id).Count() != tasks.Length || tasks.Length > 50000)
                throw new ReminderException("incomplete");
            return new ReminderBatch
            {
                Account = snapshot.Account, LoginName = snapshot.LoginName, Session = snapshot.Session,
                Backend = "caldav", Lists = lists.Values.ToArray(), Tasks = tasks, ChangedId = changed
            };
        }
        catch (Exception) when (submitted) { throw new ReminderException("uncertain"); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ReminderException) { throw; }
        catch (CalDavException e) when (e.AuthenticationRequired || e.Status == HttpStatusCode.Forbidden)
        { throw new ReminderException("davPassword"); }
        catch (Exception e) when (e is CalDavException or HttpRequestException or OperationCanceledException)
        { throw new ReminderException("network"); }
        catch (Exception) { throw new ReminderException("incomplete"); }
    }

    private static bool Matches(ReminderItem saved, ReminderItem expected, IEnumerable<string> changes) =>
        changes.All(key => key switch
        {
            "title" => saved.Title == expected.Title,
            "notes" => saved.Notes.ReplaceLineEndings() == expected.Notes.ReplaceLineEndings(),
            "url" => saved.Url == expected.Url,
            "priority" => saved.Priority == expected.Priority,
            "completed" => saved.Completed == expected.Completed,
            "dueDate" or "time" => saved.DueDate == expected.DueDate && saved.Time == expected.Time,
            _ => false
        });

    private static async Task LoadAsync(DavTransport dav, Uri folder, string account, ReminderList list,
        Dictionary<string, LegacyTodo> items, CancellationToken ct)
    {
        var query = new XElement(Cal + "calendar-query",
            new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(Cal + "calendar-data")),
            new XElement(Cal + "filter", new XElement(Cal + "comp-filter", new XAttribute("name", "VCALENDAR"),
                new XElement(Cal + "comp-filter", new XAttribute("name", "VTODO")))));
        var (_, rows) = await dav.ReportAsync(folder, query, "1", ct);
        var paths = new HashSet<Uri>();
        foreach (var row in rows)
        {
            var href = row.Element(Dav + "href")?.Value;
            var address = DavTransport.Resolve(folder, href);
            // Some iCloud shards include a directory row with its own ETag.
            if (address.AbsoluteUri.TrimEnd('/') == folder.AbsoluteUri.TrimEnd('/')) continue;
            var path = DavTransport.Child(folder, href).AbsolutePath;
            if (!paths.Add(address)) throw new ReminderException("incomplete");
            var properties = ICloudClient.Properties(row).ToDictionary(p => p.Name);
            var tag = properties.GetValueOrDefault(Dav + "getetag")?.Value ?? "";
            var data = properties.GetValueOrDefault(Cal + "calendar-data")?.Value;
            if (string.IsNullOrWhiteSpace(data)) throw new ReminderException("incomplete");
            var todo = new LegacyTodo(account, list, path, tag, data);
            if (items.Count >= 50000 || !items.TryAdd(todo.Item.Id, todo))
                throw new ReminderException("incomplete");
        }
    }
}
