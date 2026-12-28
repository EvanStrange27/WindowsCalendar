using System.Text.Json;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderManager
{
    private static string? ReadField(JsonElement input, string name) =>
        input.TryGetProperty(name, out var value) ? value.GetString() : null;

    bool ICloudAutomation.MatchesReminder(Todo task, JsonElement args)
    {
        if (task.SourceId == null || !automationItems.TryGetValue((task.SourceId, task.Id), out var row) ||
            row.Version != task.ReminderVersion) return false;
        if (args.TryGetProperty("tags", out var group))
        {
            bool Has(JsonElement token) => row.Tags.Any(t =>
                t.TrimStart('#').Equals(token.GetString()!.TrimStart('#'), StringComparison.OrdinalIgnoreCase));
            bool any = args.TryGetProperty("anyTag", out var flag) && flag.GetBoolean();
            if (!permissions.Scope.ReminderDetails ||
                !(any ? group.EnumerateArray().Any(Has) : group.EnumerateArray().All(Has))) return false;
        }
        return (!args.TryGetProperty("parentId", out var parent) || row.ParentId == parent.GetString()) &&
            (!args.TryGetProperty("sectionId", out var section) || row.SectionId == section.GetString()) &&
            (!args.TryGetProperty("tag", out var tag) || permissions.Scope.ReminderDetails &&
                row.Tags.Contains(tag.GetString()!, StringComparer.OrdinalIgnoreCase));
    }

    void ICloudAutomation.AddReminderDetails(Todo task, Dictionary<string, object?> data, bool attachments)
    {
        if (task.SourceId == null || !automationItems.TryGetValue((task.SourceId, task.Id), out var row) ||
            row.Version != task.ReminderVersion) throw new ChangeRejected("CONFLICT");
        var scope = permissions.Scope;
        data["parentId"] = row.ParentId;
        data["hasChildren"] = row.HasChildren;
        data["sectionId"] = row.SectionId;
        data["recurring"] = row.Recurring;
        if (row.Repeat is { Length: > 0 and <= 2048 }) data["repeat"] = row.Repeat;
        data["messaging"] = row.Messaging;
        if (attachments && scope.Attachments) data["imageCount"] = row.ImageCount;
        if (scope.ReminderDetails)
        {
            if (row.Tags.Length <= 32 && row.Tags.All(t => t.Length is > 0 and <= 64)) data["tags"] = row.Tags;
            if (row.Url.Length is > 0 and <= 4096) data["url"] = row.Url;
            if (row.Location is { Name.Length: > 0 and <= 160, Radius: >= 50 and <= 10000,
                Lat: >= -90 and <= 90, Lon: >= -180 and <= 180 } pos)
                data["location"] = new { name = pos.Name, lat = pos.Lat, lon = pos.Lon, radius = pos.Radius, leaving = pos.Leaving };
        }
        data["editableFields"] = data["writable"] is true
            ? EditableFields(row, automationLists[task.SourceId].Owner.Batch!).ToArray() : Array.Empty<string>();
    }

    private IEnumerable<string> EditableFields(ReminderItem? row, ReminderBatch batch)
    {
        bool cloud = batch.Backend == "cloudkit";
        bool schedule = row == null || row.CanSchedule && (!cloud || row.Urgent != null);
        var scope = permissions.Scope;
        yield return "title";
        yield return "priority";
        if (scope.Notes) yield return "notes";
        if (scope.ReminderDetails && row?.CanUrl != false) yield return "url";
        if (schedule) { yield return "dueDate"; yield return "remindAt"; }
        if (!cloud) yield break;
        if (scope.ReminderDetails && row?.CanTags != false) yield return "tags";
        if (scope.ReminderDetails && row?.CanLocation != false) yield return "location";
        if (row == null || row.Flagged != null) yield return "flagged";
        if ((row?.CanUrgent ?? batch.CanUrgent) && (schedule || row?.Time != null || row?.Urgent == true)) yield return "urgent";
        if (schedule && row?.Completed != true && row is not { Recurring: true, Repeat: null }) yield return "repeat";
        if (scope.Attachments) yield return "imageUploadId";
    }

    private bool FullReminderAccess(AccessSource source)
    {
        var group = permissions.Groups().SingleOrDefault(g => AccountPermissions.Member(g, source));
        return group != null && !permissions.Legacy(group);
    }

    object ICloudAutomation.ReminderListInfo(AccessSource source, JsonElement args)
    {
        var batch = VerifyAccess(source, false).Batch!;
        var list = automationLists[source.Id].List;
        int offset = args.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
        var version = ReadField(args, "ifVersion");
        if ((offset > 0 || version != null) && (version == null || version != list.Version))
            throw new ChangeRejected("CONFLICT");
        if (offset > list.Sections.Length) throw new ChangeRejected("INVALID_INPUT");
        bool canManage = permissions.Scope.CanWrite(source.Id) && batch.Backend == "cloudkit" &&
            list.Version != null && FullReminderAccess(source);
        var sections = list.Sections.Skip(offset).Take(20).Select(s =>
            new { id = s.Id, version = s.Version, name = s.Name.Length <= 256 ? s.Name : "未命名分区" }).ToArray();
        return new
        {
            kind = "reminderList", sourceId = list.Id, name = list.Name, version = list.Version,
            backend = batch.Backend, taskCount = batch.Tasks.Count(t => t.SourceId == list.Id),
            canManage, canDelete = canManage && permissions.Scope.CanDelete(source.Id) && batch.Lists.Length > 1 && !list.IsDefault,
            canUrgent = batch.CanUrgent, sectionsLoaded = list.SectionsLoaded, sections,
            nextOffset = offset + sections.Length < list.Sections.Length ? (int?)(offset + sections.Length) : null
        };
    }

    private static string CatalogTitle(string? input)
    {
        var value = input?.Trim();
        if (value is not { Length: > 0 and <= 64 } || value.Any(char.IsControl))
            throw new ChangeRejected("INVALID_INPUT");
        return value;
    }

    private CloudMutation PrepareCatalog(AccessSource source, string name, JsonElement args)
    {
        bool create = name == "reminder_list_create", delete = name == "reminder_list_delete",
            section = name == "reminder_section_create";
        args = args.Clone();
        var title = delete ? source.Name : CatalogTitle(ReadField(args, "name"));
        var owner = VerifyAccess(source, true, delete);
        var list = automationLists[source.Id].List;
        var version = ReadField(args, "ifVersion");
        void Recheck()
        {
            if (source.Id != ReadField(args, "sourceId") || VerifyAccess(source, true, delete) != owner ||
                !FullReminderAccess(source)) throw new ChangeRejected("FORBIDDEN");
            var live = automationLists[source.Id].List;
            var batch = owner.Batch!;
            if (batch.Backend != "cloudkit" || !create && live.Version == null ||
                section && !live.SectionsLoaded || delete && (batch.Lists.Length < 2 || live.IsDefault))
                throw new ChangeRejected("READ_ONLY");
            if (!create && live.Version != version || !delete && (section ?
                live.Sections.Any(s => s.Name.Equals(title, StringComparison.OrdinalIgnoreCase)) :
                batch.Lists.Any(l => l.Name.Equals(title, StringComparison.OrdinalIgnoreCase))))
                throw new ChangeRejected("CONFLICT");
        }
        Recheck();
        var command = name switch
        {
            "reminder_list_create" => ReminderChange.CreateList(owner.Batch!.Account, title),
            "reminder_list_update" => ReminderChange.RenameList(list, title),
            "reminder_list_delete" => ReminderChange.DeleteList(list),
            "reminder_section_create" => ReminderChange.CreateSection(list, title),
            _ => throw new ChangeRejected("INVALID_INPUT")
        };
        var data = new ItemData(source.Id, title);
        var change = new ItemChange(Guid.Empty, create ? Guid.NewGuid() : Guid.ParseExact(list.Id, "N"),
            create ? 0 : 1, data, delete, create ? null : data with { Title = list.Name }, StrictVersion: true);
        var detail = delete ? $"同时删除该清单中的 {owner.Batch!.Tasks.Count(t => t.SourceId == list.Id)} 条提醒事项和 {list.Sections.Length} 个分区。" :
            section ? $"在「{list.Name}」中新建分区。" : create ? "在所选清单所在的账户中新建清单。" : $"原清单「{list.Name}」";
        CloudConfirmation Confirm(ReminderBatch batch)
        {
            if (batch.ChangedId is not { } id || !Guid.TryParseExact(id, "N", out _) ||
                !create && !section && id != list.Id) throw new ReminderException("uncertain");
            if (delete)
            {
                if (batch.Lists.Any(l => l.Id == id) || batch.Tasks.Any(t => t.SourceId == id))
                    throw new ReminderException("uncertain");
                return new(id, null);
            }
            string? next = section ? batch.Lists.SingleOrDefault(l => l.Id == list.Id)?.Sections
                .SingleOrDefault(s => s.Id == id && s.Name == title)?.Version :
                batch.Lists.SingleOrDefault(l => l.Id == id && l.Name == title)?.Version;
            if (next == version || !Guid.TryParseExact(next, "N", out _)) throw new ReminderException("uncertain");
            return new(id, next);
        }
        return new(change, [delete ? "delete" : section ? "section" : "name"], version,
            SubmitOnce(owner, command, Recheck, Confirm), Details: detail);
    }
}
