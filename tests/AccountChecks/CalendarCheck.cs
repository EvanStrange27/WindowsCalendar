using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using WindowsCalendar.ICloud;

namespace AccountChecks;

internal enum EventStage { Prepared, Creating, Created, Updating, Updated, Conflict }
internal sealed record EventRecord(Guid Operation, string CalendarId, DateTimeOffset Start,
    EventStage Stage = EventStage.Prepared, string? Tag = null, DateTimeOffset? VerifiedEnd = null)
{
    internal string Code => Operation.ToString("N")[..10].ToUpperInvariant();
    internal string Uid => $"wcal-{Operation:N}";
    internal string Title => $"WindowsCalendar 日程测试 {Code}";
}

internal sealed record EventStatus(EventRecord Record, DateTimeOffset Start, DateTimeOffset End, bool HasLocation);

// An opt-in, fixed single-resource experiment. No arbitrary URI, attendees, delete or retry.
internal sealed class CalendarCheck : IDisposable
{
    private readonly ICloudClient reader;
    private readonly HttpClient http;
    private readonly Receipt<EventRecord> receipt;
    private readonly Uri root;

    internal CalendarCheck(Receipt<EventRecord> receipt, string account, string password, bool china,
        HttpMessageHandler? handler = null)
    {
        this.receipt = receipt;
        root = new Uri(china ? "https://caldav.icloud.com.cn/" : "https://caldav.icloud.com/");
        reader = new ICloudClient(account, password, china, handler);
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false },
            disposeHandler: handler == null)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 128 * 1024
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Trim() + ":" + password)));
    }

    private async Task<CloudCalendar> TargetAsync(CancellationToken ct)
    {
        var calendars = await reader.DiscoverAsync(ct);
        var target = CalendarSelection.SuggestDefault(calendars);
        if (target == null) throw new GuardFailure("需要唯一且可写的「工作」日历。");
        if (receipt.Read() is { } record && record.CalendarId != target.Id)
            throw new GuardFailure("账户或日历标识已改变，已停止。");
        return target;
    }

    internal async Task<EventRecord> PrepareAsync(CancellationToken ct)
    {
        var target = await TargetAsync(ct);
        if (receipt.Read() is { } known) return known;
        var record = new EventRecord(Guid.NewGuid(), target.Id, DateTime.Today.AddDays(1).AddHours(10));
        receipt.Save(record);
        return record;
    }

    private EventRecord Record() => receipt.Read() ?? throw new GuardFailure("请先核对目标。");

    private Uri Resource(CloudCalendar target, EventRecord record)
    {
        Guard.Require(target.Id == record.CalendarId, "目标已改变。");
        var parent = DavTransport.Resolve(root, target.Address.AbsoluteUri);
        return DavTransport.Child(parent, record.Uid + ".ics");
    }

    private static string Body(EventRecord record) => string.Join("\r\n",
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//WindowsCalendar//Account check//EN",
        "BEGIN:VEVENT", $"UID:{record.Uid}", $"DTSTAMP:{SimpleEvent.Utc(DateTimeOffset.UtcNow)}",
        $"DTSTART:{SimpleEvent.Utc(record.Start)}", $"DTEND:{SimpleEvent.Utc(record.Start.AddMinutes(15))}",
        "TRANSP:TRANSPARENT", $"SUMMARY:{record.Title}", "END:VEVENT", "END:VCALENDAR", "");

    private async Task PutAsync(CloudCalendar target, EventRecord record, string body,
        EntityTagHeaderValue? tag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Resource(target, record));
        request.Content = new StringContent(body, Encoding.UTF8, "text/calendar");
        if (tag == null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else request.Headers.IfMatch.Add(tag);
        ct.ThrowIfCancellationRequested();
        Guard.Require(Record().Stage == record.Stage, "提交阶段已变化，请只读核对。");
        receipt.Save(record with { Stage = tag == null ? EventStage.Creating : EventStage.Updating });
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            receipt.Save(record with { Stage = EventStage.Conflict });
        Guard.Require(response.IsSuccessStatusCode, response.StatusCode == HttpStatusCode.PreconditionFailed
            ? "版本冲突，已停止。请只读核对。" : $"写入未确认（{(int)response.StatusCode}），请只读核对。");
    }

    internal async Task<EventStatus> CreateAsync(CancellationToken ct)
    {
        var record = Record();
        Guard.Require(record.Stage == EventStage.Prepared, "已尝试创建，不能重复提交。");
        var target = await TargetAsync(ct);
        await PutAsync(target, record, Body(record), null, ct);
        return await InspectAsync(ct);
    }

    private sealed record Original(string Text, EntityTagHeaderValue Tag, CloudEvent Event, bool HasLocation);

    private async Task<Original> ReadAsync(CloudCalendar target, EventRecord record, CancellationToken ct)
    {
        using var response = await http.GetAsync(Resource(target, record), ct);
        Guard.Require(response.StatusCode == HttpStatusCode.OK, $"尚未读回原日程（{(int)response.StatusCode}）。");
        if (response.Headers.ETag is not { IsWeak: false, Tag: not "*" } tag)
            throw new GuardFailure("没有强版本标识，已停止。");
        var text = await response.Content.ReadAsStringAsync(ct);
        var lines = Regex.Replace(text, @"\r?\n[ \t]", "").ReplaceLineEndings("\n").Split('\n');
        var blocked = new[] { "ATTENDEE", "ORGANIZER", "METHOD", "ATTACH" };
        bool Is(string line, string property) =>
            line.StartsWith(property + ":", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith(property + ";", StringComparison.OrdinalIgnoreCase);
        var ids = lines.Where(l => Is(l, "UID")).ToArray();
        var locations = lines.Where(l => Is(l, "LOCATION")).ToArray();
        if (lines.Any(l => blocked.Any(p => Is(l, p))))
            throw new GuardFailure("已停止。日程含邀请、附件或调度字段。");
        if (lines.Any(l => l.Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase)))
            throw new GuardFailure("已停止。日程含提醒。");
        if (ids.Length != 1 || ids[0] != "UID:" + record.Uid)
            throw new GuardFailure("已停止。日程标识不符或不唯一。");
        // RRULE and RDATE can belong to a VTIMEZONE sibling. SimpleEvent checks the VEVENT.
        var item = SimpleEvent.Parse(target, text, out var reason);
        if (item == null)
            throw new GuardFailure(reason switch
            {
                SkipReason.Recurrence => "已停止。日程含重复或多实例。",
                SkipReason.Time => "已停止。无法确定原日程的时区或起止时间。",
                SkipReason.Cancelled => "已停止。日程已取消。",
                _ => "已停止。日程结构不符。"
            });
        if (item.Title != record.Title || lines.Count(l => Is(l, "SUMMARY")) != 1)
            throw new GuardFailure("已停止。日程标题不符或不唯一。");
        if (lines.Count(l => l == "END:VEVENT") != 1 || item.AllDay || locations.Length > 1)
            throw new GuardFailure("已停止。日程结构、全天或地点数量不符。");
        Guard.Require(locations.Length == 0 || locations[0] == "LOCATION:WindowsCalendar",
            "已有其他地点，停止覆盖。");
        return new Original(text, tag, item, locations.Length == 1);
    }

    internal async Task<EventStatus> InspectAsync(CancellationToken ct)
    {
        var record = Record();
        var current = await ReadAsync(await TargetAsync(ct), record, ct);
        if (record.Stage == EventStage.Creating)
        {
            Guard.Require(current.Event.Start == record.Start && current.Event.End == record.Start.AddMinutes(15) &&
                !current.HasLocation, "初始读回不符，请人工核对。");
            record = record with { Stage = EventStage.Created, Tag = current.Tag.ToString() };
            receipt.Save(record);
        }
        else if (record.Stage == EventStage.Updating)
        {
            Guard.Require(current.HasLocation && current.Event.Start == record.Start &&
                current.Event.End == record.VerifiedEnd, "地点或时间与预期不符，请只读核对。");
            record = record with { Stage = EventStage.Updated, Tag = current.Tag.ToString() };
            receipt.Save(record);
        }
        else if (record.Stage == EventStage.Created)
        {
            // A read is allowed to observe a phone change, but a stale view cannot submit it.
            record = record with { Tag = current.Tag.ToString() };
        }
        return new(record, current.Event.Start, current.Event.End, current.HasLocation);
    }

    internal async Task<EventStatus> AddLocationAsync(EventStatus displayed, CancellationToken ct)
    {
        var record = Record();
        Guard.Require(record.Stage == EventStage.Created && record.Operation == displayed.Record.Operation
            && !displayed.HasLocation, "无可提交的地点修改。");
        var target = await TargetAsync(ct);
        var original = await ReadAsync(target, record, ct);
        Guard.Require(!original.HasLocation && original.Tag.ToString() == displayed.Record.Tag &&
            original.Event.Start == displayed.Start && original.Event.End == displayed.End,
            "日程已变化，请先重新核对。");
        var text = original.Text;
        int end = text.IndexOf("\nEND:VEVENT", StringComparison.Ordinal);
        Guard.Require(end > 0 && end == text.LastIndexOf("\nEND:VEVENT", StringComparison.Ordinal),
            "不能安全修改原日程。");
        var newline = text[end - 1] == '\r' ? "\r\n" : "\n";
        text = text.Insert(end + 1, "LOCATION:WindowsCalendar" + newline);
        text = Regex.Replace(text, @"(?m)^DTSTAMP:\d{8}T\d{6}Z(?=\r?$)",
            "DTSTAMP:" + SimpleEvent.Utc(DateTimeOffset.UtcNow));
        await PutAsync(target, record with { Start = displayed.Start, VerifiedEnd = displayed.End },
            text, original.Tag, ct);
        return await InspectAsync(ct);
    }

    public void Dispose()
    {
        reader.Dispose();
        http.DefaultRequestHeaders.Authorization = null;
        http.Dispose();
    }
}
