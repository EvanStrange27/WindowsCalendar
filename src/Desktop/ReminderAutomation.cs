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
        Priority: Level(t.Priority),
        CreatedAt: t.CreatedAt?.LocalDateTime, Flagged: t.Flagged, Urgent: t.Urgent, IsReminder: true)
        { ReminderVersion = t.Version, CompletedAt = t.Completed ? t.CompletedAt : null,
            CompletedDate = t.Completed ? t.CompletedDate : null };

    internal IEnumerable<Todo> AutomationTasks()
    {
        var labels = AccessSources().ToDictionary(s => s.Id, s => s.DisplayName);
        return automationItems.Values.Select(t => Project(t, labels[t.SourceId]));
    }

    internal bool CanAutomate(Todo task) => Active && task.IsReminder && task.SourceId is { } source &&
        permissions.Scope.CanWrite(source) && automationLists.TryGetValue(source, out var entry) &&
        CanWriteList(entry.Owner, entry.List) &&
        automationItems.TryGetValue((source, task.Id), out var item) &&
        item.Editable && item.Version == task.ReminderVersion;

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
        if (!item.Editable || delete && (item.Recurring || item.HasChildren)) throw new ChangeRejected("READ_ONLY");
        return item;
    }

    internal CloudMutation PrepareReminder(AccessSource source, string name, JsonElement args, AutomationFiles? files = null)
    {
        if (name.StartsWith("reminder_", StringComparison.Ordinal)) return PrepareCatalog(source, name, args);
        bool create = name == "task_create", delete = name == "task_delete";
        var owner = VerifyAccess(source, write: true, delete);
        var batch = owner.Batch!;
        var list = automationLists[source.Id].List;
        var data = new ItemData(source.Id, "");
        ReminderItem? original = null, parent = null;
        AccessSource? destination = null;
        ReminderSection? section = null;
        string? sectionName = null;
        if (!create)
        {
            original = VerifyItem(source.Id, args.GetProperty("id").GetString()!,
                args.GetProperty("ifVersion").GetString(), delete);
            if (original.Recurring && name is not ("task_update" or "task_section")) throw new ChangeRejected("READ_ONLY");
            data = new(source.Id, original.Title, permissions.Scope.Notes ? original.Notes : null,
                original.DueDate, original.Completed, original.Time, Priority: Level(original.Priority));
        }
        else if (ReadField(args, "sourceId") != source.Id)
            throw new ChangeRejected("TARGET_REQUIRED");
        var baseline = create ? null : data;
        var patch = new Dictionary<string, object?>();
        var details = new List<string>();
        string[] fields;
        switch (name)
        {
            case "task_create":
            case "task_update":
                var input = create ? args : args.GetProperty("patch");
                if (create && (args.TryGetProperty("parentId", out _) || args.TryGetProperty("parentVersion", out _)))
                {
                    if (ReadField(args, "parentId") is not { } parentId || ReadField(args, "parentVersion") is not { } pv)
                        throw new ChangeRejected("INVALID_INPUT");
                    parent = VerifyItem(source.Id, parentId, pv, false);
                    if (batch.Backend != "cloudkit" || parent.ParentId != null) throw new ChangeRejected("READ_ONLY");
                    details.Add($"父任务「{parent.Title}」");
                }
                data = ApplyReminderFields(input, original, data, batch, patch, files, details);
                fields = patch.Keys.Select(k => k switch { "time" => "remindAt", "image" => "imageUploadId", _ => k })
                    .Where(k => k != "remindAt" || data.RemindAt != baseline?.RemindAt)
                    .Where(k => k != "dueDate" || data.DueDate != baseline?.DueDate)
                    .Concat(parent == null ? [] : new[] { "parentId" }).Order().ToArray();
                if (fields.Length == 0) throw new ChangeRejected("CONFLICT");
                break;
            case "task_move":
                if (batch.Backend != "cloudkit" || original!.HasChildren || original.ParentId != null || !list.SectionsLoaded)
                    throw new ChangeRejected("READ_ONLY");
                var target = ReadField(args, "destinationId");
                destination = permissions.Scope.Granted.SingleOrDefault(s => s.Kind == source.Kind &&
                    s.AccountId == source.AccountId && s.Id == target && target != source.Id);
                if (destination == null || VerifyAccess(destination, true) != owner ||
                    !automationLists[destination.Id].List.SectionsLoaded) throw new ChangeRejected("TARGET_REQUIRED");
                patch["destination"] = destination.Id;
                details.Add($"移到「{destination.DisplayName}」");
                fields = ["destinationId"];
                break;
            case "task_section":
                if (batch.Backend != "cloudkit" || !original!.CanSection || !list.SectionsLoaded)
                    throw new ChangeRejected("READ_ONLY");
                if (ReadField(args, "sectionName") is { } raw)
                {
                    sectionName = CatalogTitle(raw);
                    if (list.Sections.Any(s => s.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase)))
                        throw new ChangeRejected("CONFLICT");
                    details.Add($"新建并移入分区「{sectionName}」");
                }
                else
                {
                    var id = ReadField(args, "sectionId");
                    if (id == original.SectionId) throw new ChangeRejected("CONFLICT");
                    if (id != null)
                    {
                        section = list.Sections.SingleOrDefault(s => s.Id == id) ?? throw new ChangeRejected("NOT_FOUND");
                        if (section.Version != ReadField(args, "sectionVersion")) throw new ChangeRejected("CONFLICT");
                    }
                    details.Add(section == null ? "移出分区" : $"移入分区「{section.Name}」");
                }
                fields = ["sectionId"];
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
        var command = create ? ReminderChange.Create(source.Id, patch, parent) :
            delete ? ReminderChange.Delete(original!) : name == "task_section"
                ? ReminderChange.SetSection(original!, section, sectionName) : ReminderChange.Edit(original!, patch);
        var key = create ? Guid.ParseExact(command.RequestId!, "D") : Guid.ParseExact(original!.Id, "N");
        var change = new ItemChange(Guid.Empty, key, create ? 0 : 1, data, delete, baseline, StrictVersion: true);
        void Recheck()
        {
            if (owner != VerifyAccess(source, true, delete, patch.ContainsKey("notes")) ||
                patch.ContainsKey("image") && !permissions.Scope.Attachments ||
                (patch.ContainsKey("location") || patch.ContainsKey("url") || patch.ContainsKey("tags")) && !permissions.Scope.ReminderDetails ||
                destination != null && VerifyAccess(destination, true) != owner)
                throw new ChangeRejected("FORBIDDEN");
            if (owner.Batch!.Backend != batch.Backend ||
                section != null && !automationLists[source.Id].List.Sections.Contains(section))
                throw new ChangeRejected("CONFLICT");
            if (original != null) VerifyItem(source.Id, original.Id, original.Version, delete);
            if (parent != null) VerifyItem(source.Id, parent.Id, parent.Version, false);
        }
        var expected = data with { Notes = data.Notes ?? original?.Notes ?? "" };
        return new(change, fields, original?.Version,
            SubmitOnce(owner, command, Recheck, result =>
                ConfirmReminder(result, command, expected, original, section?.Id, sectionName)),
            Details: details.Count == 0 ? null : string.Join(" · ", details),
            StagedBytes: patch.GetValueOrDefault("image") is ReminderImage image ? image.Data.Length * 2L : 0);
    }

    private Func<CancellationToken, Task<CloudConfirmation>> SubmitOnce(ReminderAccount owner, ReminderChange command,
        Action recheck, Func<ReminderBatch, CloudConfirmation> confirm)
    {
        bool attempted = false;
        return async token =>
        {
            if (attempted) throw new ChangeRejected("CONFLICT");
            attempted = true;
            CloudConfirmation? verified = null;
            bool started = false;
            try
            {
                // Revalidate only after acquiring the same gate as the interactive editor and refresh.
                await ExchangeAsync(owner, null, command, null, token,
                    authorize: () =>
                    {
                        recheck();
                        if (Delivery?.HasUnsent(owner.Batch!.Account) == true) throw new ChangeRejected("BUSY");
                        started = true;
                    }, verifyResult: result => verified = confirm(result));
                return verified ?? throw new ChangeRejected("NEEDS_REVIEW");
            }
            catch (ChangeRejected) { throw; }
            catch (ReminderException e)
            {
                throw new ChangeRejected(e.Code switch
                {
                    "conflict" => "CONFLICT",
                    "input" or "date" or "tags" or "url" or "image" or "repeat" or "location" => "INVALID_INPUT",
                    "complex" or "children" or "readonly" or "lastList" or "sections" or "limit" => "READ_ONLY",
                    "target" => "TARGET_REQUIRED",
                    "expired" or "blocked" or "missing" or "davPassword" => "SOURCE_UNAVAILABLE",
                    _ => "NEEDS_REVIEW"
                });
            }
            catch (Exception) { throw new ChangeRejected(started ? "NEEDS_REVIEW" : "SOURCE_UNAVAILABLE"); }
        };
    }

    private static ItemData ApplyBasicFields(JsonElement input, ReminderItem? prior, ItemData data,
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
        if (at == null && prior?.Urgent == true && !(input.TryGetProperty("urgent", out var urgent) && !urgent.GetBoolean()))
            throw new ChangeRejected("READ_ONLY");
        if (day != data.DueDate || at != data.RemindAt)
            foreach (var field in ReminderFields.Schedule(day, at is { } t ? TimeOnly.FromDateTime(t.LocalDateTime) : null))
                patch.Add(field.Key, field.Value);
        return data with { DueDate = day, RemindAt = at };
    }

    private static CloudConfirmation ConfirmReminder(ReminderBatch result, ReminderChange command, ItemData expected,
        ReminderItem? prior, string? sectionId, string? sectionName)
    {
        if (result.ChangedId is not { } id || !Guid.TryParseExact(id, "N", out _) ||
            command.Id != null && command.Id != id || !result.Lists.Any(l => l.Id == command.SourceId))
            throw new ReminderException("uncertain");
        var row = result.Tasks.SingleOrDefault(t => t.Id == id);
        if (command.Action == "delete")
            return row == null ? new(id, null) : throw new ReminderException("uncertain");
        if (row == null || !Guid.TryParseExact(row.Version, "N", out _) || row.Version == command.Version ||
            row.SourceId != (command.Patch?.GetValueOrDefault("destination") as string ?? command.SourceId) ||
            !result.Lists.Any(l => l.Id == row.SourceId) || !MatchesPatch(result, command, row, prior, sectionId, sectionName) ||
            row.Title != expected.Title || row.Completed != expected.Completed ||
            row.DueDate != expected.DueDate || row.Time != expected.RemindAt ||
            row.Notes.ReplaceLineEndings("\n") != expected.Notes!.ReplaceLineEndings("\n"))
            throw new ReminderException("uncertain");
        return new(id, row.Version);
    }
}
