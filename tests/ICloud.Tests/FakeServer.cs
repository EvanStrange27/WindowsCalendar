using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

internal sealed class FakeServer : HttpMessageHandler
{
    internal const string Home = "/test/calendars/";
    internal string WorkId = "work";
    internal string ExpectedWritePath { get; init; } = Home + "work/";
    internal bool Writable = true;
    internal bool BindOnly { get; set; }
    internal bool Duplicate { get; set; }
    internal bool OnlyStored { get; set; }
    internal bool LoseResponse { get; set; }
    internal bool RetainMoveName { get; set; }
    internal bool Conflict { get; set; }
    internal int Sent;
    internal int PutCount;
    internal int MoveCount;
    internal HttpStatusCode? RefuseMove { get; set; }
    internal bool AlterCopy { get; set; }
    private Uri? copyAddress;
    private string? copyBody;
    internal int DeleteCount;
    internal int DeletionReads;
    private Uri? deleted;
    internal string? Stored;
    internal Uri? Address;
    internal string Tag = "\"1\"";
    internal string QueryTag = "\"sample\"";
    internal HashSet<string> Queried { get; } = [];
    internal Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
    internal string? RegionHost { get; set; }
    internal string Principal = "/test/";
    internal string CalendarHome = Home;
    internal bool Partial { get; set; }
    internal bool WrongMember { get; set; }
    internal string ExpectedStart = "20310101T000000Z";
    internal string[] ExtraResources = [];
    internal string? OriginalSeries { get; set; }
    internal string? Expanded { get; set; }
    internal string? ExpandedTag { get; set; }
    internal HttpStatusCode? ExpansionError { get; set; }
    internal string? ExpansionRange { get; private set; }

    private static string Row(string href, string properties) => $"""
        <d:response>
          <d:href>{href}</d:href><d:propstat><d:prop>{properties}</d:prop>
          <d:status>HTTP/1.1 200 OK</d:status></d:propstat>
          <d:propstat><d:prop><d:current-user-privilege-set><d:privilege><d:all/></d:privilege>
          </d:current-user-privilege-set></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat>
        </d:response>
        """;

    private static HttpResponseMessage Xml(string rows) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent($"""
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:a="http://apple.com/ns/ical/">
            {rows}
            </d:multistatus>
            """)
    };

    private static string Book(string id, string name, bool writable, string component = "VEVENT", bool bindOnly = false) =>
        Row(Home + id + "/", $"""
            <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
            <d:displayname>{name}</d:displayname><a:calendar-color>#2244CCFF</a:calendar-color>
            <c:supported-calendar-component-set><c:comp name="{component}"/></c:supported-calendar-component-set>
            <d:current-user-privilege-set><d:privilege><d:read/></d:privilege>
            {(bindOnly ? "<d:privilege><d:bind/></d:privilege><d:privilege><d:write-content/></d:privilege>" :
                writable ? "<d:privilege><d:write/></d:privilege>" : "")}</d:current-user-privilege-set>
            """);

    private HttpResponseMessage Discover(string path) => path switch
    {
        "/" => Xml(Row("/", $"<d:current-user-principal><d:href>{Principal}</d:href></d:current-user-principal>")),
        "/test/" => Xml(Row(path, $"<c:calendar-home-set><d:href>{CalendarHome}</d:href></c:calendar-home-set>")),
        Home => Xml(Book("private", "生活", true) + Book(WorkId, "工作", Writable, bindOnly: BindOnly) +
            Book("shared", "共享", false) + Book("reminders", "待办", true, "VTODO") +
            (Duplicate ? Book("other", "工作", false) : "")),
        _ => throw new InvalidOperationException("Unexpected PROPFIND")
    };

    private HttpResponseMessage Report(string path, XElement body)
    {
        Queried.Add(path);
        if (OnlyStored)
        {
            if (Address == null || Stored == null || !Address.AbsolutePath.StartsWith(path, StringComparison.Ordinal))
                return Xml("");
            var detail = "";
            if (body.Name.LocalName == "calendar-multiget")
            {
                if (body.Elements(XName.Get("href", "DAV:")).Single().Value != Address.AbsolutePath)
                    throw new InvalidOperationException("Crossed a calendar boundary");
                detail = new XElement(XName.Get("calendar-data", "urn:ietf:params:xml:ns:caldav"), Stored).ToString();
            }
            return Xml(Row(Address.AbsolutePath, $"<d:getetag>{Tag}</d:getetag>" + detail));
        }
        string tag = $"<d:getetag>{QueryTag}</d:getetag>";
        var href = (WrongMember ? Home + "other/" : path) + "meeting.ics";
        string ExtraRows(bool withData) => string.Concat(ExtraResources.Select((ics, i) =>
            Row(path + $"sample-{i}.ics", tag + (withData ?
                new XElement(XName.Get("calendar-data", "urn:ietf:params:xml:ns:caldav"), ics).ToString() : ""))));
        if (body.Name.LocalName == "calendar-query")
        {
            var range = body.Descendants().Single(p => p.Name.LocalName == "time-range");
            if ((string?)range.Attribute("start") != ExpectedStart)
                throw new InvalidOperationException("Unexpected query start");
            return Xml(Row(href, tag) + ExtraRows(false));
        }
        if (body.Name.LocalName != "calendar-multiget" || body.Element(XName.Get("href", "DAV:"))?.Value != href)
            throw new InvalidOperationException("Expected multiget of selected member");
        var recurring = path.EndsWith("/private/", StringComparison.Ordinal);
        if (body.Descendants(XName.Get("expand", "urn:ietf:params:xml:ns:caldav")).SingleOrDefault() is { } expand)
        {
            if (!recurring || expand.Parent?.Name.LocalName != "calendar-data")
                throw new InvalidOperationException("Unexpected expansion");
            ExpansionRange = $"{expand.Attribute("start")?.Value}/{expand.Attribute("end")?.Value}";
            if (ExpansionError != null) return new HttpResponseMessage(ExpansionError.Value);
            if (Expanded != null)
                return Xml(Row(href, $"<d:getetag>{ExpandedTag ?? QueryTag}</d:getetag>" +
                    new XElement(XName.Get("calendar-data", "urn:ietf:params:xml:ns:caldav"), Expanded)));
        }
        var data = """
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            UID:meeting
            DTSTART:20310102T080000Z
            DTEND:20310102T093000Z
            SUMMARY:Review\,
             plan
            BEGIN:VALARM
            SUMMARY:Alarm
            END:VALARM
            END:VEVENT
            END:VCALENDAR
            """;
        if (recurring) data = OriginalSeries ?? data.Replace("END:VEVENT", "RRULE:FREQ=DAILY\nEND:VEVENT");
        return Xml(Partial ? "" : Row(href, tag +
            new XElement(XName.Get("calendar-data", "urn:ietf:params:xml:ns:caldav"), data)) +
            (body.Elements(XName.Get("href", "DAV:")).Skip(1).Any() ? ExtraRows(true) : ""));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Sent++;
        if (request.Headers.Authorization?.Scheme != "Basic") throw new InvalidOperationException("Missing auth");
        if (Override?.Invoke(request) is { } reply) return reply;
        var uri = request.RequestUri!;
        if (RegionHost is not null && uri.Host != RegionHost)
            throw new InvalidOperationException("Unexpected region");
        switch (request.Method.Method)
        {
            case "PROPFIND": return Discover(uri.AbsolutePath);
            case "REPORT": return Report(uri.AbsolutePath, XElement.Parse(await request.Content!.ReadAsStringAsync(ct)));
            case "MOVE":
                MoveCount++;
                var destination = new Uri(request.Headers.GetValues("Destination").Single());
                if (uri != Address || request.Headers.IfMatch.Single().ToString() != Tag ||
                    request.Headers.GetValues("Overwrite").Single() != "F" || request.Content != null ||
                    !destination.AbsolutePath.StartsWith(Home + (uri.AbsolutePath.Contains("/work/") ? "private/" : "work/")))
                    throw new InvalidOperationException("Unexpected move");
                if (RefuseMove.HasValue) return new HttpResponseMessage(RefuseMove.Value);
                deleted = Address;
                Address = RetainMoveName ? new Uri(destination, uri.Segments[^1]) : destination;
                Tag = "\"moved\"";
                if (LoseResponse) throw new TaskCanceledException("Simulated move response loss");
                return new HttpResponseMessage(HttpStatusCode.Created);
            case "PUT" when MoveCount > 0 && uri.AbsolutePath.Contains("/wcal-move-"):
                PutCount++;
                if (uri == Address || copyAddress != null || request.Headers.IfNoneMatch.Single().Tag != "*")
                    throw new InvalidOperationException("Unsafe copy");
                copyAddress = uri;
                copyBody = await request.Content!.ReadAsStringAsync(ct);
                if (copyBody != Stored) throw new InvalidOperationException("Lossy copy");
                if (AlterCopy) copyBody = copyBody.Replace("END:VEVENT", "X-FIELD:changed\r\nEND:VEVENT");
                return new HttpResponseMessage(HttpStatusCode.Created);
            case "GET" when uri == copyAddress:
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(copyBody!), Headers = { ETag = EntityTagHeaderValue.Parse("\"copy\"") }
                };
            case "GET" when uri == Address:
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Stored!),
                    Headers = { ETag = EntityTagHeaderValue.Parse(Tag) }
                };
            case "GET" when uri == deleted:
                DeletionReads++;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            case "GET" when RetainMoveName && uri.AbsolutePath.Contains("/wcal-move-"):
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            case "DELETE":
                DeleteCount++;
                if (uri != Address || request.Content != null || request.Headers.IfMatch.Single().ToString() != Tag ||
                    request.Headers.GetValues("Schedule-Reply").Single() != "F")
                    throw new InvalidOperationException("Unexpected resource or unsafe deletion");
                if (Conflict) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                if (copyAddress != null && request.Headers.GetValues("If").Single() != $"<{copyAddress.AbsoluteUri}> ([\"copy\"])")
                    throw new InvalidOperationException("Missing destination condition");
                deleted = Address;
                Address = null;
                Stored = null;
                if (LoseResponse) throw new TaskCanceledException("Simulated deletion response loss");
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case "PUT":
                PutCount++;
                if (!uri.AbsolutePath.StartsWith(ExpectedWritePath, StringComparison.Ordinal))
                    throw new InvalidOperationException("Unexpected write target");
                if (Address is null)
                {
                    if (request.Headers.IfNoneMatch.Single().Tag != "*")
                        throw new InvalidOperationException("Missing create precondition");
                    Address = uri;
                }
                else if (uri != Address || request.Headers.IfMatch.Single().ToString() != Tag)
                    throw new InvalidOperationException("Unexpected resource or stale edit");
                if (Conflict) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                Stored = await request.Content!.ReadAsStringAsync(ct);
                Tag = $"\"{PutCount}\"";
                if (LoseResponse) throw new TaskCanceledException("Simulated response loss");
                return new HttpResponseMessage(HttpStatusCode.Created);
            default: throw new InvalidOperationException("Unexpected request");
        }
    }
}
