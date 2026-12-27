using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class SubscriptionChecks
{
    private const string Url = "https://calendar.example/demo.ics?key=fixture-only";
    private const string Feed = """
        BEGIN:VCALENDAR
        VERSION:2.0
        METHOD:PUBLISH
        BEGIN:VTIMEZONE
        TZID:Asia/Shanghai
        END:VTIMEZONE
        BEGIN:VTODO
        SUMMARY:Not an event
        END:VTODO
        BEGIN:VEVENT
        UID:first
        RECURRENCE-ID:20310104T120000Z
        STATUS:CANCELLED
        END:VEVENT
        BEGIN:VEVENT
        UID:normal
        SUMMARY:示例\,
         日程
        DTSTART;TZID=Asia/Shanghai:20310102T093000
        DURATION:PT30M
        BEGIN:VALARM
        SUMMARY:Ignore alarm
        TRIGGER:-PT5M
        END:VALARM
        END:VEVENT
        BEGIN:VEVENT
        UID:first
        SUMMARY:同名
        DTSTART:20310102T120000Z
        DTEND:20310102T130000Z
        RRULE:FREQ=DAILY;COUNT=5
        EXDATE:20310105T120000Z
        END:VEVENT
        BEGIN:VEVENT
        UID:holiday
        SUMMARY:假期
        DTSTART;VALUE=DATE:20310108
        END:VEVENT
        BEGIN:VEVENT
        UID:second
        SUMMARY:同名
        DTSTART:20310102T120000Z
        DTEND:20310102T130000Z
        RRULE:FREQ=DAILY;COUNT=2
        END:VEVENT
        BEGIN:VEVENT
        UID:first
        RECURRENCE-ID:20310103T120000Z
        DTSTART:20310103T160000Z
        SUMMARY:临时改期
        END:VEVENT
        BEGIN:VEVENT
        UID:outside
        DTSTART:20310111T000000Z
        DTEND:20310111T010000Z
        END:VEVENT
        END:VCALENDAR
        """;

    private sealed class FeedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Sent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization != null ||
                request.Headers.Contains("Cookie") || request.Content != null || request.RequestUri!.Scheme != "https")
                throw new InvalidOperationException("Expected a credential-free HTTPS GET");
            Sent++;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Ok(string text) => new() { Content = new StringContent(text) };

    private static async Task CheckHolidays(DateTimeOffset from, Action<bool, string> check)
    {
        const string sample = """
            BEGIN:VEVENT
            UID:rest
            SUMMARY;LANGUAGE=zh_CN:示例假期
            DTSTART;VALUE=DATE:20310103
            DTEND;VALUE=DATE:20310106
            X-APPLE-SPECIAL-DAY:WORK-HOLIDAY
            END:VEVENT
            """;
        string copy = sample;
        using var response = new FeedHandler(_ => Ok($"""
            BEGIN:VCALENDAR
            VERSION:2.0
            {sample}
            {copy}
            BEGIN:VEVENT
            UID:work
            SUMMARY:示例工作日
            DTSTART;VALUE=DATE:20310106
            X-APPLE-SPECIAL-DAY:ALTERNATE-WORKDAY
            END:VEVENT
            BEGIN:VEVENT
            UID:festival
            SUMMARY:字面（休）
            DTSTART;VALUE=DATE:20310107
            RRULE:FREQ=YEARLY;COUNT=2
            END:VEVENT
            BEGIN:VEVENT
            UID:term
            SUMMARY:立春
            DTSTART;VALUE=DATE:20310108
            END:VEVENT
            END:VCALENDAR
            """));
        const string cn = "https://calendars.icloud.com/holidays/cn_zh.ics";
        var feed = new IcsSubscription("renamed", cn.Replace("https:", "webcal:"), response);
        var page = await feed.ReadAsync(from, from.AddYears(3));
        check(feed.Holidays?.Mainland == true && page.UnsupportedCount == 0 && page.Events.Count == 5 &&
            page.Events.Select(e => e.Holiday).SequenceEqual([HolidayKind.DayOff, HolidayKind.Workday,
                HolidayKind.Observance, HolidayKind.SolarTerm, HolidayKind.Observance]) &&
            page.Events[0].End == page.Events[1].Start, "Apple markers, exact duplicates, solar terms and annual holidays");
        var us = new IcsSubscription("US", "https://calendars.icloud.com/holidays/us_en.ics", response);
        check((await us.ReadAsync(from, from.AddDays(10))).Events.All(e => e.Holiday == HolidayKind.Observance),
            "Other regions do not inherit Mainland work schedules");
        var other = new IcsSubscription("中国大陆节假日", cn + "?other", response);
        var custom = await other.ReadAsync(from, from.AddDays(10));
        check(other.Holidays == null && custom.UnsupportedCount == 1 &&
            custom.Events.All(e => e.Holiday == HolidayKind.None), "Custom links and titles never opt in to Apple day marks");
        copy = sample.Replace("假期", "冲突");
        check((await feed.ReadAsync(from, from.AddDays(10))).UnsupportedCount == 1, "Ambiguous holiday UID still rejected");
    }

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };

    internal static async Task Run(Action<bool, string> check)
    {
        var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var until = from.AddDays(10);
        await CheckHolidays(from, check);
        string text = Feed;
        using var handler = new FeedHandler(request => request.RequestUri!.AbsoluteUri == Url
            ? Redirect("/actual.ics") : Ok("\uFEFF" + text));
        var feed = new IcsSubscription(" 示例 ", Url.Replace("https:", "webcal:"), handler);
        var calendar = feed.Calendar;
        check(!calendar.CanWrite && calendar.Name == "示例" && calendar.Id == new IcsSubscription("改名", Url).Calendar.Id &&
            calendar.Id != new IcsSubscription("示例", Url + "2").Calendar.Id &&
            !(calendar.Address.AbsoluteUri + calendar.Id + calendar).Contains("fixture-only"),
            "Stable read-only webcal identity keeps the secret out of calendar projections");
        var snapshot = await feed.ReadAsync(from, until);
        check(handler.Sent == 2 && snapshot.UnsupportedCount == 0 && snapshot.Events.Count == 7 &&
            snapshot.Events.All(e => ReferenceEquals(e.Calendar, calendar)), "One HTTPS feed and same-site redirect");
        check(snapshot.Events[0] is { Title: "示例,日程", Recurring: false, SeriesId: null, ReminderMinutes: null } plain &&
            plain.Start == from.AddDays(1).AddMinutes(90) && plain.End - plain.Start == TimeSpan.FromMinutes(30),
            "Folded text, zone and duration without importing any alarms or tasks");
        check(snapshot.Events[^1] is { Title: "假期", AllDay: true } holiday &&
            holiday.End.Date == holiday.Start.Date.AddDays(1), "DATE defaults to one day, upper bound is exclusive");
        check(snapshot.Events.Where(e => e.SeriesId == "first").Select(e => e.Start.UtcDateTime.ToString("ddHH"))
                .SequenceEqual(["0212", "0316", "0612"]) &&
            snapshot.Events.Count(e => e.SeriesId == "second") == 2 &&
            snapshot.Events.Single(e => e.Title == "临时改期").SeriesId == "first",
            "Interleaved series are keyed by UID with overrides, exclusions and cancellations");
        try
        {
            snapshot.ForSync(new SourceBinding("feed", SourceKind.ICloud, calendar.Id, calendar.Name));
            throw new InvalidOperationException("Unexpected sync resources");
        }
        catch (ChangeRejected) { check(true, "No CalDAV sync or mutation resources"); }
        text = Feed.Replace("UID:normal", "UID:holiday").Replace("UID:outside", "SUMMARY:Missing ID")
            .Replace("DAILY;COUNT=2", "HOURLY;COUNT=2");
        var changed = await feed.ReadAsync(from, until);
        check(changed.Events.Count == 3 && changed.SkipCounts[SkipReason.Structure] == 2 &&
            changed.SkipCounts[SkipReason.Recurrence] == 1 && changed.SkipDetails.Count == 3 &&
            snapshot.Events.Count == 7, "Invalid components are isolated on the next refresh");
        text = "BEGIN:VCALENDAR\nVERSION:2.0\nEND:VCALENDAR";
        check((await feed.ReadAsync(from, until)).Events.Count == 0, "Empty feed clears prior events");
        text = text.Replace("END:VCALENDAR", string.Concat(Enumerable.Range(0, 520).Select(i =>
            $"BEGIN:VEVENT\nUID:entry-{i}\nDTSTART;VALUE=DATE:20310103\nEND:VEVENT\n")) + "END:VCALENDAR");
        check((await feed.ReadAsync(from, until)).Events.Count == 520, "Feed limit differs from single-series limit");
        text = Feed.Replace("DTSTART;TZID=Asia/Shanghai", "DTSTART;TZID=Bad/Zone");
        var partial = await feed.ReadAsync(from, until);
        check(partial.Events.Count == 6 && partial.SkipDetails is [{ Title: "示例,日程", Reason: SkipReason.Time }],
            "Bad times do not hide unrelated events or expose nested alarm text");
        foreach (var url in new[] { "http://calendar.example", "file:///test.ics", "https://127.0.0.1/",
            "https://[::1]/", "https://calendar.local./", "https://name:fixture-only@calendar.example/",
            "https://machine/", "https://calendar.example:8888/", Url + "#fragment", "https://test.localhost" })
        {
            try { _ = new IcsSubscription("测试", url); throw new Exception("Unsafe subscription URL accepted"); }
            catch (CalDavException ex) { check(!ex.Message.Contains("fixture-only"), "URL rejected without echoing it"); }
        }
        foreach (string ip in new[] { "0.0.0.0", "10.0.1.2", "100.64.0.1", "127.9.0.1", "169.254.169.254",
            "172.18.1.2", "192.168.2.9", "198.18.2.3", "224.0.0.1", "255.255.255.255", "::1", "fe80::1", "fc00::1",
            "::ffff:127.0.0.1", "64:ff9b::7f00:1", "2002:7f00:1::1", "2001:db8::1" })
            check(!IcsSubscription.PublicAddress(IPAddress.Parse(ip)), "Only globally routable DNS results");
        check(IcsSubscription.PublicAddress(IPAddress.Parse("1.1.1.1")) &&
            IcsSubscription.PublicAddress(IPAddress.Parse("2606:4700:4700::1111")), "Public v4 and v6 recognized offline");

        async Task Reject(Func<HttpResponseMessage> reply, int expected = 1)
        {
            using var fake = new FeedHandler(_ => reply());
            try
            {
                await new IcsSubscription("测试", Url, fake).ReadAsync(from, until);
                throw new Exception("Invalid response was accepted");
            }
            catch (CalDavException ex)
            {
                check(fake.Sent == expected && !ex.ToString().Contains("fixture-only"),
                    "Bad response is bounded and reports no private URL");
            }
        }
        await Reject(() => Redirect("https://other.example/fixture-only"));
        await Reject(() => Redirect("http://calendar.example/fixture-only"));
        await Reject(() => Redirect("https://calendar.example:444/fixture-only"));
        await Reject(() => Redirect("https://fixture-only@calendar.example/path"));
        await Reject(() => Redirect("/loop"), 4);
        await Reject(() => throw new HttpRequestException(Url));
        await Reject(() => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StringContent(Feed) });
        await Reject(() => Ok("<html>fixture-only</html>"));
        await Reject(() => Ok(Feed.Replace("END:VCALENDAR", "")));
        await Reject(() => Ok(Feed.Replace("METHOD:PUBLISH", "METHOD:CANCEL")));
        await Reject(() => new HttpResponseMessage { Content = new ByteArrayContent([0xFF]) });
        await Reject(() => Ok(Feed + new string(' ', 4 * 1024 * 1024)));
        using var slow = new FeedHandler(request => throw new OperationCanceledException(request.RequestUri!.AbsoluteUri));
        foreach (var (proxy, dns, hint) in new[] { (false, false, "选择系统代理"), (true, false, "由代理解析域名"),
            (true, true, "检查系统代理") })
        {
            try
            {
                await new IcsSubscription("测试", Url, slow).ReadAsync(from, until, default, proxy, dns);
                throw new InvalidOperationException("Missing timeout");
            }
            catch (CalDavException ex)
            {
                check(ex.Retryable && ex.Message.Contains(hint) && !ex.ToString().Contains("fixture-only"),
                    "Timeout guidance reflects the chosen connection mode without echoing URLs");
            }
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        int before = handler.Sent;
        try { await feed.ReadAsync(from, until, cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { check(handler.Sent == before, "No requests after cancellation"); }
    }
}
