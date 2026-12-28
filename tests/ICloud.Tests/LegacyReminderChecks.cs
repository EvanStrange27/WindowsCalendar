using System.Text;
using WindowsCalendar.ICloud.Reminders;

internal static class LegacyReminderChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        const string account = "00000000000000000000000000000001";
        var id = Guid.NewGuid().ToString("N");
        var section = new ReminderSection(Guid.NewGuid().ToString("N"), "Section", id);
        var parent = new ReminderList(id, "List", null, true) { Version = id, Sections = [section], SectionsLoaded = true };
        bool Confirmed(ReminderChange change, string changed, params ReminderList[] lists)
        {
            try
            {
                new ReminderBatch { Account = account, Backend = "cloudkit", Session = "fixture", Lists = lists,
                    Tasks = [], ChangedId = changed }.Validate(new("write", "CN", account, Change: change));
                return true;
            }
            catch (ReminderException ex) when (ex.Code == "uncertain") { return false; }
        }
        check(Confirmed(ReminderChange.CreateList(account, parent.Name), id, parent) &&
            !Confirmed(ReminderChange.CreateList(account, "Other"), id, parent), "Confirm list name after creation");
        check(Confirmed(ReminderChange.RenameList(parent, parent.Name), id, parent) &&
            !Confirmed(ReminderChange.RenameList(parent, "Other"), id, parent), "Verify rename on the same list");
        check(Confirmed(ReminderChange.CreateSection(parent, section.Name), section.Id, parent) &&
            !Confirmed(ReminderChange.CreateSection(parent, section.Name), id, parent), "Verify an empty section in its parent");
        check(Confirmed(ReminderChange.DeleteList(parent), id) &&
            !Confirmed(ReminderChange.DeleteList(parent), id, parent), "Verify absence of the deleted list");

        using var server = new LegacyServer();
        var client = new LegacyReminderClient(server);
        string list = LegacyTodo.Key(account, LegacyServer.Id);
        var login = new ReminderLogin("sample@example.invalid", "fixture");
        var batch = new ReminderBatch
        {
            LoginName = "Sample@example.invalid", Account = account, Backend = "legacy", Session = "fixture",
            Lists = [new(list, "Sample", null, false)], Tasks = []
        };
        Task<ReminderBatch> Run(ReminderChange? change = null, ReminderLogin? auth = null) =>
            client.RunAsync(batch, "US", auth ?? login, change, default);
        async Task Reject(string code, ReminderChange? change = null, ReminderLogin? auth = null)
        {
            try { await Run(change, auth); throw new Exception("Legacy write was not rejected"); }
            catch (ReminderException e) { check(e.Code == code, "Expected " + code + ", got " + e.Code); }
        }
        await Reject("identity", auth: login with { User = "other@example.invalid" });
        check(server.Reads == 0, "Mismatched login is never used");
        server.RejectLogin = true;
        await Reject("davPassword");
        server.RejectLogin = false;
        server.NoMatch = true;
        await Reject("davList");
        server.NoMatch = false;
        server.ReadOnly = true;
        check(!(await Run()).Lists.Single().Writable, "Private but non-writable collection remains read only");
        server.ReadOnly = false;
        var title = "项目,;\\ " + new string('题', 86);
        var create = ReminderChange.Create(list, new Dictionary<string, object?>
        {
            ["title"] = title, ["priority"] = 1, ["notes"] = "line 1\n2,;\\", ["dueDate"] = "2035-01-15",
            ["time"] = "12:05", ["url"] = "https://example.invalid/"
        });
        var result = await Run(create);
        var original = result.Tasks.Single();
        check(result.Backend == "caldav" && result.ChangedId == original.Id && result.Lists.Single().Writable &&
            original is { Editable:true, CanSchedule:true, Priority:1, Notes:"line 1\n2,;\\", Flagged:null, Urgent:null } &&
            original.Time?.LocalDateTime == new DateTime(2035, 1, 15, 12, 5, 0) && original.Title == title &&
            server.Value!.Contains("BEGIN:VALARM") && server.Value.Split("\r\n").All(l => Encoding.UTF8.GetByteCount(l) <= 75),
            "Conditional create, unfold UTF-8, escape TEXT, timed alarm and exact readback");
        await Reject("conflict", create);
        var body = server.Value!;
        string Add(string extra) => body.Replace("END:VTODO", extra + "\r\nEND:VTODO");
        foreach (string extra in new[] { "RRULE:FREQ=WEEKLY", "ATTENDEE:mailto:user@example.invalid", "ORGANIZER:mailto:user@example.invalid",
            "SUMMARY:duplicate", "ATTACH:cid:fixture", "RELATED-TO:item", "X-APPLE-INVITATION-ID:other" })
        {
            server.Value = Add(extra);
            check(!(await Run()).Tasks.Single().Editable, "Protect unsupported VTODO metadata");
        }
        server.Value = body.Replace("TRIGGER;VALUE=DATE-TIME:", "TRIGGER;X-UNKNOWN=1:");
        check(!(await Run()).Tasks.Single().CanSchedule, "Unknown alarm is preserved");
        server.Value = Add("X-SAMPLE;X-OTHER=1:value\r\n continued");
        server.Tag = "W/\"weak\"";
        check(!(await Run()).Tasks.Single().Editable, "Weak tags never enable writes");
        server.Tag = "\"2\"";
        server.WrongPath = true;
        await Reject("network");
        server.WrongPath = false;
        await Reject("conflict", ReminderChange.Delete(original));
        var current = (await Run()).Tasks.Single();
        ReminderChange Edit(string name, object? value) => ReminderChange.Edit(current, new Dictionary<string, object?> { [name] = value });
        await Reject("input", Edit("title", "Bad\r\nATTENDEE:a"));
        server.Racing = true;
        await Reject("conflict", Edit("title", "Race"));
        server.Racing = false;
        await Reject("input", ReminderChange.Delete(current) with { Patch = new Dictionary<string, object?> { ["notes"] = "" } });
        await Reject("date", ReminderChange.Edit(current, new Dictionary<string, object?>
            { ["dueDate"] = "2035-02-30", ["time"] = "25:61" }));
        await Reject("input", Edit("url", "https://user@example.invalid"));
        await Reject("input", Edit("notes", "x\u0000y"));
        await Reject("input", Edit("flagged", true));
        await Reject("input", Edit("urgent", true));
        await Reject("input", Edit("destination", list));
        check(server.Writes == 1, "Reject stale state and invalid fields before any write");
        server.Conflict = true;
        await Reject("conflict", Edit("title", "Later"));
        server.Conflict = false;
        current = (await Run(Edit("notes", "New note"))).Tasks.Single();
        check(current.Notes == "New note" && server.Value!.Contains("X-SAMPLE;X-OTHER=1:value\r\n continued") &&
            server.Value.Contains("DESCRIPTION:Reminder"), "Preserve nested alarm and folded extension on edit");
        current = (await Run(ReminderChange.Edit(current, new Dictionary<string, object?>
            { ["dueDate"] = "2035-01-16", ["time"] = null }))).Tasks.Single();
        check(current.DueDate == new DateOnly(2035, 1, 16) && current.Time == null && !server.Value!.Contains("VALARM"),
            "Timed reminder to all-day removes only its alarm");
        current = (await Run(Edit("completed", true))).Tasks.Single();
        check(current.Completed && current.CompletedAt is { } stamp && server.Value!.Contains("PERCENT-COMPLETE:100") &&
            server.Value.Contains($"COMPLETED:{stamp.UtcDateTime:yyyyMMddTHHmmssZ}"), "Read the VTODO completion instant");
        current = (await Run(Edit("completed", false))).Tasks.Single();
        check(!current.Completed && current.CompletedAt == null && !server.Value!.Contains("COMPLETED:"), "Reopen");
        var writes = server.Writes;
        server.Offline = true;
        await Reject("uncertain", Edit("title", "Saved before disconnect"));
        server.Offline = false;
        current = (await Run()).Tasks.Single();
        check(current.Title == "Saved before disconnect" && server.Writes == writes + 1, "Never retry ambiguous writes");
        var deleted = await Run(ReminderChange.Delete(current));
        check(deleted.ChangedId == current.Id && deleted.Tasks.Length == 0 && server.Value == null,
            "If-Match delete checks absence and refreshes the listing");
    }
}
