using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class DeletionChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var server = new FakeServer { OnlyStored = true };
        using var client = new ICloudClient("fixture", "fixture-only", false, server);
        var catalog = await client.DiscoverAsync();
        var work = CalendarSelection.SuggestDefault(catalog)!;
        var selection = new CalendarSelection([work]);
        var source = new SourceBinding("source", SourceKind.ICloud, work.Id, work.Name);
        var address = new Uri(work.Address, "delete-me.ics");
        var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var data = new ItemData(source.Id, "Disposable", When: new(start, start.AddHours(1), "UTC"));
        var text = EventDocument.Create("delete-fixture", data, start);
        void Seed()
        {
            server.Address = address;
            server.Stored = text;
            server.Tag = "\"original\"";
        }
        Seed();
        var original = (await client.ReadForSyncAsync(selection, start.AddHours(-33), start.AddDays(2)))
            .ForSync(source).Single();
        var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 1, data,
            Delete: true, Baseline: data, StrictVersion: true);
        var operation = new Operation(Guid.NewGuid(), change, DispatchState.Sending, start, 1);
        var attempt = new DeliveryAttempt(source, operation, original);
        Task<DeliveryReceipt> Send(DeliveryAttempt? value = null) => client.SaveAsync(selection, value ?? attempt);

        foreach (var invalid in new[] { change with { StrictVersion = false }, change with { Baseline = null },
            change with { Data = data with { Title = "Different" } }, change with { ExpectedRevision = 0 } })
            check((await Send(attempt with { Operation = operation with { Change = invalid } })).Result == Delivery.Conflict,
                "Only the exact existing item can be deleted");
        foreach (var prior in new[] { original with { Id = FakeServer.Home + "private/item.ics" },
            original with { Version = "W/\"original\"" }, original with { UniqueId = "other" },
            original with { Recurring = true }, original with { Editable = false } })
            check((await Send(attempt with { Remote = prior })).Result == Delivery.Conflict, "Do not redirect a deletion");
        server.BindOnly = true;
        check((await Send()).Result == Delivery.Conflict, "Add and edit privileges alone do not authorize unbind");
        server.BindOnly = false;
        server.Tag = "\"changed\"";
        check((await Send()).Result == Delivery.Conflict, "Changed ETag prevents deletion even if fields match");
        Seed();
        foreach (var field in new[] { "ATTENDEE;CN=Test:mailto:test@example.invalid", "ORGANIZER:fixture",
            "RRULE:FREQ=DAILY", "BEGIN:VALARM\r\nACTION:DISPLAY\r\nEND:VALARM", "METHOD:REQUEST",
            "PARTICIPANT:fixture", "X-APPLE-INVITATION:fixture", "REQUEST-STATUS:2.0" })
        {
            server.Stored = text.Replace("END:VEVENT", field + "\r\nEND:VEVENT");
            var prior = original with { Original = server.Stored };
            check((await Send(attempt with { Remote = prior })).Result == Delivery.Conflict,
                "Refuse alarm, recurrence, attendee and scheduling data");
        }
        Seed();
        server.Override = r => r.Method == HttpMethod.Get ? new(HttpStatusCode.NotFound) : null;
        check((await Send()).Result == Delivery.Conflict && server.DeleteCount == 0,
            "A missing original cannot be reported as a successful deletion");
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.TemporaryRedirect })
        {
            server.Override = r => r.Method == HttpMethod.Delete ? new(status) : null;
            check((await Send()).Result == Delivery.Conflict, "A rejected DELETE does not confirm removal");
        }
        server.Override = r => r.Method == HttpMethod.Delete ? new(HttpStatusCode.Accepted) : null;
        check((await Send()).Result == Delivery.Uncertain, "Accepted is not confirmation");
        server.Override = r => r.Method == HttpMethod.Delete ? new(HttpStatusCode.NoContent) : null;
        check((await Send()).Result == Delivery.Uncertain, "Positive reply but resource still present");
        server.Override = null;
        server.Conflict = true;
        check((await Send()).Result == Delivery.Conflict && server.DeleteCount == 1 && server.Stored == text,
            "A conditional delete cannot overwrite a concurrent edit");
        server.Conflict = false;
        server.LoseResponse = true;
        check((await Send()).Result == Delivery.Uncertain && server.DeleteCount == 2 && server.Stored == null,
            "Lost deletion response stays unresolved without another DELETE");
        Seed();
        server.LoseResponse = false;
        server.Override = r => r.Method == HttpMethod.Get && server.Stored == null ? new(HttpStatusCode.Forbidden) : null;
        check((await Send()).Result == Delivery.Uncertain, "Readback denial is not absence");
        Seed();
        server.Override = r => r.Method.Method == "PROPFIND" && server.Stored == null ? new(HttpStatusCode.NotFound) : null;
        check((await Send()).Result == Delivery.Uncertain, "Missing collection does not confirm resource deletion");
        Seed();
        server.Override = null;
        int reads = server.DeletionReads;
        check((await Send()) is { Result: Delivery.Verified, Item: null } && server.Stored == null &&
            server.DeletionReads == reads + 1 && server.DeleteCount == 5 && server.PutCount == 0,
            "Conditional DELETE, exact resource absence and collection verification");
        check((await Send()).Result == Delivery.Conflict && server.DeleteCount == 5,
            "Replaying an absent item never issues another DELETE");
    }
}
