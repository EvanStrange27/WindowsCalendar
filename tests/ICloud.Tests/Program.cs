using System.Net;
using WindowsCalendar.ICloud;

int passed = 0;

void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    passed++;
}

async Task Reject(Func<Task> operation, string message)
{
    try { await operation(); }
    catch (CalDavException ex) when (ex.Message.Contains(message, StringComparison.Ordinal))
    {
        passed++;
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + message);
}

static ICloudClient Client(FakeServer fake, string account = "fixture", bool china = false) =>
    new(account, "fixture-only", china, fake);

var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
var until = from.AddDays(10);
var service = new FakeServer();
using var client = Client(service);
var books = await client.DiscoverAsync();
var target = CalendarSelection.SuggestDefault(books)!;
Check(target.DisplayColor == "#2244CC", "RGBA converted to WPF RGB");
Check(new CloudCalendar("fixture", target.Address, "测试", "#X0F000", false).DisplayColor == "#007AFF", "Reject invalid colors");
Check(books.Count == 3 && target.Name == "工作" && target.Color == "#2244CCFF", "VEVENT discovery");
Check(!books.Single(b => b.Name == "共享").CanWrite, "Ignore privileges under failed propstat");
Check(CalendarSelection.SuggestDefault(books.Reverse())?.Id == target.Id, "Order independence");
using (var accounts = new ICloudAccounts())
{
    await accounts.AddAsync("first", Client(new FakeServer { Duplicate = true }, "first"), default);
    var local = accounts.Calendars.Where(c => c.Name == "工作").OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
    Check(local.All(c => c.HasDuplicateName) && local.Select(c => c.DisplayName).SequenceEqual(["日历 1 · 工作", "日历 2 · 工作"]),
        "Include hidden and read-only namesakes in stable local numbering");
    await accounts.AddAsync("second", Client(new FakeServer(), "second"), default);
    var otherWork = accounts.Calendars.Single(c => c.Name == "工作" && !c.HasDuplicateName);
    Check(local[0].DisplayName == "账户 1 · 日历 1 · 工作" && local[1].DisplayName == "账户 1 · 日历 2 · 工作" &&
        otherWork.DisplayName == "账户 2 · 工作" && accounts.Calendars.Count(c => c.Name == "工作") == 3,
        "Account labels distinguish books without changing iCloud names");
    var labels = accounts.Calendars.ToDictionary(c => c.Id, c => c.DisplayName);
    Check((await accounts.DiscoverAsync()).All(c => labels[c.Id] == c.DisplayName),
        "Re-discovery preserves the display label for each calendar identity");
    accounts.Remove("first");
    Check(accounts.Calendars.Single(c => c.Id == otherWork.Id).DisplayName == "工作",
        "A remaining account drops only the local display prefix");
}
{
    CloudCalendar Book(string id, string name) => new(id, target.Address, name, null, true);
    CloudCalendar[] namesakes = [Book("z", "工作"), Book("a", "工作"), Book("b", "日历 1 · 工作")];
    CloudCalendar.LabelCatalog(namesakes);
    var labels = namesakes.Select(c => c.DisplayName).ToArray();
    CloudCalendar.LabelCatalog(namesakes.Reverse().ToArray());
    Check(labels.SequenceEqual(["日历 3 · 工作", "日历 2 · 工作", "日历 1 · 工作"]) &&
        labels.SequenceEqual(namesakes.Select(c => c.DisplayName)), "Number by identity and skip genuine prefixed names");
    var longName = new string('长', 247) + "🗓";
    CloudCalendar[] longBooks = [Book("a", longName + "甲"), Book("b", longName + "乙"),
        Book("c", new string('特', 247) + "🗓甲")];
    CloudCalendar.LabelCatalog(longBooks, "账户 1");
    Check(longBooks.All(c => !c.HasDuplicateName && c.DisplayName.Length <= 256 &&
        !c.DisplayName.Any(char.IsSurrogate)) && longBooks.Select(c => c.DisplayName).Distinct().Count() == 3,
        "Long display labels stay distinct and never split a surrogate pair");
}
var selected = new CalendarSelection(books.Where(b => b.CanWrite), target);
var snapshot = await client.ReadAsync(selected, from, until);
Check(service.Queried.SetEquals(["/test/calendars/work/", "/test/calendars/private/"]), "Only visible books");
Check(snapshot.Events.Count == 10 && snapshot.Events.All(e => e.Title == "Review,plan") &&
    snapshot.UnsupportedCount == 0, "Folding and recurrence");
Check(snapshot.Events.Count(e => e.Recurring) == 9 && snapshot.SkipCounts.Values.Sum() == 0,
    "Unexpanded server reply yields one series across two selected calendars");
Check(snapshot.Events.Single(e => !e.Recurring).Start == from.AddDays(1).AddHours(8), "Read UTC");
var empty = await client.ReadAsync(new CalendarSelection([]), from, until);
Check(empty.Events.Count == 0, "All hidden");
Check(empty.UnsupportedCount == 0 && Enum.GetValues<SkipReason>().All(reason => empty.SkipCounts[reason] == 0),
    "No skips in an empty snapshot");
var legacy = new CalendarSnapshot([], 2);
Check(legacy.SkipCounts[SkipReason.Structure] == legacy.UnsupportedCount, "Legacy total remains classified");

const string basic = "BEGIN:VEVENT\nDTSTART:20310103T120000Z\nDTEND:20310103T130000Z\nSUMMARY:fixture\nEND:VEVENT";
service.ExtraResources = [
    basic + "\n" + basic,
    basic.Replace("END:VEVENT", "RECURRENCE-ID:20310102T120000Z\nEND:VEVENT"),
    basic.Replace("END:VEVENT", "STATUS:CANCELLED\nRRULE:FREQ=DAILY\nEND:VEVENT"),
    basic.Replace("T130000Z", "T110000Z"),
    basic.Replace("T130000Z", "T130000"),
    basic.Replace("DTSTART:", "DTSTART;TZID=Not/AZone:").Replace("T120000Z", "T120000"),
    basic.Replace("SUMMARY:", "MALFORMED\nSUMMARY:"),
    basic.Replace("END:VEVENT", "DTEND:20310103T140000Z\nEND:VEVENT"),
    basic.Replace("20310103", "20310201")
];
var mixed = await client.ReadAsync(new CalendarSelection([target]), from, until);
Check(mixed.SkipCounts[SkipReason.Recurrence] == 2, "Multiple instances and recurrence exceptions");
Check(mixed.SkipCounts[SkipReason.Cancelled] == 1, "First reason wins when a resource has multiple reasons");
Check(mixed.SkipCounts[SkipReason.Time] == 3, "Reversed, floating and unknown-zone times");
Check(mixed.SkipCounts[SkipReason.Structure] == 2, "Malformed and duplicate properties");
Check(mixed.Events.Count == 1 && mixed.UnsupportedCount == 8 && mixed.SkipCounts.Values.Sum() == 8,
    "One count per skipped resource, excluding valid events outside the requested range");
service.ExtraResources = [];
var clean = await client.ReadAsync(new CalendarSelection([target]), from, until);
Check(clean.UnsupportedCount == 0 && mixed.SkipCounts.Values.Sum() == 8, "Counts are scoped to their snapshot");
service.Partial = true;
await Reject(() => client.ReadAsync(selected, from, until), "部分日程");
service.Partial = false;
service.WrongMember = true;
await Reject(() => client.ReadAsync(selected, from, until), "超出所选");
service.WrongMember = false;
await Reject(() => client.ReadAsync(selected, until, from), "日期范围");

CloudEvent? Parse(string start, string end) =>
    SimpleEvent.Parse(target, $"BEGIN:VEVENT\r\nDTSTART{start}\r\nDTEND{end}\r\nEND:VEVENT");
var whole = Parse(";VALUE=DATE:20310102", ";VALUE=DATE:20310103");
Check(whole is { AllDay: true } && whole.Start.Day == 2 && whole.End.Day == 3, "Half-open all day");
Check(Parse(";TZID=America/New_York:20250309T023000", ";TZID=America/New_York:20250309T033000") is null,
    "Skip DST gap");
Check(Parse(";TZID=America/New_York:20250309T013000", ";TZID=America/New_York:20250309T033000") is { } spring &&
    spring.End - spring.Start == TimeSpan.FromHours(1), "DST transition");
Check(Parse(":20310102T030000", ":20310102T040000") is null, "Floating time remains unsupported");

using (var other = Client(new FakeServer(), "different"))
{
    await other.DiscoverAsync();
    await Reject(() => other.ReadAsync(selected, from, until), "已消失");
}
using (var regional = Client(new FakeServer { RegionHost = "caldav.icloud.com.cn" }, china: true))
    Check((await regional.DiscoverAsync()).Count == 3, "Regional endpoint");

var hidden = new CalendarSelection([books[0]], target).Rebind(await client.DiscoverAsync());
Check(hidden.ConfirmedDefault?.Id == target.Id && hidden.IsDefaultHidden, "Hidden target stays bound");
Check((await client.ReadAsync(hidden, from, until)).Events is { Count: 9 } visible &&
    visible.All(e => e.Calendar.Id == books[0].Id), "Hidden default doesn't extend visibility");
await Reject(() => new CalendarProbe(service, new CalendarSelection(books)).CreateAsync(from), "未确认");
await Reject(() => new CalendarProbe(service, new CalendarSelection([], target)).CreateAsync(from), "隐藏");
service.Writable = false;
Check(CalendarSelection.SuggestDefault(await client.DiscoverAsync()) is null, "Read-only work");
await Reject(() => client.ReadAsync(selected, from, until), "不可写");
await Reject(() => new CalendarProbe(service, selected).CreateAsync(from), "不可写");
service.Writable = true;
service.Duplicate = true;
Check(CalendarSelection.SuggestDefault(await client.DiscoverAsync()) is null, "Duplicate work name");
await Reject(() => client.ReadAsync(selected, from, until), "重名");
await Reject(() => new CalendarProbe(service, selected).CreateAsync(from), "重名");
service.Duplicate = false;
service.WorkId = "replacement";
await client.DiscoverAsync();
await Reject(() => client.ReadAsync(selected, from, until), "已消失");
await Reject(() => new CalendarProbe(service, selected).CreateAsync(from), "已消失");
service.WorkId = "work";
Check(service.PutCount == 0, "No fallback writes");

var probe = new CalendarProbe(service, selected);
Check((await probe.CreateAsync(from)).Start == from, "Conditional create and read-back");
var (before, tag) = await probe.CheckAsync();
service.Stored = service.Stored!.Replace("DTSTART:20310101T000000Z", "DTSTART:20310101T010000Z")
    .Replace("DTEND:20310101T003000Z", "DTEND:20310101T013000Z");
service.Tag = "\"phone\"";
var (after, movedTag) = await probe.CheckAsync();
Check(after.Start == before.Start.AddHours(1) && service.PutCount == 1, "Mobile change on same UID");
await Reject(() => probe.RescheduleAsync(tag, until), "冲突");
service.Conflict = true;
var remote = service.Stored;
await Reject(() => probe.RescheduleAsync(movedTag, until), "冲突");
Check(service.PutCount == 2 && service.Stored == remote, "412 preserves existing object");
service.Conflict = false;
Check((await probe.RescheduleAsync(movedTag, until)).Start == until, "If-Match read-back");
service.Tag = "W/\"weak\"";
await Reject(() => probe.CheckAsync(), "版本不可靠");
service.Tag = "\"strong\"";
service.Stored = service.Stored!.Replace("SUMMARY:", "ATTENDEE:fixture\r\nSUMMARY:");
await Reject(() => probe.CheckAsync(), "人工核对");

var timeout = new FakeServer { LoseResponse = true };
var recovery = new CalendarProbe(timeout, selected);
await Reject(() => recovery.CreateAsync(from), "超时");
await Reject(() => recovery.CreateAsync(from), "已发送");
Check((await recovery.CheckAsync()).Event.Start == from && timeout.PutCount == 1, "No duplicate creation");

foreach (string location in new[] { "http://caldav.icloud.com/", "https://caldav.icloud.com.example/",
    "https://fixture@caldav.icloud.com/", "https://caldav.icloud.com:8080/", "https://other.icloud.com/" })
{
    var bad = new FakeServer
    {
        Override = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } }
    };
    using var isolated = Client(bad);
    await Reject(() => isolated.DiscoverAsync(), "不受信任");
    Check(bad.Sent == 1, "Untrusted host must not receive credentials");
}

var allowed = new FakeServer
{
    Override = r => r.RequestUri!.Host == "caldav.icloud.com"
        ? new HttpResponseMessage(HttpStatusCode.Moved) { Headers = { Location = new Uri("https://p23-caldav.icloud.com/") } }
        : null
};
using (var regional = Client(allowed))
    Check((await regional.DiscoverAsync()).Count == 3 && allowed.Sent == 4, "Allowed discovery redirect");

foreach (var china in new[] { false, true })
{
    var external = china ? "https://p9-caldav.icloud.com" : "https://p12-caldav.icloud.com.cn";
    var local = china ? "https://p9-caldav.icloud.com.cn" : "https://p12-caldav.icloud.com";
    var redirect = new FakeServer
    {
        Override = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(external) } }
    };
    var principal = new FakeServer { Principal = external + "/test/" };
    var home = new FakeServer { CalendarHome = external + FakeServer.Home };
    foreach (var (bad, count) in new[] { (redirect, 1), (principal, 1), (home, 2) })
    {
        using var scoped = Client(bad, china: china);
        await Reject(() => scoped.DiscoverAsync(), "地区");
        Check(bad.Sent == count, "No authentication across selected region");
    }
    var shard = new FakeServer { Principal = local + "/test/", CalendarHome = local + FakeServer.Home };
    using var sameRegion = Client(shard, china: china);
    Check((await sameRegion.DiscoverAsync()).Count == 3, "Region-specific shard allowed");
}

var loop = new FakeServer
{
    Override = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://caldav.icloud.com/") } }
};
using (var redirect = Client(loop))
    await Reject(() => redirect.DiscoverAsync(), "重定向次数过多");
Check(loop.Sent == 5, "Redirect limit");
using (var unauthorized = Client(new FakeServer { Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) }))
    await Reject(() => unauthorized.DiscoverAsync(), "登录失败");
using (var forbidden = Client(new FakeServer { Override = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) }))
    await Reject(() => forbidden.DiscoverAsync(), "没有权限");

using (var malformed = Client(new FakeServer
{
    Override = _ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent("<!DOCTYPE fixture [<!ENTITY mock 'mock'>]><fixture>&mock;</fixture>")
    }
}))
    await Reject(() => malformed.DiscoverAsync(), "XML");
using (var oversized = Client(new FakeServer
{
    Override = _ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(new string('x', 2 * 1024 * 1024 + 1))
    }
}))
    await Reject(() => oversized.DiscoverAsync(), "响应过大");
EventDocumentChecks.Run(Check);
ReminderChecks.Run(Check);
NotesChecks.Run(Check);
await LegacyReminderChecks.Run(Check);
await ResourceChecks.Run(Check);
await DeliveryChecks.Run(Check);
await DeletionChecks.Run(Check);
await MoveChecks.Run(Check);
await EventAttachmentChecks.Run(Check);
await OccurrenceEditChecks.Run(Check);
await PointAndProxyChecks.Run(Check);
await SeriesChecks.Run(Check);
RecurrenceRuleChecks.Run(Check);
await LocalSeriesChecks.Run(Check);
await SubscriptionChecks.Run(Check);
Console.WriteLine($"Passed {passed} isolated iCloud checks");
