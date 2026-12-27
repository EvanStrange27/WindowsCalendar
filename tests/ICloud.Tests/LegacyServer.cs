using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

internal sealed class LegacyServer : HttpMessageHandler
{
    internal const string Id = "10000000-0000-4000-9000-000000000001";
    private const string Collection = "/home/" + Id + "/";
    private static readonly XNamespace Dav = "DAV:", Cal = "urn:ietf:params:xml:ns:caldav";
    internal string? Value;
    internal string Tag = "\"0\"";
    internal string Resource = "";
    internal int Writes, Reads;
    internal bool Conflict, Offline, ReadOnly, NoMatch, WrongPath, Racing, RejectLogin;
    private static XElement Row(string path, params XElement[] props) =>
        new(Dav + "response", new XElement(Dav + "href", path),
            new XElement(Dav + "propstat", new XElement(Dav + "prop", props),
                new XElement(Dav + "status", "HTTP/1.1 200 OK")));
    private static HttpResponseMessage Report(params XElement[] rows) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(new XElement(Dav + "multistatus", rows).ToString())
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        if (uri.Host != "caldav.icloud.com" || req.Headers.Authorization?.Scheme != "Basic")
            throw new InvalidOperationException();
        string path = uri.AbsolutePath;
        var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
        if (req.Method.Method == "PROPFIND")
        {
            Reads++;
            if (RejectLogin) return new(HttpStatusCode.Unauthorized);
            if (path == "/") return Report(Row(path, new XElement(Dav + "current-user-principal", new XElement(Dav + "href", "/u/"))));
            if (path == "/u/") return Report(Row(path, new XElement(Cal + "calendar-home-set", new XElement(Dav + "href", "/home/"))));
            XElement List(string href, string component) => Row(href,
                new XElement(Dav + "resourcetype", new XElement(Cal + "calendar")),
                new XElement(Cal + "supported-calendar-component-set", new XElement(Cal + "comp", new XAttribute("name", component))),
                new XElement(Dav + "current-user-privilege-set", new XElement(Dav + "privilege",
                    new XElement(Dav + (ReadOnly ? "read" : "write")))));
            return Report(List(NoMatch ? "/home/no-match/" : Collection, "VTODO"),
                List("/home/events/", "VEVENT"), List("/home/10000000-0000-4000-9000-000000000002/", "VTODO"));
        }
        if (req.Method.Method == "REPORT" && path == Collection && body.Contains("VTODO") && !body.Contains("VEVENT"))
        {
            var self = Row(Collection, new XElement(Dav + "getetag", "\"folder\""));
            return Value == null ? Report(self) : Report(self, Row(WrongPath ? "/home/other/a.ics" : Resource,
                new XElement(Dav + "getetag", Tag), new XElement(Cal + "calendar-data", Value)));
        }
        if (req.Method == HttpMethod.Get && path == Resource)
        {
            if (Value == null) return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Headers = { ETag = EntityTagHeaderValue.Parse(Racing ? "\"newer\"" : Tag) }, Content = new StringContent(Value) };
        }
        if (req.Method != HttpMethod.Put && req.Method != HttpMethod.Delete) throw new InvalidOperationException();
        Writes++;
        if (Value == null ? req.Headers.IfNoneMatch.Single().Tag != "*" || !path.StartsWith(Collection)
            : req.Headers.IfMatch.Single().ToString() != Tag || Resource != path)
            throw new InvalidOperationException();
        if (Conflict) return new(HttpStatusCode.PreconditionFailed);
        Resource = path;
        Tag = $"\"{Writes}\"";
        Value = req.Method == HttpMethod.Delete ? null : body;
        if (Offline) throw new HttpRequestException();
        return new(HttpStatusCode.NoContent);
    }
}
