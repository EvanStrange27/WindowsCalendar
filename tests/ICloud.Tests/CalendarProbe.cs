using System.Net;
using System.Net.Http.Headers;
using System.Text;
using WindowsCalendar.ICloud;

// This fixture accepts only the sealed in-memory server. There is no network transport for writes.
internal sealed class CalendarProbe(FakeServer server, CalendarSelection selection)
{
    private readonly string uid = $"wcal-{Guid.NewGuid():N}";
    private readonly string timestamp = SimpleEvent.Utc(DateTimeOffset.UtcNow);
    private bool dispatched;

    private string Body(DateTimeOffset start) => string.Join("\r\n",
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//WindowsCalendar//Probe//EN",
        "BEGIN:VEVENT", $"UID:{uid}", $"DTSTAMP:{timestamp}", $"DTSTART:{SimpleEvent.Utc(start)}",
        $"DTEND:{SimpleEvent.Utc(start.AddMinutes(30))}", "SUMMARY:WindowsCalendar probe",
        "END:VEVENT", "END:VCALENDAR", "");

    private async Task<CloudCalendar> ValidateAsync(CancellationToken ct)
    {
        using var client = new ICloudClient("fixture", "fixture-only", false, server);
        var current = selection.Rebind(await client.DiscoverAsync(ct));
        if (current.IsDefaultHidden) throw new CalDavException("默认日历已隐藏。");
        return current.ConfirmedDefault ?? throw new CalDavException("默认日历未确认。");
    }

    internal async Task<CloudEvent> CreateAsync(DateTimeOffset start, CancellationToken ct = default)
    {
        var target = await ValidateAsync(ct);
        if (dispatched) throw new CalDavException("已发送过新增请求，请先核对原日程。");
        dispatched = true;
        return await SaveAsync(target, start, null, ct);
    }

    internal async Task<(CloudEvent Event, EntityTagHeaderValue Tag)> CheckAsync(CancellationToken ct = default)
    {
        var target = await ValidateAsync(ct);
        return await FetchAsync(target, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, CloudCalendar target,
        CancellationToken ct, string? body = null, EntityTagHeaderValue? expected = null)
    {
        using var invoker = new HttpMessageInvoker(server, disposeHandler: false);
        using var request = new HttpRequestMessage(method, DavTransport.Child(target.Address, uid + ".ics"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", "fixture");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "text/calendar");
            if (expected is null)
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            else if (expected.IsWeak || expected.Tag == "*")
                throw new CalDavException("日程版本不可靠。");
            else
                request.Headers.IfMatch.Add(expected);
        }
        try
        {
            var response = await invoker.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return response;
            using (response)
                throw new CalDavException(response.StatusCode == HttpStatusCode.PreconditionFailed ?
                    "日程版本冲突。" : "测试请求失败。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CalDavException("模拟请求超时。");
        }
    }

    private async Task<(CloudEvent Event, EntityTagHeaderValue Tag)> FetchAsync(
        CloudCalendar target, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, target, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        var item = SimpleEvent.Parse(target, text);
        // Only the exact fixture can be edited. Any extra property, alarm, attendee or UID stops the probe.
        if (item is null || text != Body(item.Start) ||
            response.Headers.ETag is not { IsWeak: false, Tag: not "*" } tag)
            throw new CalDavException("测试日程已变化或版本不可靠，请人工核对。");
        return (item, tag);
    }

    internal async Task<CloudEvent> RescheduleAsync(EntityTagHeaderValue expected,
        DateTimeOffset start, CancellationToken ct = default)
    {
        var target = await ValidateAsync(ct);
        var (_, current) = await FetchAsync(target, ct);
        if (!current.Equals(expected))
            throw new CalDavException("日程版本冲突，请重新核对。");
        return await SaveAsync(target, start, current, ct);
    }

    private async Task<CloudEvent> SaveAsync(CloudCalendar target, DateTimeOffset start,
        EntityTagHeaderValue? expected, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Put, target, ct, Body(start), expected);
        var (saved, _) = await FetchAsync(target, ct);
        if (SimpleEvent.Utc(saved.Start) != SimpleEvent.Utc(start))
            throw new CalDavException("读回时间与预期不符，请人工核对。");
        return saved;
    }
}
