using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class MoveChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        foreach (var fault in new[] { "ok", "unsupported", "not implemented", "bad copy", "stale",
            "denied", "conflict", "missing reply", "hidden destination", "different account" })
        {
            var server = new FakeServer { OnlyStored = true };
            using var client = new ICloudClient("fixture", "fixture-only", false, server);
            var calendars = await client.DiscoverAsync();
            var work = CalendarSelection.SuggestDefault(calendars)!;
            var life = calendars.Single(c => c.Name == "生活");
            var source = new SourceBinding("from", SourceKind.ICloud, work.Id, work.Name);
            var dest = new SourceBinding("to", SourceKind.ICloud, life.Id, life.Name);
            var scope = new CalendarSelection([work, life]);
            var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
            var data = new ItemData(source.Id, "Move fixture", "Notes", When: new(start, start.AddHours(1), "UTC"));
            var text = EventDocument.Create("move-fixture", data, start).Replace("END:VEVENT", "X-KEEP:ok\r\nEND:VEVENT");
            var old = server.Address = new Uri(work.Address, "original.ics");
            server.Stored = text;
            var prior = EventDocument.Read(work, source.Id, old.AbsolutePath, server.Tag, text);
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), 1, data, Baseline: data,
                StrictVersion: true, MoveTo: dest.Id);
            var op = new Operation(Guid.NewGuid(), change, DispatchState.Sending, start, 1);
            switch (fault)
            {
                case "bad copy": server.AlterCopy = true; goto case "unsupported";
                case "unsupported": server.RefuseMove = HttpStatusCode.MethodNotAllowed; break;
                case "not implemented": server.RefuseMove = HttpStatusCode.NotImplemented; break;
                case "stale": server.Tag = "\"changed\""; break;
                case "denied": server.RefuseMove = HttpStatusCode.Forbidden; break;
                case "conflict": server.RefuseMove = HttpStatusCode.PreconditionFailed; break;
                case "missing reply": server.LoseResponse = true; break;
                case "hidden destination": scope = new CalendarSelection([work]); break;
                case "different account": dest = dest with { Identity = "other" }; break;
            }
            var result = await client.SaveAsync(scope, new(source, op, prior, dest));
            if (fault is "ok" or "missing reply" or "unsupported" or "not implemented")
            {
                bool fallback = server.RefuseMove != null;
                check(result.Result == Delivery.Verified && result.Item is not null && result.Item.UniqueId == prior.UniqueId &&
                    result.Item.Data == (data with { SourceId = "to" }) && result.Item.Original == prior.Original &&
                    server.MoveCount == 1 && server.DeleteCount == (fallback ? 1 : 0) && server.PutCount == server.DeleteCount,
                    "Verified single move: " + fault);
            }
            else check(server.Address == old && server.DeleteCount == 0 && server.PutCount == (server.AlterCopy ? 1 : 0) &&
                result.Result == (server.AlterCopy ? Delivery.Uncertain : Delivery.Conflict), "Protect original: " + fault);
        }
    }
}
