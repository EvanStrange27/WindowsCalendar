using System.Net;
using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class DeliveryChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var server = new FakeServer();
        using var client = new ICloudClient("fixture", "fixture-only", false, server);
        var available = await client.DiscoverAsync();
        var work = CalendarSelection.SuggestDefault(available)!;
        var selection = new CalendarSelection(available, work);
        var target = new SourceBinding("source", SourceKind.ICloud, work.Id, work.Name);
        var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var data = new ItemData(target.Id, "Meeting", When: new(start, start.AddHours(1), "UTC"));
        DeliveryAttempt Attempt(ItemData value, RemoteItem? prior = null)
        {
            var change = new ItemChange(Guid.NewGuid(), Guid.NewGuid(), prior == null ? 0 : 1,
                value, Baseline: prior?.Data);
            return new(target, new(Guid.NewGuid(), change, DispatchState.Sending, start, 1), prior);
        }
        var create = Attempt(data);
        Task<DeliveryReceipt> Send(DeliveryAttempt item) => client.SaveAsync(selection, item);
        check((await client.SaveAsync(new CalendarSelection([], work), create)).Result == Delivery.Conflict &&
            server.PutCount == 0, "A hidden default cannot receive a creation");
        var personal = available.Single(c => c.Name == "生活");
        var nonDefault = new FakeServer { ExpectedWritePath = personal.Address.AbsolutePath };
        using var explicitClient = new ICloudClient("fixture", "fixture-only", false, nonDefault);
        var targeted = create with { Target = target with { Identity = personal.Id, Name = personal.Name } };
        check((await explicitClient.SaveAsync(selection, targeted)).Result == Delivery.Verified &&
            nonDefault.PutCount == 1 && nonDefault.Address!.AbsolutePath.StartsWith(personal.Address.AbsolutePath) &&
            selection.ConfirmedDefault == work, "An explicitly selected collection overrides the default for one creation");
        var duplicate = new FakeServer { Duplicate = true };
        using var byId = new ICloudClient("fixture", "fixture-only", false, duplicate);
        var choices = new CalendarSelection(await byId.DiscoverAsync());
        var readOnly = choices.Visible.Single(c => c.Name == work.Name && !c.CanWrite);
        check((await byId.SaveAsync(choices, create with { Target = target with { Identity = readOnly.Id } })).Result ==
            Delivery.Conflict && duplicate.PutCount == 0, "Never substitute a writable namesake for a read-only target");
        check((await byId.SaveAsync(choices, create)).Result == Delivery.Verified && duplicate.PutCount == 1 &&
            duplicate.Address!.AbsolutePath.StartsWith(work.Address.AbsolutePath),
            "An exact writable calendar ID works without a default even with a duplicate name");
        server.Writable = false;
        check((await Send(create)).Result == Delivery.Conflict && server.PutCount == 0, "Recheck privileges");
        server.Writable = true;
        server.Duplicate = true;
        check((await Send(create)).Result == Delivery.Conflict && server.PutCount == 0, "Reject ambiguous target");
        server.Duplicate = false;
        check((await Send(create with { Target = target with { Name = "Former name" } })).Result == Delivery.Conflict
            && server.PutCount == 0, "Renamed target needs a new confirmation");
        server.WorkId = "new";
        check((await Send(create)).Result == Delivery.Conflict && server.PutCount == 0, "Do not follow a replacement");
        server.WorkId = "work";
        var result = await Send(create);
        string uid = $"wcal-{create.Operation.Id:N}";
        check(result.Result == Delivery.Verified && result.Item!.Data == data && server.PutCount == 1 &&
            server.Stored!.Contains("UID:" + uid) && server.Address!.AbsolutePath.EndsWith(uid + ".ics"),
            "The operation identity is fixed before creation");
        var original = result.Item!;
        var issued = server.Sent;
        server.Override = _ => throw new HttpRequestException("unreachable");
        check((await Send(create)).Result == Delivery.NotSent && server.PutCount == 1 && server.Sent == issued + 1,
            "Discovery failure is known not to have sent the write");
        server.Override = null;
        check((await Send(Attempt(data, original with { Id = FakeServer.Home + "private/other.ics" }))).Result ==
            Delivery.Conflict && server.PutCount == 1, "Original path cannot escape its calendar");
        check((await Send(Attempt(data, original with { Id = "https://example.invalid/other.ics" }))).Result ==
            Delivery.Conflict && server.PutCount == 1, "External paths cannot receive credentials");
        server.Stored = server.Stored!.Replace("090000Z", "091500Z").Replace("100000Z", "101500Z")
            .Replace("END:VEVENT", "X-FIXTURE:preserve\r\nEND:VEVENT");
        server.Tag = "\"phone\"";
        var edit = Attempt(data with { Location = "Studio" }, original);
        var strict = edit with { Operation = edit.Operation with {
            Change = edit.Operation.Change with { StrictVersion = true } } };
        check((await Send(strict)).Result == Delivery.Conflict && server.PutCount == 1,
            "Approved preview cannot merge a new remote time");
        var confirmed = await Send(edit);
        check(confirmed.Result == Delivery.Verified && confirmed.Item!.Data.Location == "Studio" &&
            confirmed.Item.Data.When!.Start == start.AddMinutes(15) && server.Stored.Contains("X-FIXTURE:preserve") &&
            server.PutCount == 2, "Keep phone move and original extensions, use new ETag");
        var again = confirmed.Item!;
        var newTitle = Attempt(again.Data with { Title = "Mine" }, again);
        server.Stored = server.Stored.Replace("SUMMARY:Meeting", "SUMMARY:Phone");
        server.Tag = "\"phone2\"";
        var conflict = await Send(newTitle);
        check(conflict.Result == Delivery.Conflict && conflict.Item?.Data.Title == "Phone" && server.PutCount == 2,
            "Overlapping change never issues PUT");
        var phone = conflict.Item!;
        var desired = Attempt(phone.Data with { Title = "Approved" }, phone);
        var safe = server.Stored;
        foreach (var field in new[] { "ATTENDEE:fixture", "ORGANIZER:fixture", "RRULE:FREQ=DAILY",
            "BEGIN:VALARM\r\nACTION:DISPLAY\r\nEND:VALARM" })
        {
            server.Stored = safe.Replace("END:VEVENT", field + "\r\nEND:VEVENT");
            check((await Send(desired)).Result == Delivery.Conflict && server.PutCount == 2, "Recheck structure");
        }
        server.Stored = safe.Replace("UID:" + uid, "UID:other");
        check((await Send(desired)).Result == Delivery.Conflict && server.PutCount == 2, "UID replacement");
        server.Stored = safe;
        server.Tag = "W/\"weak\"";
        check((await Send(desired)).Result == Delivery.Conflict && server.PutCount == 2, "Weak versions blocked");
        server.Tag = "\"restored\"";
        server.Conflict = true;
        check((await Send(desired)).Result == Delivery.Conflict && server.PutCount == 3 && server.Stored == safe,
            "412 stops without an unconditional retry");
        server.Conflict = false;
        server.Override = r => r.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { RetryAfter = new(TimeSpan.FromSeconds(90)) } } : null;
        var wait = await Send(desired);
        check(wait.Result == Delivery.NotSent && wait.RetryAfter == TimeSpan.FromSeconds(90), "Respect Retry-After");
        server.Override = r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            { Headers = { Location = new Uri("https://example.invalid/") } } : null;
        check((await Send(desired)).Result == Delivery.Conflict && server.PutCount == 3, "No redirect of original GET");
        server.Override = null;
        var loss = new FakeServer { LoseResponse = true };
        using var retry = new ICloudClient("fixture", "fixture-only", false, loss);
        var recovered = await retry.SaveAsync(selection, create);
        check(recovered.Result == Delivery.Verified && recovered.Item?.UniqueId == uid && loss.PutCount == 1,
            "Lost creation response reconciled by UID and original path");
        var noReceipt = new FakeServer { Override = r => r.Method == HttpMethod.Get ?
            new HttpResponseMessage(HttpStatusCode.NotFound) : null };
        using var missing = new ICloudClient("fixture", "fixture-only", false, noReceipt);
        check((await missing.SaveAsync(selection, create)).Result == Delivery.Uncertain && noReceipt.PutCount == 1,
            "Creation without matching read-back never claims success");
        var wrongAccount = new FakeServer();
        using var changed = new ICloudClient("other", "fixture-only", false, wrongAccount);
        check((await changed.SaveAsync(selection, create)).Result == Delivery.Conflict && wrongAccount.PutCount == 0,
            "Original account only");
        var rejected = new FakeServer { Override = request => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.PreconditionFailed) : null };
        using var collision = new ICloudClient("fixture", "fixture-only", false, rejected);
        check((await collision.SaveAsync(selection, create)).Result == Delivery.Conflict && rejected.Stored == null,
            "Never replace a colliding creation");
        var fake = new FakeServer();
        using var draft = new ICloudClient("fixture", "fixture-only", false, fake);
        var begin = new DateTimeOffset(new DateTime(2031, 2, 1));
        var full = data with { When = new(begin, begin.AddDays(1), DemoWorkspace.Zone, true) };
        var day = await draft.SaveAsync(selection, Attempt(full));
        check(day.Result == Delivery.Verified && day.Item!.Data == full &&
            fake.Stored!.Contains("DTEND;VALUE=DATE:20310202"), "All-day read-back is exclusive");

        fake.Duplicate = true;
        var peers = (await draft.DiscoverAsync()).Where(c => c.Name == work.Name).ToArray();
        var namesakes = new CalendarSelection(peers);
        var other = peers.Single(c => c.Id != work.Id);
        var update = Attempt(full with { Title = "Original collection" }, day.Item);
        var originalAddress = fake.Address;
        check((await draft.SaveAsync(namesakes, update with { Target = target with { Identity = other.Id } })).Result ==
            Delivery.Conflict && fake.PutCount == 1, "A read-only namesake cannot accept an update");
        check((await draft.SaveAsync(namesakes, update)).Result == Delivery.Verified && fake.PutCount == 2 &&
            fake.Address == originalAddress && fake.Stored!.Contains("SUMMARY:Original collection"),
            "A verified original event remains editable without making a namesake the default");
    }
}
