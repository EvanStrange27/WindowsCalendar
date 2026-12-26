using System.Text;
using System.Text.Json;
using WindowsCalendar.Core;

internal static class AccessChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var day = new DateOnly(2031, 1, 2);
        var start = new DateTimeOffset(day.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
        var book = new CalendarBook(false, day);
        var read = DateTimeOffset.UtcNow;
        var work = new AccessSource("one", "公开", SourceKind.ICloud, true, read);
        var secret = new AccessSource("two", "隐藏", SourceKind.ICloud, false, read.AddMinutes(-10));
        var tasks = new AccessSource("list", "任务", SourceKind.Outlook, true, read.AddSeconds(-30));
        var live = new List<AccessSource> { work, secret, tasks };
        var access = new AccountScope(() => live);
        var service = new ReadService(book, scope: access);
        var workEvent = new Appointment("visible", "Design", start, start.AddHours(1), work.Id, work.Name,
            Location: "Studio", Notes: "Confidential notes", Zone: "UTC");
        book.DisplayCalendarSnapshot([workEvent, workEvent with { Id = "hidden", SourceId = secret.Id,
            SourceName = secret.Name, Title = "Hidden" }], 0, day.AddDays(-3), day.AddDays(3));
        book.DisplayOutlookSnapshot(tasks.Name, [new Todo("visibleTask", "Book", day, SourceId: tasks.Id),
            new Todo("other", "Untracked", day)]);
        JsonElement Call(string name, object arguments, bool privacy = false) =>
            JsonElement.Parse(service.Handle(JsonSerializer.Serialize(new { name, arguments }), privacy, false));
        JsonElement Data(string name, object arguments) => Call(name, arguments).GetProperty("data");
        bool Error(string name, object arguments, string code) =>
            Call(name, arguments).GetProperty("error").GetProperty("code").ValueEquals(code);
        var agenda = new { from = day, toExclusive = day.AddDays(1), timeZone = "Asia/Shanghai" };
        var query = new { from = start, toExclusive = start.AddHours(1) };
        var get = new { id = "visible" };
        check(Error("source_list", new { }, "FORBIDDEN"), "No account access by default");
        access.Grant([work], notes: false, locations: false);
        var status = Data("system_status", new { });
        check(status.GetProperty("mode").ValueEquals("account") && status.GetProperty("access").ValueEquals("read")
            && status.GetProperty("availableTools").GetArrayLength() == 5 &&
            status.GetProperty("sources").GetArrayLength() == 1, "Only authorized types and tools");
        check(Error("task_list", new { }, "FORBIDDEN") &&
            Error("event_get", new { id = "hidden" }, "NOT_FOUND") &&
            Error("event_list", new { query.from, query.toExclusive, sourceId = "two" }, "NOT_FOUND") &&
            Error("event_get", new { id = "visible", includeNotes = true }, "FORBIDDEN"), "Identifiers cannot bypass grants");
        var row = Data("event_get", get);
        check(!row.TryGetProperty("notes", out _) && !row.TryGetProperty("location", out _) &&
            !row.GetProperty("writable").GetBoolean() && row.GetProperty("sourceId").ValueEquals("one"),
            "No unapproved details or provider identifiers");
        check(Data("agenda_list", agenda).GetProperty("items").GetArrayLength() == 1 &&
            Data("event_list", query).GetProperty("items").GetArrayLength() == 1 &&
            Data("source_list", new { }).GetProperty("items").GetArrayLength() == 1, "Scopes protect every list");
        access.Grant([work, tasks], true, true);
        var both = Call("agenda_list", agenda);
        check(!both.GetProperty("stale").GetBoolean() && both.GetProperty("asOf").GetDateTimeOffset() == tasks.LastRead &&
            both.GetProperty("data").GetProperty("items").GetArrayLength() == 2, "Oldest authorized snapshot and no untracked tasks");
        check(Data("event_get", new { id = "visible", includeNotes = true }).GetProperty("notes").ValueEquals(workEvent.Notes)
            && Data("event_get", get).GetProperty("location").ValueEquals("Studio") &&
            !Data("event_list", query).GetProperty("items")[0].TryGetProperty("notes", out _),
            "Notes explicit even when granted");
        var token = Data("source_list", new { limit = 1 }).GetProperty("nextCursor").GetString();
        access.Grant([work], false, false);
        check(Error("source_list", new { cursor = token, limit = 1 }, "INVALID_INPUT"),
            "Revocation invalidates a cursor");
        var outside = Call("agenda_list", new { from = day.AddDays(-5), agenda.toExclusive, agenda.timeZone });
        check(outside.GetProperty("stale").GetBoolean() && outside.GetProperty("warnings")[0].ValueEquals("outsideWindow"),
            "An empty uncovered day cannot mean free");
        var first = work with { Label = "账户 1 · 公开" };
        var second = secret with { Name = work.Name, Label = "账户 2 · 公开" };
        live[0] = first;
        live[1] = second;
        var sources = Data("source_list", new { }).GetProperty("items");
        check(sources.GetArrayLength() == 1 && sources[0].GetProperty("name").ValueEquals(first.DisplayName) &&
            sources[0].GetProperty("id").ValueEquals(work.Id) && Error("event_get", new { id = "hidden" }, "NOT_FOUND"),
            "A new namesake does not inherit or displace a calendar grant");
        try { access.Grant([work], false, false); throw new InvalidOperationException("Obsolete display choice"); }
        catch (ChangeRejected) { check(true, "Require current labels when committing a changed selection"); }
        access.Grant([first, second], false, false);
        check(Data("source_list", new { }).GetProperty("items").GetArrayLength() == 2 &&
            Data("event_list", new { query.from, query.toExclusive, sourceId = second.Id })
                .GetProperty("items")[0].GetProperty("id").ValueEquals("hidden"),
            "Each same-name calendar can be selected by its own local ID");
        live.Add(first with { Name = "other" });
        check(Error("event_get", get, "NOT_FOUND") && access.Granted.Single().Id == second.Id,
            "Reject a duplicate local ID without transferring permission");
        live.RemoveAt(live.Count - 1);
        live[0] = work;
        live[1] = secret;
        access.Grant([work], true, true);
        var unsupported = workEvent with { Notes = new string('会', 10000), Location = "", Title = new string('会', 257) };
        book.DisplayCalendarSnapshot([unsupported], 0, day, day.AddDays(2));
        var detail = Call("event_get", new { id = "visible", includeNotes = true });
        check(detail.GetProperty("stale").GetBoolean() &&
            detail.GetProperty("data").GetProperty("title").GetString()!.Length == 256 &&
            detail.GetProperty("data").GetProperty("notes").ValueKind == JsonValueKind.Null &&
            detail.GetProperty("data").GetProperty("location").ValueKind == JsonValueKind.Null,
            "Long provider fields cannot break the schema or frame");
        live.Remove(work);
        live.Add(work with { Id = "replacement" });
        check(Error("event_get", get, "FORBIDDEN"), "Names cannot inherit a grant");
        live.Add(work);
        check(Error("event_get", get, "FORBIDDEN"), "Lost source never auto-restores");
        live.RemoveAll(item => item.Id == "replacement");
        access.Grant([work], false, false);
        var large = Enumerable.Range(0, 100).Select(i => workEvent with { Id = $"e{i}", Title = new string('会', 256) });
        book.DisplayCalendarSnapshot(large, 2, day.AddDays(-3), day.AddDays(3));
        var largePage = Call("event_list", new { query.from, query.toExclusive, limit = 100 });
        check(Encoding.UTF8.GetByteCount(largePage.GetRawText()) <= 65536 &&
            largePage.GetProperty("data").GetProperty("nextCursor").ValueKind == JsonValueKind.String &&
            largePage.GetProperty("warnings")[0].ValueEquals("partial"), "Bounded pages are marked partial");
        Call("system_status", new { }, privacy: true);
        check(Error("source_list", new { }, "FORBIDDEN"), "Privacy fully revokes account grants");
        var pulled = new List<string>();
        var gate = new TaskCompletionSource();
        CancellationToken stop = default;
        access.EnableRefresh((source, ct) =>
        {
            pulled.Add(source.Id);
            stop = ct;
            return pulled.Count == 1 ? gate.Task : Task.FromException(new IOException("fixture"));
        });
        access.Grant([work, tasks], false, false);
        check(Data("system_status", new { }).GetProperty("availableTools").GetArrayLength() == 8 &&
            Error("sync_refresh", new { sourceId = secret.Id }, "NOT_FOUND") && pulled.Count == 0,
            "Only authorized reads may request a pull");
        var paused = JsonElement.Parse(service.Handle("""{"name":"sync_refresh","arguments":{}}""", false, true));
        check(paused.GetProperty("data").GetProperty("state").ValueEquals("paused") && pulled.Count == 0,
            "Refresh cannot override pause");
        string Pull(object args) => Data("sync_refresh", args).GetProperty("state").GetString()!;
        check(Pull(new { }) == "requested" && Pull(new { sourceId = work.Id }) == "inProgress" &&
            pulled.Count == 1 && pulled[0] != secret.Id && Call("system_status", new { }).GetProperty("warnings")
                .EnumerateArray().Any(x => x.ValueEquals("syncing")), "Coalesced pull is visible");
        access.Revoke();
        gate.SetResult();
        access.PendingRefresh.GetAwaiter().GetResult();
        check(stop.IsCancellationRequested && pulled.Count == 1, "Withdrawal aborts the next source too");
        access.Grant([tasks], false, false);
        check(Pull(new { sourceId = tasks.Id }) == "requested" && pulled.Count == 2 && pulled[1] == tasks.Id,
            "A named pull uses the single specified source");
        access.PendingRefresh.GetAwaiter().GetResult();
        var failed = Call("system_status", new { });
        check(failed.GetProperty("stale").GetBoolean() && failed.GetProperty("warnings")
            .EnumerateArray().Any(x => x.ValueEquals("refreshFailed")) &&
            failed.GetProperty("data").GetProperty("sources")[0].GetProperty("state").ValueEquals("error"),
            "Retained snapshot reports a refresh failure");
        check(Error("sync_refresh", new { }, "BUSY") && pulled.Count == 2,
            "A repeated completed refresh is rate limited");
        live[live.IndexOf(tasks)] = tasks with { LastRead = DateTimeOffset.UtcNow };
        check(Data("system_status", new { }).GetProperty("sources")[0].GetProperty("state").ValueEquals("ready"),
            "A newer snapshot clears the failure");
    }
}
