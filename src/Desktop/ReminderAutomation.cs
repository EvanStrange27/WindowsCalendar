using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderManager
{
    // Desktop visibility is a presentation preference. Automation gets a separate
    // index of verified accounts. The caller filters it by the live grants.
    private readonly Dictionary<(string List, string Id), ReminderItem> automationItems = [];
    private readonly Dictionary<string, (ReminderAccount Owner, ReminderList List)> automationLists = [];

    private void IndexAutomation()
    {
        automationItems.Clear();
        automationLists.Clear();
        if (!Active) return;
        var ready = Accounts.Where(a => a.Live && a.Saved!.Account == a.Batch!.Account && a.LastRead != null).ToArray();
        var lists = ready.SelectMany(a => a.Batch!.Lists.Select(l => (Owner: a, List: l)));
        foreach (var group in lists.GroupBy(x => x.List.Id))
            if (group.Count() == 1) automationLists.Add(group.Key, group.Single());
        foreach (var a in ready)
            foreach (var item in a.Batch!.Tasks)
                if (automationLists.TryGetValue(item.SourceId, out var entry) && entry.Owner == a)
                    automationItems.Add((item.SourceId, item.Id), item);
    }

    private static bool CanWriteList(ReminderAccount a, ReminderList list) =>
        a.Live && list.Writable && (a.Batch!.Backend == "cloudkit" ||
            a.Batch.Backend == "caldav" && a.Saved!.DavPassword != null && a.DavIssue == null);

    internal IEnumerable<AccessSource> AccessSources()
    {
        foreach (var (owner, list) in automationLists.Values)
        {
            bool writable = CanWriteList(owner, list);
            yield return new(list.Id, list.Name, SourceKind.Reminders, false, owner.LastRead!.Value,
                Label: owner.Label(list), CanWrite: writable, SupportsDelete: writable,
                AccountId: owner.Saved!.Account, AccountLabel: "iCloud · " + owner.Name);
        }
    }

    private static Todo Project(ReminderItem t, string label) => new(t.Id, t.Title, t.DueDate, t.Completed,
        List: label, Notes: t.Notes, RemindAt: t.Time, SourceId: t.SourceId,
        Priority: t.Priority switch { 1 => TaskPriority.High, 5 => TaskPriority.Normal, 9 => TaskPriority.Low, _ => null },
        CreatedAt: t.CreatedAt?.LocalDateTime, Flagged: t.Flagged, Urgent: t.Urgent, IsReminder: true)
        { ReminderVersion = t.Version };

    internal IEnumerable<Todo> AutomationTasks()
    {
        var labels = AccessSources().ToDictionary(s => s.Id, s => s.DisplayName);
        return automationItems.Values.Select(t => Project(t, labels[t.SourceId]));
    }

    internal bool CanAutomate(Todo task) => Active && task.IsReminder && task.SourceId is { } source &&
        permissions.Scope.CanWrite(source) && automationLists.TryGetValue(source, out var entry) &&
        CanWriteList(entry.Owner, entry.List) &&
        automationItems.TryGetValue((source, task.Id), out var item) &&
        item.Editable && !item.Recurring && item.Version == task.ReminderVersion;

    private ReminderAccount VerifyAccess(AccessSource source, bool write, bool delete = false, bool notes = false)
    {
        var scope = permissions.Scope;
        if (!Active || source.Kind != SourceKind.Reminders || source.AccountId == null ||
            !automationLists.TryGetValue(source.Id, out var entry) || !entry.Owner.Live ||
            entry.Owner.Saved?.Account != source.AccountId || entry.Owner.Batch?.Account != source.AccountId ||
            entry.List.Name != source.Name ||
            !scope.Granted.Any(s => s.Kind == source.Kind && s.AccountId == source.AccountId &&
                s.Id == source.Id && s.Name == source.Name && s.DisplayName == source.DisplayName) ||
            write && (!CanWriteList(entry.Owner, entry.List) || !scope.CanWrite(source.Id)) ||
            delete && !scope.CanDelete(source.Id) || notes && !scope.Notes)
            throw new ChangeRejected("FORBIDDEN");
        return entry.Owner;
    }

    private ReminderItem VerifyItem(string source, string id, string? version, bool delete)
    {
        if (!automationItems.TryGetValue((source, id), out var item)) throw new ChangeRejected("NOT_FOUND");
        if (item.Version != version) throw new ChangeRejected("CONFLICT");
        if (!item.Editable || item.Recurring || delete && item.HasChildren) throw new ChangeRejected("READ_ONLY");
        return item;
    }

    internal CloudMutation PrepareReminder(AccessSource source, string name, JsonElement args)
    {
        bool create = name == "task_create", delete = name == "task_delete";
        var owner = VerifyAccess(source, write: true, delete);
        var data = new ItemData(source.Id, "");
        ReminderItem? original = null;
        if (!create)
        {
            original = VerifyItem(source.Id, args.GetProperty("id").GetString()!,
                args.GetProperty("ifVersion").GetString(), delete);
            data = new(source.Id, original.Title, permissions.Scope.Notes ? original.Notes : null,
                original.DueDate, original.Completed, original.Time);
        }
        else if (!args.TryGetProperty("sourceId", out var target) || target.GetString() != source.Id)
            throw new ChangeRejected("TARGET_REQUIRED");
        var baseline = create ? null : data;
        var patch = new Dictionary<string, object?>();
        string[] fields;
        switch (name)
        {
            case "task_create":
            case "task_update":
                var input = create ? args : args.GetProperty("patch");
                if (input.TryGetProperty("notes", out _) && !permissions.Scope.Notes)
                    throw new ChangeRejected("FORBIDDEN");
                data = ApplyReminderFields(input, original, data, owner.Batch!.Backend == "cloudkit", patch);
                fields = patch.Keys.Select(k => k == "time" ? "remindAt" : k)
                    .Where(k => k != "remindAt" || data.RemindAt != baseline?.RemindAt)
                    .Where(k => k != "dueDate" || data.DueDate != baseline?.DueDate)
                    .Order().ToArray();
                if (fields.Length == 0) throw new ChangeRejected("CONFLICT");
                break;
            case "task_complete":
            case "task_reopen":
                var completed = name == "task_complete";
                if (data.Completed == completed) throw new ChangeRejected("CONFLICT");
                patch["completed"] = completed;
                data = data with { Completed = completed };
                fields = ["completed"];
                break;
            case "task_delete":
                fields = ["delete"];
                break;
            default: throw new ChangeRejected("INVALID_INPUT");
        }
        data.Validate();
        var command = create ? ReminderChange.Create(source.Id, patch) :
            delete ? ReminderChange.Delete(original!) : ReminderChange.Edit(original!, patch);
        var id = create ? Guid.ParseExact(command.RequestId!, "D") : Guid.ParseExact(original!.Id, "N");
        var change = new ItemChange(Guid.Empty, id, create ? 0 : 1, data, delete, baseline, StrictVersion: true);
        bool attempted = false;
        async Task<CloudConfirmation> Submit(CancellationToken token)
        {
            if (attempted) throw new ChangeRejected("CONFLICT");
            attempted = true;
            void Authorize()
            {
                if (owner != VerifyAccess(source, write: true, delete, patch.ContainsKey("notes")))
                    throw new ChangeRejected("FORBIDDEN");
                if (original != null) VerifyItem(source.Id, original.Id, original.Version, delete);
            }
            CloudConfirmation? verified = null;
            bool started = false;
            try
            {
                // This callback runs after taking the same gate as the desktop,
                // refreshes and Notes requests, including when the list is hidden.
                await ExchangeAsync(owner, null, command, null, token,
                    authorize: () => { Authorize(); started = true; },
                    verifyResult: result => verified = ConfirmReminder(result, command,
                        data with { Notes = data.Notes ?? original?.Notes ?? "" }));
                return verified ?? throw new ChangeRejected("NEEDS_REVIEW");
            }
            catch (ChangeRejected) { throw; }
            catch (ReminderException e)
            {
                throw new ChangeRejected(e.Code switch
                {
                    "conflict" => "CONFLICT", "input" or "date" => "INVALID_INPUT",
                    "complex" or "children" or "readonly" => "READ_ONLY", "target" => "TARGET_REQUIRED",
                    "expired" or "blocked" or "missing" or "davPassword" => "SOURCE_UNAVAILABLE",
                    _ => "NEEDS_REVIEW"
                });
            }
            catch (Exception) { throw new ChangeRejected(started ? "NEEDS_REVIEW" : "SOURCE_UNAVAILABLE"); }
        }
        return new(change, fields, original?.Version, Submit);
    }

    private static ItemData ApplyReminderFields(JsonElement input, ReminderItem? prior, ItemData data,
        bool cloud, Dictionary<string, object?> patch)
    {
        if (input.TryGetProperty("title", out var titleField))
        {
            var raw = titleField.GetString()!;
            if (raw.Any(char.IsControl)) throw new ChangeRejected("INVALID_INPUT");
            var title = raw.Trim();
            if (title != data.Title) patch["title"] = title;
            data = data with { Title = title };
        }
        if (input.TryGetProperty("notes", out var notesField))
        {
            var notes = notesField.GetString()?.ReplaceLineEndings("\n") ?? "";
            if (notes.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) throw new ChangeRejected("INVALID_INPUT");
            if (notes != (data.Notes ?? "").ReplaceLineEndings("\n")) patch["notes"] = notes;
            data = data with { Notes = notes };
        }
        bool setDay = input.TryGetProperty("dueDate", out var dayField);
        bool setTime = input.TryGetProperty("remindAt", out var timeField);
        if (!setDay && !setTime) return data;
        if (prior != null && (!prior.CanSchedule || cloud && prior.Urgent == null))
            throw new ChangeRejected("READ_ONLY");
        DateOnly? day = setDay ? dayField.Deserialize<DateOnly?>() : data.DueDate;
        DateTimeOffset? at = setTime ? timeField.Deserialize<DateTimeOffset?>()?.ToLocalTime() : data.RemindAt;
        if (at != null && !setDay && day == null) day = DateOnly.FromDateTime(at.Value.LocalDateTime);
        if (cloud && day?.Year is < 1900 or > 4000) throw new ChangeRejected("INVALID_INPUT");
        if (day == null && !setTime) at = null;
        if (at is { } instant)
        {
            var local = instant.LocalDateTime;
            if (day == null || setTime && DateOnly.FromDateTime(local) != day ||
                local.Ticks % TimeSpan.TicksPerMinute != 0) throw new ChangeRejected("INVALID_INPUT");
            var wall = day.Value.ToDateTime(TimeOnly.FromDateTime(local));
            if (TimeZoneInfo.Local.IsInvalidTime(wall) || TimeZoneInfo.Local.IsAmbiguousTime(wall))
                throw new ChangeRejected("INVALID_INPUT");
            at = new DateTimeOffset(wall);
        }
        if (at == null && prior?.Urgent == true) throw new ChangeRejected("READ_ONLY");
        if (day != data.DueDate || at != data.RemindAt)
            foreach (var field in ReminderFields.Schedule(day, at is { } t ? TimeOnly.FromDateTime(t.LocalDateTime) : null))
                patch.Add(field.Key, field.Value);
        return data with { DueDate = day, RemindAt = at };
    }

    private static CloudConfirmation ConfirmReminder(ReminderBatch result, ReminderChange command, ItemData expected)
    {
        if (result.ChangedId is not { } id || !Guid.TryParseExact(id, "N", out _) ||
            command.Id != null && command.Id != id || !result.Lists.Any(l => l.Id == command.SourceId))
            throw new ReminderException("uncertain");
        var row = result.Tasks.SingleOrDefault(t => t.Id == id);
        if (command.Action == "delete")
            return row == null ? new(id, null) : throw new ReminderException("uncertain");
        if (row == null || !Guid.TryParseExact(row.Version, "N", out _) || row.Version == command.Version ||
            row.SourceId != command.SourceId || row.Title != expected.Title || row.Completed != expected.Completed ||
            row.DueDate != expected.DueDate || row.Time != expected.RemindAt ||
            row.Notes.ReplaceLineEndings("\n") != expected.Notes!.ReplaceLineEndings("\n"))
            throw new ReminderException("uncertain");
        return new(id, row.Version);
    }
}
