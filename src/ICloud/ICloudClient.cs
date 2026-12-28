using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

/// <summary>Session-scoped. The desktop host explicitly chooses the visible calendars.</summary>
public sealed partial class ICloudClient : ICloudSession, IDisposable
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Cal = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace Apple = "http://apple.com/ns/ical/";
    private readonly string accountKey;
    private readonly DavTransport transport;
    internal DavTransport Transport => transport;
    private IReadOnlyDictionary<string, CloudCalendar> calendars = new Dictionary<string, CloudCalendar>();
    private Dictionary<Uri, (string Tag, string Text)> cache = [];

    public ICloudClient(string account, string appPassword, bool mainlandChina = false)
        : this(account, appPassword, mainlandChina, null) { }

    internal ICloudClient(string account, string appPassword, bool mainlandChina, HttpMessageHandler? handler)
    {
        transport = new DavTransport(account.Trim(), appPassword, mainlandChina, handler);
        accountKey = Digest(account.Trim().ToUpperInvariant());
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static XElement[] Properties(XElement response)
    {
        static bool Ok(XElement? status) => status?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ElementAtOrDefault(1) == "200";
        if (response.Element(Dav + "status") is { } status && !Ok(status))
            throw new CalDavException("部分日历资源不可用，请重新读取。");
        var props = response.Elements(Dav + "propstat").Where(s => Ok(s.Element(Dav + "status")))
            .Elements(Dav + "prop").SelectMany(p => p.Elements()).ToArray();
        if (props.Length == 0 || props.Select(p => p.Name).Distinct().Count() != props.Length)
            throw new CalDavException("未能取得完整、唯一的日历属性。");
        return props;
    }

    private static XElement Find(params XName[] properties) =>
        new(Dav + "propfind", new XElement(Dav + "prop", properties.Select(p => new XElement(p))));

    private async Task<Uri> LocateAsync(Uri uri, XName property, CancellationToken ct)
    {
        var (origin, rows) = await transport.ReportAsync(uri, Find(property), "0", ct, discovery: true);
        var links = rows.SelectMany(Properties).Where(p => p.Name == property).Elements(Dav + "href").ToArray();
        if (links.Length != 1)
            throw new CalDavException("无法确定 iCloud 日历位置。");
        return DavTransport.Resolve(origin, links[0].Value);
    }

    public async Task<IReadOnlyList<CloudCalendar>> DiscoverAsync(CancellationToken ct = default)
    {
        var found = await DiscoverCollectionsAsync(false, ct);
        CloudCalendar.LabelCatalog(found.Values);
        calendars = found;
        return found.Values.ToArray();
    }

    // The event catalog and cache never include the Reminders collections.
    internal async Task<Dictionary<string, CloudCalendar>> DiscoverCollectionsAsync(bool todos, CancellationToken ct)
    {
        var principal = await LocateAsync(transport.Root, Dav + "current-user-principal", ct);
        var home = await LocateAsync(principal, Cal + "calendar-home-set", ct);
        var request = Find(Dav + "resourcetype", Dav + "displayname", Dav + "current-user-privilege-set",
            Cal + "supported-calendar-component-set", Apple + "calendar-color");
        var (origin, rows) = await transport.ReportAsync(home, request, "1", ct, discovery: true);
        var collection = new Uri(origin.AbsoluteUri.TrimEnd('/') + "/");
        var found = new Dictionary<string, CloudCalendar>();
        foreach (var row in rows)
        {
            var props = Properties(row).ToDictionary(p => p.Name);
            var types = props.GetValueOrDefault(Dav + "resourcetype");
            if (types?.Element(Cal + "calendar") is null)
                continue;
            var components = props.GetValueOrDefault(Cal + "supported-calendar-component-set");
            if (components == null ? todos : !components.Elements(Cal + "comp").Any(c =>
                (string?)c.Attribute("name") == (todos ? "VTODO" : "VEVENT"))) continue;

            var address = DavTransport.Child(collection, row.Element(Dav + "href")?.Value, collection: true);
            var id = Digest(accountKey + address.AbsoluteUri);
            var name = props.GetValueOrDefault(Dav + "displayname")?.Value.Trim();
            var color = props.GetValueOrDefault(Apple + "calendar-color")?.Value;
            var rights = props.GetValueOrDefault(Dav + "current-user-privilege-set")?
                .Elements(Dav + "privilege").Elements().Select(p => p.Name).ToHashSet() ?? [];
            var write = rights.Contains(Dav + "all") || rights.Contains(Dav + "write");
            var writable = (write || rights.Contains(Dav + "bind") && rights.Contains(Dav + "write-content")) &&
                types.Element(Apple + "subscribed") is null;
            var calendar = new CloudCalendar(id, address, string.IsNullOrEmpty(name) ? "未命名日历" : name,
                color, writable) { AccountKey = accountKey, CanDelete = writable && (write || rights.Contains(Dav + "unbind")) };
            if (!found.TryAdd(id, calendar))
                throw new CalDavException("日历标识重复，请重新连接。");
        }
        return found;
    }

    public Task<CalendarSnapshot> ReadAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, CancellationToken ct = default) => ReadCoreAsync(selection, from, toExclusive, false, ct);

    public Task<CalendarSnapshot> ReadForSyncAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, CancellationToken ct = default) => ReadCoreAsync(selection, from, toExclusive, true, ct);

    private async Task<CalendarSnapshot> ReadCoreAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, bool track, CancellationToken ct)
    {
        if (from >= toExclusive || toExclusive - from > TimeSpan.FromDays(212))
            throw new CalDavException("请选择不超过 212 天的有效日期范围。");

        var range = new XElement(Cal + "time-range", new XAttribute("start", SimpleEvent.Utc(from)),
            new XAttribute("end", SimpleEvent.Utc(toExclusive)));
        var query = new XElement(Cal + "calendar-query",
            new XElement(Dav + "prop", new XElement(Dav + "getetag")),
            new XElement(Cal + "filter", new XElement(Cal + "comp-filter", new XAttribute("name", "VCALENDAR"),
                new XElement(Cal + "comp-filter", new XAttribute("name", "VEVENT"), range))));

        var events = new List<CloudEvent>();
        var skipped = Enum.GetValues<SkipReason>().ToDictionary(reason => reason, _ => 0);
        var details = new List<CalendarSkipDetail>();
        var verified = track ? new Dictionary<string, List<RemoteItem>>() : null;
        var next = new Dictionary<Uri, (string, string)>();
        int remaining = 8 * 1024 * 1024;
        int occurrencesLeft = 4096;
        foreach (var calendar in selection.Rebind(calendars).Visible)
        {
            verified?.Add(calendar.Id, []);
            var uids = new HashSet<string>();
            var series = new Dictionary<Uri, SeriesResource>();
            void Skip(SkipReason reason, string text, string? cause = null)
            {
                skipped[reason]++;
                if (details.Count == 64) return;
                cause ??= reason switch
                {
                    SkipReason.Recurrence => "无法核对重复系列的标识或结构。",
                    SkipReason.Cancelled => "日程已取消。",
                    SkipReason.Time => "起止时间或时区无法确认。",
                    _ => "日程字段不完整或格式无法识别。"
                };
                details.Add(new(calendar.DisplayName, EventDocument.SkipTitle(text), reason, cause));
            }
            void Record(Uri address, string tag, string text)
            {
                var item = SimpleEvent.Parse(calendar, text, out var reason);
                if (item is null)
                {
                    // An unknown zone or a cancelled exception can precede the master's RRULE.
                    var seriesUid = text.Length <= 128 * 1024 ? EventDocument.SeriesUid(text) : null;
                    if (seriesUid != null) reason = SkipReason.Recurrence;
                    if (reason != SkipReason.Recurrence) Skip(reason, text);
                    else if (series.Count >= 64 || text.Length > 128 * 1024)
                        Skip(reason, text, "重复系列数量或原件大小超出读取上限。");
                    else if (!EventDocument.Strong(tag))
                        Skip(reason, text, "服务器未提供可核对的系列版本。");
                    else if (seriesUid is { } uid)
                    {
                        if (!uids.Add(uid)) throw new CalDavException("日程序列标识不唯一，请重新读取。");
                        series.Add(address, new(tag, uid, text));
                    }
                    else Skip(reason, text);
                    return;
                }
                if (!EventSpan.Intersects(item.Start, item.End, from, toExclusive)) return;
                if (verified == null)
                {
                    var details = EventDocument.Read(calendar, calendar.Id, address.AbsolutePath, tag, text);
                    events.Add(item.Browse(details));
                    return;
                }
                if (Encoding.UTF8.GetByteCount(text) > remaining)
                    throw new CalDavException("日程原件超过本机核对上限，请减少所选日历。");
                remaining -= Encoding.UTF8.GetByteCount(text);
                var original = EventDocument.Read(calendar, calendar.Id, address.AbsolutePath, tag, text);
                if (original.UniqueId != null && !uids.Add(original.UniqueId))
                    throw new CalDavException("同一日历的日程标识不唯一，已停止核对。");
                events.Add(item with { Options = original.Data.Options });
                verified[calendar.Id].Add(original);
                if (EventDocument.Strong(tag)) next.Add(address, (tag, text));
            }
            var (_, rows) = await transport.ReportAsync(calendar.Address, query, "1", ct);
            var members = new Dictionary<Uri, string>();
            foreach (var row in rows)
            {
                var address = DavTransport.Child(calendar.Address, row.Element(Dav + "href")?.Value);
                var tag = Properties(row).FirstOrDefault(p => p.Name == Dav + "getetag")?.Value;
                if (string.IsNullOrEmpty(tag) || !members.TryAdd(address, tag))
                    throw new CalDavException("日程版本缺失或条目重复，请重新读取。");
            }
            var fetch = new List<Uri>();
            foreach (var (address, tag) in members)
            {
                if (track && cache.TryGetValue(address, out var stored) && stored.Tag == tag)
                    Record(address, tag, stored.Text);
                else fetch.Add(address);
            }
            foreach (var batch in fetch.Chunk(32))
            {
                var request = new XElement(Cal + "calendar-multiget",
                    new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(Cal + "calendar-data")),
                    batch.Select(uri => new XElement(Dav + "href", uri.AbsolutePath)));
                var (_, results) = await transport.ReportAsync(calendar.Address, request, null, ct);
                var expected = batch.ToHashSet();
                foreach (var row in results)
                {
                    var address = DavTransport.Child(calendar.Address, row.Element(Dav + "href")?.Value);
                    var props = Properties(row).ToDictionary(p => p.Name);
                    if (!expected.Remove(address) ||
                        props.GetValueOrDefault(Dav + "getetag")?.Value != members[address] ||
                        !props.TryGetValue(Cal + "calendar-data", out var body))
                        throw new CalDavException("日程在读取期间变动，请重新读取。");
                    Record(address, members[address], body.Value);
                }
                if (expected.Count != 0)
                    throw new CalDavException("日历服务器仅返回部分日程，请重新读取。");
            }
            var expanded = await ExpandAsync(calendar, series, from, toExclusive, ct);
            foreach (var (address, (tag, uid, original)) in series)
            {
                ct.ThrowIfCancellationRequested();
                if (EventDocument.Occurrences(calendar, original, expanded[address], uid, from, toExclusive,
                    out var issue) is not { } occurrences)
                {
                    Skip(SkipReason.Recurrence, original, issue);
                    continue;
                }
                if (occurrences.Count > occurrencesLeft)
                {
                    Skip(SkipReason.Recurrence, original, "读取范围内的重复次数超出总上限。");
                    continue;
                }
                occurrencesLeft -= occurrences.Count;
                var writable = verified == null ? null : EventDocument.OccurrenceSet.TryRead(calendar, calendar.Id,
                    address.AbsolutePath, tag, uid, original);
                var files = EventDocument.SeriesFiles(original);
                foreach (var (key, item) in occurrences)
                {
                    var options = new CalendarOptions(Attachments: files(key)).Compact();
                    if (writable?.Get(key, item) is { } occurrence)
                    {
                        events.Add(item with { Options = options });
                        verified![calendar.Id].Add(occurrence);
                        continue;
                    }
                    var span = new EventSpan(item.Start, item.End, item.SeriesZone ?? "UTC", item.AllDay);
                    var data = new ItemData(calendar.Id, item.Title, When: span, UnresolvedReminder: item.UnresolvedReminder,
                        Options: options);
                    var readOnly = new RemoteItem(address.AbsolutePath + "#" + key, tag, data, false,
                        UniqueId: uid, Recurring: true);
                    events.Add(verified == null ? item.Browse(readOnly) : item with { Options = options });
                    verified?[calendar.Id].Add(readOnly);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        cache = next;
        return new CalendarSnapshot(events.OrderBy(e => e.Start).ToArray(), skipped)
            { Resources = verified, SkipDetails = details.AsReadOnly() };
    }

    public void Dispose()
    {
        cache.Clear();
        transport.Dispose();
    }
}
