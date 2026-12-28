using System.Security.Cryptography;
using System.Text.Json;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed partial class SubscriptionManager
{
    private static string? Field(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static bool Option(JsonElement args, string name, bool fallback = false) =>
        args.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;

    // Use the same opaque address digest as the subscription store. Never expose a
    // calendar URL, a download locator, raw transport error or a provider event UID.
    private static string Id(Feed feed) => "feed_" + feed.Id[4..];
    private static string Version(object item) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item)));
    private static string Version(Feed feed, CalendarVisibility display) =>
        Version(new { feed.Id, feed.Setting, visible = display.Visible(feed.Id) });
    private string CatalogVersion(CalendarVisibility display) =>
        Version(feeds.Values.Select(f => Version(f, display)).ToArray());

    private Feed Find(string? id) => feeds.Values.SingleOrDefault(f => Id(f) == id) ?? throw new ChangeRejected("NOT_FOUND");

    internal object PrepareAutomation(string name, JsonElement args, AccountScope scope, CalendarVisibility display)
    {
        if (!scope.App.Supports(name)) throw new ChangeRejected("FORBIDDEN");
        if (!CanModify) throw new ChangeRejected("SOURCE_UNAVAILABLE");
        var id = Field(args, "id");
        return name switch
        {
            "subscription_catalog" => new
            {
                kind = "subscriptionCatalog",
                items = AppleHolidayCalendar.Catalog.Select(h => new
                {
                    code = h.Code, region = h.Region, color = h.Color,
                    subscriptionId = feeds.Values.FirstOrDefault(f => f.Client.Holidays == h) is { } feed ? Id(feed) : null
                })
            },
            "subscription_list" => ListSubscriptions(args, display, scope.App.ManageSubscriptions),
            "subscription_events" => Events(args, scope, display),
            "subscription_refresh" => Pull(id),
            "subscription_add" => Add(args, display),
            "subscription_enable_all" => EnableAll(args, display),
            "subscription_update" or "subscription_remove" => Edit(Find(id), args, display, name == "subscription_remove"),
            _ => throw new ChangeRejected("INVALID_INPUT")
        };
    }

    private static (object[] Items, int? Next) Page(IEnumerable<object> rows, JsonElement args, string version)
    {
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 25;
        var expected = Field(args, "ifVersion");
        if (offset > 0 && expected == null) throw new ChangeRejected("INVALID_INPUT");
        if (expected != null && expected != version) throw new ChangeRejected("CONFLICT");
        var items = new List<object>();
        int bytes = 56 * 1024;
        foreach (var row in rows.Skip(offset))
        {
            bytes -= JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
            if (items.Count >= limit || bytes < 0)
            {
                if (items.Count == 0) throw new ChangeRejected("SOURCE_UNAVAILABLE");
                return (items.ToArray(), offset + items.Count);
            }
            items.Add(row);
        }
        return (items.ToArray(), null);
    }

    private object ListSubscriptions(JsonElement args, CalendarVisibility display, bool canManage)
    {
        var version = CatalogVersion(display);
        IEnumerable<Feed> selected = Field(args, "id") is { } id ? [Find(id)] : feeds.Values;
        var (items, nextOffset) = Page(selected.Select(f => new
        {
            id = Id(f), name = f.Setting.Name, version = Version(f, display),
            enabled = f.Setting.Enabled, visible = display.Visible(f.Id), code = f.Client.Holidays?.Code,
            refreshHours = f.Setting.RefreshHours, color = f.Color, dayOffColor = f.DayOffColor, workdayColor = f.WorkdayColor,
            showSolarTerms = !f.Setting.HideSolarTerms, useSystemProxy = f.Setting.UseSystemProxy,
            resolveAtProxy = f.Setting.ResolveAtProxy,
            state = !f.Setting.Enabled ? "disabled" : f.Request is { IsCompleted: false } ? "refreshing" :
                f.Error != null ? "error" : f.ReadAt == null ? "unread" : f.Skipped > 0 ? "partial" : "ready",
            lastRead = f.ReadAt, skipped = f.Skipped,
            start = f.ReadAt != null ? (DateOnly?)f.Start : null, until = f.ReadAt != null ? (DateOnly?)f.Until : null
        }), args, version);
        return new { kind = "subscriptions", items, nextOffset, version, canManage };
    }

    private object Pull(string? id)
    {
        Feed[] selected = id == null ? feeds.Values.Where(f => f.Setting.Enabled).ToArray() : [Find(id)];
        if (selected.Length == 0 || selected.Any(f => !f.Setting.Enabled)) throw new ChangeRejected("TARGET_REQUIRED");
        var pending = selected.Where(f => f.Request is not { IsCompleted: false }).ToArray();
        string state = pending.Length == 0 ? "inProgress" : "requested";
        if (pending.Any(f => f.NextAutomationRead > Environment.TickCount64)) throw new ChangeRejected("BUSY");
        if (pending.Length > 0)
        {
            foreach (var f in pending) f.NextAutomationRead = Environment.TickCount64 + 10000;
            _ = RefreshAsync(pending);
        }
        if (id == null) return new { kind = "refresh", state };
        return new { kind = "refresh", state, sourceId = id };
    }

    private static string Slice(string value, int length)
    {
        if (value.Length <= length) return value;
        return value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)];
    }

    private object Events(JsonElement args, AccountScope scope, CalendarVisibility display)
    {
        bool notes = Option(args, "includeNotes"), location = Option(args, "includeLocation");
        bool urls = Option(args, "includeUrl"), files = Option(args, "includeAttachments");
        if (notes && !scope.Notes || location && !scope.Locations || urls && !scope.CalendarLinks ||
            files && !scope.Attachments) throw new ChangeRejected("FORBIDDEN");
        var query = Field(args, "query") ?? "";
        var target = Field(args, "eventId");
        var lower = args.TryGetProperty("from", out var a) ? a.Deserialize<DateOnly>() : (DateOnly?)null;
        var upper = args.TryGetProperty("until", out var b) ? b.Deserialize<DateOnly>() : (DateOnly?)null;
        int offset = args.TryGetProperty("notesOffset", out var n) ? n.GetInt32() : 0;
        if (lower >= upper || offset > 0 && (!notes || target == null || Field(args, "ifVersion") == null))
            throw new ChangeRejected("INVALID_INPUT");
        Feed[] selected = Field(args, "id") is { } id ? [Find(id)] : feeds.Values.Where(f => f.Setting.Enabled).ToArray();
        if (selected.Any(f => !f.Setting.Enabled)) throw new ChangeRejected("TARGET_REQUIRED");
        var version = Version(selected.Select(f => new { f.ReadAt, f.Skipped, settings = Version(f, display) }).ToArray());
        bool incomplete = selected.Any(f => f.ReadAt == null || f.Error != null || f.Skipped != 0 ||
            lower < f.Start || upper > f.Until);
        bool Matches(Appointment e)
        {
            var first = DateOnly.FromDateTime(e.AllDay ? e.Start.Date : e.Start.LocalDateTime);
            var last = DateOnly.FromDateTime(e.End > e.Start ?
                e.AllDay ? e.End.AddTicks(-1).Date : e.End.AddTicks(-1).LocalDateTime : e.AllDay ? e.Start.Date : e.Start.LocalDateTime);
            return !(last < lower || first >= upper) && (target == null || target == e.Id) &&
                e.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
        object Row(Feed feed, Appointment e)
        {
            var data = new Dictionary<string, object?>
            {
                ["id"] = e.Id, ["version"] = "v" + e.Revision, ["sourceId"] = Id(feed),
                ["start"] = e.Start, ["end"] = e.End, ["allDay"] = e.AllDay,
                ["title"] = Slice(e.Title, 512), ["recurring"] = e.Recurring, ["repeat"] = e.Options?.Repeat,
                ["color"] = feed.Color, ["dayMarkColor"] = e.DayMarkColor,
                ["holiday"] = e.Holiday.ToString().ToLowerInvariant(),
                ["alarms"] = new[] { e.Options?.First, e.Options?.Second, e.Options?.Third }.OfType<int>().ToArray(),
                ["partial"] = e.Title.Length > 512
            };
            if (notes)
            {
                string body = e.Notes ?? "";
                if (offset > body.Length || offset < body.Length && char.IsLowSurrogate(body[offset]))
                    throw new ChangeRejected("INVALID_INPUT");
                string part = Slice(body[offset..], 4096);
                data["notes"] = e.Notes == null ? null : part;
                int next = offset + part.Length;
                data["nextNotesOffset"] = next < body.Length ? next : null;
            }
            if (location) data["location"] = e.Location;
            if (urls) data["url"] = e.Options?.Url;
            if (files) data["attachments"] = (e.Options?.Attachments?.Items ?? []).Select(f =>
                new { id = f.Key, name = f.Name, mediaType = f.MediaType, size = f.Size, downloadable = f.Kind == EventFileKind.Inline });
            return data;
        }
        var rows = selected.SelectMany(f => f.Display.Where(Matches).Select(e => (Feed: f, Event: e)))
            .OrderBy(pair => pair.Event.Start).ThenBy(pair => pair.Event.Id, StringComparer.Ordinal)
            .Select(pair => Row(pair.Feed, pair.Event));
        var (items, nextOffset) = Page(rows, args, version);
        if (target != null && items.Length == 0) throw new ChangeRejected("NOT_FOUND");
        return new { kind = "feedEvents", version, partial = incomplete, items, nextOffset };
    }

    internal string CalendarSource(string id) => Find(id).Id;

    internal EventFile SubscriptionFile(JsonElement args)
    {
        if (!CanModify || args.TryGetProperty("scope", out _) || args.TryGetProperty("trash", out _))
            throw new ChangeRejected("FORBIDDEN");
        var feed = Find(Field(args, "sourceId"));
        if (!feed.Setting.Enabled || feed.Visible.SingleOrDefault(e => e.Id == Field(args, "id")) is not { } item)
            throw new ChangeRejected("NOT_FOUND");
        if (Field(args, "ifVersion") != "v" + item.Revision) throw new ChangeRejected("CONFLICT");
        var file = item.Options?.Attachments?.Items.SingleOrDefault(f => f.Key == Field(args, "fileId"))
            ?? throw new ChangeRejected("NOT_FOUND");
        return file.Kind == EventFileKind.Inline ? file : throw new ChangeRejected("READ_ONLY");
    }
}
