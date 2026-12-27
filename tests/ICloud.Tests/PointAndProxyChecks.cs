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
        check(!text.Contains("DTEND") && current.Editable && current.Data == data,
            "Timed DTSTART alone round-trips without an invented end");
        var span = data with { When = new(at, at.AddHours(2), "UTC") };
        var extended = Read(EventDocument.Patch(current, span, at));
        check(extended.Data == span && Read(EventDocument.Patch(extended, data, at)).Data == data,
            "Patching an event adds or removes DTEND");
        var daily = text.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=3\r\nEND:VEVENT");
        var days = EventDocument.ReadSubscription(calendar, daily, at, at.AddDays(2), default, null);
        check(days.Events.Count == 2 && days.Events.All(e => e.Start == e.End) &&
            days.Events[0].Start == at && days.Events[1].Start == at.AddDays(1),
            "Point recurrence includes the left midnight and excludes the right midnight");
        check(EventSpan.Intersects(at, at, at, at.AddDays(1)) &&
            !EventSpan.Intersects(at, at, at.AddDays(-1), at) &&
            !EventSpan.Intersects(at.AddHours(-1), at, at, at.AddHours(1)), "Point and span boundaries");
        check(SimpleEvent.Parse(calendar, text.Replace("END:VEVENT", "DTEND:20310101T000000Z\r\nEND:VEVENT")) == null,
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
        foreach (var ips in new IPAddress[][] { [], [ip, IPAddress.Loopback], [IPAddress.IPv6Loopback],
            [IPAddress.Parse("192.168.1.2")], [ip, IPAddress.Parse("169.254.169.254")] })
        {
            try { IcsSubscription.ResolveRoute("calendar.example", ips, Proxy); throw new Exception("Private address"); }
            catch (HttpRequestException) { check(calls == 0, "Validate all results before proxy lookup"); }
        }
        check(IcsSubscription.ResolveRoute("calendar.example", [ip], null) == null &&
            IcsSubscription.ResolveRoute("calendar.example", [ip], origin => origin) == null &&
            IcsSubscription.ResolveRoute("calendar.example", [ip, v6], Proxy) == via && calls == 1,
            "Direct, system bypass and local proxy routes remain distinct");
        foreach (var address in new[] { ip, v6 })
        {
            using var reply = new Reply("HTTP/1.1 200 Connection established\r\nServer: mock\r\n\r\n");
            var host = new IPEndPoint(address, 443).ToString();
            check(await IcsSubscription.EstablishTunnelAsync(reply, address, default) &&
                Encoding.ASCII.GetString(reply.ToArray()) == $"CONNECT {host} HTTP/1.1\r\nHost: {host}\r\n\r\n",
                "The only tunnel target is the vetted numeric address");
        }
        foreach (var reply in new[] { "HTTP/1.1 407 Auth\r\n\r\n", "HTTP/1.1 302 Redirect\r\n\r\n",
            "HTTP/1.1 200 OK\r\n", "HTTP/1.1 200 OK\r\n" + new string('X', 8200) })
        {
            using var wire = new Reply(reply);
            try { await IcsSubscription.EstablishTunnelAsync(wire, ip, default); throw new Exception("Unsafe CONNECT"); }
            catch (HttpRequestException) { check(true, "Refused or malformed proxy response fails closed"); }
        }
    }
}
