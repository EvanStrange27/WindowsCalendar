using WindowsCalendar.Core;
using WindowsCalendar.ICloud;

internal static class ResourceChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var server = new FakeServer();
        using var client = new ICloudClient("sample", "fixture", false, server);
        var catalog = await client.DiscoverAsync();
        var work = CalendarSelection.SuggestDefault(catalog)!;
        var selected = new CalendarSelection([work], work);
        var from = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var until = from.AddDays(10);
        var source = new SourceBinding("source", SourceKind.ICloud, work.Id, work.Name);
        var snapshot = await client.ReadAsync(selected, from, until);
        try { snapshot.ForSync(source); throw new Exception("Untracked original exposed"); }
        catch (ChangeRejected) { check(true, "Regular display has no portable resource"); }
        var tracked = await client.ReadForSyncAsync(selected, from, until);
        var item = tracked.ForSync(source).Single();
        check(item.Id.EndsWith("/work/meeting.ics") && item.UniqueId == "meeting" && item.Version == "\"sample\"" &&
            item.Original!.Contains("VALARM") && !item.Editable, "Original data and identity, complex event locked");
        int before = server.Sent;
        var same = await client.ReadForSyncAsync(selected, from, until);
        check(same.ForSync(source).Single() == item && server.Sent - before == 1, "Reuse unchanged strong versions");
        try { same.ForSync(source with { Identity = "unknown" }); throw new Exception("Hidden source exposed"); }
        catch (ChangeRejected) { check(true, "Scope on each snapshot"); }
        await client.ReadForSyncAsync(new CalendarSelection([]), from, until);
        before = server.Sent;
        await client.ReadForSyncAsync(selected, from, until);
        check(server.Sent - before == 2, "Forget cached originals when hidden");
        server.QueryTag = "\"changed\"";
        server.Partial = true;
        try { await client.ReadForSyncAsync(selected, from, until); throw new Exception("Partial accepted"); }
        catch (CalDavException) { check(true, "Partial refresh does not advance"); }
        server.Partial = false;
        var changed = await client.ReadForSyncAsync(selected, from, until);
        check(changed.ForSync(source).Single().Version == server.QueryTag, "Replace version after complete fetch");
        server.QueryTag = "W/\"weak\"";
        await client.ReadForSyncAsync(selected, from, until);
        before = server.Sent;
        var weak = await client.ReadForSyncAsync(selected, from, until);
        check(server.Sent - before == 2 && !weak.ForSync(source).Single().Editable, "Always refetch weak versions");
    }
}
