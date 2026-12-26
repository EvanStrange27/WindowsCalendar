using System.Text.Json;
using WindowsCalendar.Core;

static class ReadChecks
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool valid, string label)
        {
            if (!valid) throw new Exception(label);
            checks++;
        }

        var day = new DateOnly(2031, 1, 31);
        var book = new CalendarBook(true, day);
        var reader = new ReadService(book);
        var disabled = new ReadService(new CalendarBook(false, day));
        static string Request(string name, object arguments) => JsonSerializer.Serialize(new { name, arguments });
        JsonElement Call(string name, object arguments, bool privacy = false, bool paused = false) =>
            JsonElement.Parse(reader.Handle(Request(name, arguments), privacy, paused));
        JsonElement Data(string name, object arguments) => Call(name, arguments).GetProperty("data");
        JsonElement Items(string name, object arguments) => Data(name, arguments).GetProperty("items");
        static string? Error(JsonElement result) => result.GetProperty("error").GetProperty("code").GetString();
        bool Invalid(string name, object arguments) => Error(Call(name, arguments)) == "INVALID_INPUT";
        static string? Id(JsonElement item) => item.GetProperty("id").GetString();

        Check(ReadTools.Definitions.Count == 7, "Seven read tools");
        var status = Data("system_status", new { });
        Check(status.GetProperty("access").ValueEquals("read"), "Demo access");
        Check(Call("system_status", new { }, paused: true).GetProperty("data").GetProperty("paused").GetBoolean(), "Paused");
        var privateStatus = Call("system_status", new { }, privacy: true).GetProperty("data");
        Check(privateStatus.GetProperty("access").ValueEquals("disabled") &&
            privateStatus.GetProperty("sources").GetArrayLength() == 0, "Private status");
        Check(Error(Call("task_list", new { }, privacy: true)) == "FORBIDDEN", "Private tasks");
        Check(Error(JsonElement.Parse(disabled.Handle(Request("event_list", new { }), false, false))) == "FORBIDDEN", "Non-demo");

        var calendars = Items("source_list", new { kind = "calendar" });
        Check(calendars.GetArrayLength() == 2 && calendars[0].GetProperty("capabilities").GetArrayLength() == 1, "Visible calendars");
        Check(Items("source_list", new { kind = "taskList" }).GetArrayLength() == 1, "Visible task lists");
        var zone = status.GetProperty("timeZone").GetString();
        var agenda = Items("agenda_list", new { from = day, toExclusive = day.AddDays(1), timeZone = zone });
        Check(agenda.GetArrayLength() == 5 && Id(agenda[0]) == book.Events[0].Id && Id(agenda[4]) == book.Tasks[1].Id, "Local day");
        var allDay = agenda[0].GetProperty("when");
        Check(allDay.GetProperty("startDate").Deserialize<DateOnly>() == day &&
            allDay.GetProperty("endDateExclusive").Deserialize<DateOnly>() == day.AddDays(1) &&
            !allDay.TryGetProperty("start", out _), "All-day date boundaries");
        var tomorrow = Items("agenda_list", new { from = day.AddDays(1), toExclusive = day.AddDays(2), timeZone = "Pacific/Kiritimati" });
        Check(!tomorrow.EnumerateArray().Any(row => Id(row) == book.Events[0].Id), "All-day entries stay on their date");
        var a = book.Events[1];
        var b = book.Events[2];
        var gap = Items("event_list", new { from = a.End, toExclusive = b.Start });
        Check(gap.GetArrayLength() == 1 && Id(gap[0]) == book.Events[0].Id, "Exclusive event range");
        var overlap = Items("event_list", new { from = a.Start.AddMinutes(1), toExclusive = b.End, sourceId = a.SourceId, query = "评审" });
        Check(overlap.GetArrayLength() == 1 && Id(overlap[0]) == a.Id, "Event source, text and intersection");
        Check(JsonElement.DeepEquals(overlap[0], Data("event_get", new { id = a.Id })), "Event detail");
        Check(Error(Call("event_get", new { id = book.Tasks[0].Id })) == "NOT_FOUND", "Wrong entity");
        Check(Items("task_list", new { }).GetArrayLength() == 3, "Open by default");
        Check(Items("task_list", new { state = "completed" }).GetArrayLength() == 1, "Undated without range");
        Check(Items("task_list", new { state = "completed", dueFrom = day }).GetArrayLength() == 0, "Undated with range");
        Check(Items("task_list", new { state = "all", dueFrom = day, dueBefore = day.AddDays(1), includeUndated = true }).GetArrayLength() == 2,
            "Include undated explicitly");
        Check(Id(Items("task_list", new { query = "样书" })[0]) == book.Tasks[0].Id, "Task query");
        Check(!Data("task_get", new { id = book.Tasks[0].Id }).TryGetProperty("notes", out _), "No notes by default");

        var first = Data("task_list", new { state = "all", limit = 2 });
        var cursor = first.GetProperty("nextCursor").GetString();
        var next = new { cursor, limit = 2, state = "all" };
        var second = Data("task_list", next);
        Check(Id(first.GetProperty("items")[0]) != Id(second.GetProperty("items")[0]) &&
            second.GetProperty("nextCursor").ValueKind == JsonValueKind.Null, "Cursor page");
        Check(Invalid("task_list", new { cursor, limit = 2, state = "open" }), "Changed filter");
        Check(Invalid("task_list", new { cursor, limit = 1, state = "all" }), "Changed page size");
        Check(Invalid("source_list", new { cursor, limit = 2 }), "Changed tool");
        Call("system_status", new { }, privacy: true);
        Check(Invalid("task_list", next), "Revoked cursor");
        var old = Data("task_list", new { limit = 1 }).GetProperty("nextCursor").GetString();
        book.Apply(book.PreviewToggle(book.Tasks[0].Id)!);
        Check(Invalid("task_list", new { limit = 1, cursor = old }), "Stale snapshot");
        Check(Data("task_get", new { id = book.Tasks[0].Id }).GetProperty("version").ValueEquals("v2"), "New version");

        Check(Invalid("agenda_list", new { from = day, toExclusive = day.AddDays(91), timeZone = zone }), "Over 90 days");
        Check(Invalid("agenda_list", new { from = day, toExclusive = day.AddDays(1), timeZone = "wrong" }), "Unknown zone");
        Check(Invalid("event_list", new { from = "2031-01-31T01:00:00", toExclusive = b.End }), "Missing offset");
        Check(Invalid("event_list", new { from = b.End, toExclusive = a.Start }), "Reversed times");
        Check(Invalid("task_list", new { dueFrom = "2031-02-29" }), "Invalid calendar date");
        Check(Invalid("task_list", new { dueFrom = day, dueBefore = day }), "Empty date interval");
        Check(Invalid("task_list", new { limit = 101 }), "Invalid page size");
        Check(Invalid("task_list", new { includeUndated = "false" }), "Boolean expected");
        Check(Invalid("event_get", new { }), "Missing ID");
        Check(Invalid("task_get", new { id = "bad\n" }), "Invalid ID");
        Check(Invalid("task_get", new { id = "ok", force = true }), "Extra field");
        Check(Invalid("task_list", new { state = "unknown" }), "Bad enum");
        Check(Invalid("change_apply", new { }), "Unimplemented tool");
        Check(Error(JsonElement.Parse(reader.Handle("""{"name":"task_list","arguments":{"limit":1,"limit":2}}""", false, false))) == "INVALID_INPUT",
            "Duplicate field");
        return checks;
    }
}
