using System.Net;
using System.Text;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class PointAndProxyChecks
{
    private sealed class Reply(string text) : MemoryStream
    {
        private readonly MemoryStream input = new(Encoding.ASCII.GetBytes(text));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            input.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], ct);
    }

    internal static async Task Run(Action<bool, string> check)
    {
        var calendar = new CloudCalendar("test", new Uri("https://calendar.example/"), "Fixture", null, true);
        var at = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var data = new ItemData("test", "Instant", When: new(at, at, "UTC"));
        var text = EventDocument.Create("point", data, at);
        RemoteItem Read(string content) => EventDocument.Read(calendar, "test", "/point.ics", "\"v1\"", content);
        var current = Read(text);
        check(!text.Contains("DTEND") && text.Contains("DURATION:PT0S") && current.Editable && current.Data == data,
            "An instant round-trips with zero duration and no invented end");
        var plain = text.Replace("DURATION:PT0S\r\n", "");
        check(Read(plain).Data == data && Read(plain).Editable, "Older DTSTART-only events remain editable");
        check(SimpleEvent.Parse(calendar, text.Replace("DURATION:PT0S", "DURATION:PT0S\r\nDURATION:PT0S")) == null &&
            SimpleEvent.Parse(calendar, text.Replace("DTSTART:20310101T000000Z", "DTSTART;VALUE=DATE:20310101")) == null,
            "Zero duration cannot override a second duration or turn an all-day date into a point");
        var span = data with { When = new(at, at.AddHours(2), "UTC") };
        var extended = Read(EventDocument.Patch(current, span, at));
        check(extended.Data == span && Read(EventDocument.Patch(extended, data, at)).Data == data,
            "Patching an event adds or removes DTEND");
        var daily = plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=3\r\nEND:VEVENT");
        var days = EventDocument.ReadSubscription(calendar, daily, at, at.AddDays(2), default, null);
        check(days.Events.Count == 2 && days.Events.All(e => e.Start == e.End) &&
            days.Events[0].Start == at && days.Events[1].Start == at.AddDays(1),
            "Point recurrence includes the left midnight and excludes the right midnight");
        check(EventSpan.Intersects(at, at, at, at.AddDays(1)) &&
            !EventSpan.Intersects(at, at, at.AddDays(-1), at) &&
            !EventSpan.Intersects(at.AddHours(-1), at, at, at.AddHours(1)), "Point and span boundaries");
        check(SimpleEvent.Parse(calendar, plain.Replace("END:VEVENT", "DTEND:20310101T000000Z\r\nEND:VEVENT")) == null,
            "An explicit nonpositive interval is still invalid");

        var via = new Uri("http://127.0.0.1:8000");
        var ip = IPAddress.Parse("1.1.1.1");
        var v6 = IPAddress.Parse("2606:4700:4700::1111");
        var calls = 0;
        Uri Proxy(Uri origin)
        {
            check(origin.AbsoluteUri == "https://calendar.example/", "Never pass feed keys to proxy resolution");
            calls++;
            return via;
        }
        foreach (bool byName in new[] { false, true })
        foreach (var ips in new IPAddress[][] { [], [ip, IPAddress.Loopback], [IPAddress.IPv6Loopback],
            [IPAddress.Parse("192.168.1.2")], [ip, IPAddress.Parse("169.254.169.254")], [ip, IPAddress.Parse("fc00::1")] })
        {
            try { IcsSubscription.ResolveRoute("calendar.example", ips, Proxy, byName); throw new Exception("Private address"); }
            catch (HttpRequestException) { check(calls == 0, "Validate all results before proxy lookup"); }
        }
        check(IcsSubscription.ResolveRoute("calendar.example", [ip], null, true) == null &&
            IcsSubscription.ResolveRoute("calendar.example", [ip], origin => origin, true) == null &&
            IcsSubscription.ResolveRoute("calendar.example", [ip], _ => null, true) == null && calls == 0,
            "No proxy or a system bypass always takes the validated direct route");
        var pinned = IcsSubscription.ResolveRoute("calendar.example", [v6, ip], Proxy)!;
        check(pinned.Server == via && calls == 1 &&
            pinned.Targets.SequenceEqual(new EndPoint[] { new IPEndPoint(ip, 443), new IPEndPoint(v6, 443) }),
            "Existing proxy settings keep the numeric targets with IPv4 first");
        var named = IcsSubscription.ResolveRoute("calendar.example", [ip, v6], Proxy, resolveAtProxy: true)!;
        check(named.Server == via && calls == 2 &&
            named.Targets is [DnsEndPoint { Host: "calendar.example", Port: 443 }],
            "Proxy DNS sends one host target with no numeric retries");
        var idn = IcsSubscription.ResolveRoute("例子.example.", [ip], _ => via, true)!;
        foreach (var (target, host) in new (EndPoint, string)[]
            {
                (pinned.Targets[0], "1.1.1.1:443"), (pinned.Targets[1], "[2606:4700:4700::1111]:443"),
                (named.Targets.Single(), "calendar.example:443"), (idn.Targets.Single(), "xn--fsqu00a.example:443")
            })
        {
            using var reply = new Reply("HTTP/1.1 200 Connection established\r\nServer: mock\r\n\r\n");
            check(await IcsSubscription.EstablishTunnelAsync(reply, target, default) &&
                Encoding.ASCII.GetString(reply.ToArray()) == $"CONNECT {host} HTTP/1.1\r\nHost: {host}\r\n\r\n",
                "CONNECT and Host only contain the selected ASCII authority");
        }
        foreach (var invalid in new EndPoint[] { new DnsEndPoint("calendar.example", 80),
            new DnsEndPoint("localhost", 443), new DnsEndPoint("calendar.local", 443),
            new DnsEndPoint("calendar.example/a.ics?key=fixture", 443),
            new DnsEndPoint("calendar.example\r\nX-Fake: 1", 443), new DnsEndPoint("127.0.0.1", 443),
            new IPEndPoint(IPAddress.Loopback, 443) })
        {
            using var wire = new Reply("");
            try { await IcsSubscription.EstablishTunnelAsync(wire, invalid, default); throw new Exception("Unsafe target"); }
            catch (HttpRequestException) { check(wire.Length == 0, "No malformed or private authority reaches the proxy"); }
        }
        foreach (var target in new[] { pinned.Targets[0], named.Targets[0] })
        foreach (var reply in new[] { "HTTP/1.1 407 Auth\r\n\r\n", "HTTP/1.1 302 Redirect\r\n\r\n",
            "HTTP/1.1 200 OK\r\n", "HTTP/1.1 200 OK\r\n" + new string('X', 8200) })
        {
            using var wire = new Reply(reply);
            try { await IcsSubscription.EstablishTunnelAsync(wire, target, default); throw new Exception("Unsafe CONNECT"); }
            catch (HttpRequestException) { check(true, "Refused or malformed proxy response fails closed"); }
        }
    }
}
