using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

/// <summary>One instance on the desktop dispatcher. Both CLI and MCP queries pass through here.</summary>
public sealed class ReadService(CalendarBook book, AutomationRequests? automation = null, AccountScope? scope = null)
{
    private const string TaskSource = DemoWorkspace.TaskSource;
    private static readonly string Version = typeof(ReadService).Assembly.GetName().Version!.ToString(3);
    private static readonly string Zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var id)
        ? id : TimeZoneInfo.Local.Id;
    private sealed record Cursor(string Token, string Query, int Offset, long Expires);
    private readonly List<Cursor> cursors = [];
    private readonly AutomationFiles files = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        // Frames contain JSON only. Preserve Base64 and Unicode byte counts.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public Func<AccessSource, Appointment, EventFile, CancellationToken, Task<byte[]>>? ReadFile { get; init; }
    public Func<AccessSource, Todo, CancellationToken, Task<string>>? ReadTaskNotes { get; init; }
    public Func<AccessSource, Appointment, CancellationToken, Task<ItemChange>>? DuplicateEvent { get; init; }
    public void ExpireTransfers() => files.Expire();
    public void ResetTransfers() => files.Reset();
    private DateTimeOffset snapshot = book.AsOf;
    private IReadOnlyList<Todo> tasks = book.Tasks;
    private IReadOnlyList<Appointment> events = book.Demo ? book.Events : book.CloudEvents;
    private long generation;
    private long permission;
    public IAppAutomation? App { get; set; }
    public Func<string, JsonElement, AutomationFiles, object>? DemoNotes { get; set; }
    public AutomationRequests? Actions { get; set; } = automation;
    public ICloudAutomation? Cloud { get; init; }
    private bool Writable => Actions?.WriteEnabled == true && (book.Demo || scope?.HasWrite == true);
    private bool CanModify(string id) => Writable && (book.Demo || Actions!.CanModify(id));
    private IEnumerable<Appointment> Events => book.Demo ? book.Events :
        book.CloudEvents.Where(e => scope!.Allows(SourceKind.ICloud, e.SourceId));
    private IEnumerable<Todo> Todos => book.Demo ? book.Tasks :
        book.Tasks.Where(t => !t.IsReminder && scope!.Allows(SourceKind.Outlook, t.SourceId))
            .Concat((Cloud?.AutomationTasks() ?? book.Tasks.Where(t => t.IsReminder))
                .Where(t => scope!.Allows(SourceKind.Reminders, t.SourceId)));

    public void ClearCursors() => cursors.Clear();

    public string Handle(string request, bool privacy, bool paused) =>
        HandleAsync(request, privacy, paused, default).GetAwaiter().GetResult();

    public async Task<string> HandleAsync(string request, bool privacy, bool paused, CancellationToken token)
    {
        if (privacy) scope?.Revoke();
        scope?.Reconcile();
        var grants = scope?.Granted ?? [];
        bool enabled = (book.Demo || grants.Count > 0 || scope?.App.Enabled == true) && !privacy;
        if (!enabled || paused || generation != (Actions?.Generation ?? 0)) files.Reset();
        if (!enabled && book.Demo) Actions?.SetWriteEnabled(false);
        if (!enabled || snapshot != book.AsOf || !ReferenceEquals(tasks, book.Tasks) ||
            !ReferenceEquals(events, book.Demo ? book.Events : book.CloudEvents) || permission != (scope?.Generation ?? 0) ||
            generation != (Actions?.Generation ?? 0))
        {
            ClearCursors();
            snapshot = book.AsOf;
            tasks = book.Tasks;
            events = book.Demo ? book.Events : book.CloudEvents;
            permission = scope?.Generation ?? 0;
            generation = Actions?.Generation ?? 0;
        }

        try
        {
            using var doc = JsonDocument.Parse(request, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var message = doc.RootElement;
            if (message.ValueKind != JsonValueKind.Object || message.GetPropertyCount() != 2 ||
                !message.TryGetProperty("name", out var tool) || tool.ValueKind != JsonValueKind.String ||
                !message.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object)
                return Invalid();
            string name = tool.GetString()!;
            if (!enabled && name != "system_status")
                return ReadTools.Error("FORBIDDEN", "当前模式未开放自动化查询。");
            var definition = ReadTools.All.FirstOrDefault(t => t.GetProperty("name").ValueEquals(name));
            if (definition.ValueKind == JsonValueKind.Undefined || !Valid(args, definition.GetProperty("inputSchema")))
                return Invalid();

            bool Allowed(string? toolName) => toolName == "system_status" ||
                enabled && toolName != null &&
                (!toolName.StartsWith("demo_note_", StringComparison.Ordinal) || book.Demo && Writable && DemoNotes != null) &&
                (AppAccess.Area(toolName) == null ||
                    !book.Demo && App?.Supports(toolName) == true) && (!(toolName.StartsWith("note_", StringComparison.Ordinal) ||
                    toolName.StartsWith("reminder_", StringComparison.Ordinal) || toolName == "task_section" || toolName == "task_move" && book.Demo) ||
                    !book.Demo && Cloud != null) &&
                (book.Demo ? Writable || toolName is not ("file_upload" or "file_download") : scope!.Supports(toolName));
            if (!Allowed(name) || !book.Demo && NotesRequested(args) && scope?.Notes != true)
                throw new ChangeRejected("FORBIDDEN");
            DateTimeOffset asOf = !enabled ? DateTimeOffset.UtcNow : book.Demo ? book.AsOf : grants.Count == 0 ? DateTimeOffset.UtcNow : grants.Min(s => s.LastRead);
            var warnings = new List<string>();
            if (paused) warnings.Add("paused");
            var usesCalendar = grants.Any(s => s.Kind == SourceKind.ICloud);
            if (!book.Demo && enabled)
            {
                if (usesCalendar && book.UnsupportedEvents > 0 ||
                    Events.Any(e => !ValidTitle(e.Title) || scope!.Locations && e.Location?.Length > 256 ||
                        NotesRequested(args) && e.Notes?.Length > 4096) ||
                    Todos.Any(t => !ValidTitle(t.Title) || NotesRequested(args) && t.Notes?.Length > 4096))
                    warnings.Add("partial");
                if (DateTimeOffset.UtcNow - asOf > TimeSpan.FromMinutes(5)) warnings.Add("oldSnapshot");
                if (grants.Any(s => s.Pending > 0 || s.Uncertain > 0)) warnings.Add("unconfirmed");
                if (grants.Any(s => s.Refreshing)) warnings.Add("syncing");
                if (grants.Any(s => s.RefreshFailed)) warnings.Add("refreshFailed");
            }
            void Coverage(DateOnly first, DateOnly last)
            {
                if (usesCalendar && (book.CloudCoverage(first) is CalendarCoverage.NotRead or CalendarCoverage.OutsideRange ||
                    book.CloudCoverage(last) is CalendarCoverage.NotRead or CalendarCoverage.OutsideRange))
                    if (!warnings.Contains("outsideWindow")) warnings.Add("outsideWindow");
            }
            string Success(object data) => JsonSerializer.Serialize(new
            {
                apiVersion = "1", ok = true, asOf, stale = warnings.Count != 0, warnings, data
            }, Json);
            if (name == "system_status")
            {
                IEnumerable<object> Providers()
                {
                    if (!enabled) yield break;
                    foreach (var kind in new[] { SourceKind.ICloud, SourceKind.Outlook, SourceKind.Reminders, SourceKind.Notes })
                    {
                        var sources = grants.Where(s => s.Kind == kind).ToArray();
                        if (book.Demo ? kind is SourceKind.Reminders or SourceKind.Notes : sources.Length == 0) continue;
                        yield return new
                        {
                            provider = kind switch { SourceKind.ICloud => "icloud", SourceKind.Reminders => "reminders",
                                SourceKind.Notes => "notes", _ => "outlook" },
                            state = sources.Any(s => s.Refreshing) ? "syncing" :
                                sources.Any(s => s.RefreshFailed) ? "error" : "ready",
                            pending = sources.Sum(s => s.Pending), uncertain = sources.Sum(s => s.Uncertain),
                            lastRead = kind == SourceKind.Notes ?
                                sources.Any(s => s.CatalogRead == null) ? null : sources.Min(s => s.CatalogRead) :
                                book.Demo ? book.AsOf : sources.Min(s => s.LastRead)
                        };
                    }
                }
                return Success(new
                {
                    kind = "status", appVersion = Version, timeZone = Zone, paused, mode = book.Demo ? "demo" : "account",
                    access = !enabled ? "disabled" : Writable ? "write" : "read",
                    autoApprove = enabled && !paused && Writable && Actions!.AutoApprove,
                    autoApproveDeletes = enabled && !paused && Writable && Actions!.AutoApproveDeletes,
                    availableTools = (Writable || !book.Demo ? ReadTools.All : ReadTools.Definitions)
                        .Select(t => t.GetProperty("name").GetString()).Where(Allowed),
                    sources = Providers()
                });
            }
            if (name.StartsWith("demo_note_", StringComparison.Ordinal))
            {
                if (paused) throw new ChangeRejected("BUSY");
                var action = DemoNotes!(name, args, files);
                return action is AppMutation command ? Success(Actions!.PreviewDemoNote(command)) : Success(action);
            }
            if (AppAccess.Area(name) != null)
            {
                if (paused) throw new ChangeRejected("BUSY");
                if (name is "app_activity" or "change_cancel")
                {
                    if (!Writable) throw new ChangeRejected("FORBIDDEN");
                    return name == "app_activity" ? Success(Actions!.Activity()) :
                        Success(Actions!.Withdraw(args.GetProperty("requestId").GetGuid()));
                }
                var prepared = App!.Prepare(name, args, scope!);
                if (prepared is not AppMutation operation) return Success(prepared);
                if (!Writable) throw new ChangeRejected("FORBIDDEN");
                return Success(Actions!.PreviewApp(name, operation));
            }
            bool attachments = args.TryGetProperty("includeAttachments", out var flag) && flag.GetBoolean();
            if (attachments || args.TryGetProperty("attachments", out _) ||
                args.TryGetProperty("patch", out var changes) && changes.TryGetProperty("attachments", out _))
            {
                if (book.Demo ? !Writable : scope?.Attachments != true) throw new ChangeRejected("FORBIDDEN");
            }
            if (name is "event_get" or "event_duplicate")
            {
                if (Events.FirstOrDefault(e => e.Id == Text(args, "id")) is not { } item) return Missing();
                if (name == "event_get")
                    return Success(EventData(SelectEvent(item, args), NotesRequested(args), attachments, Text(args, "scope") == "series"));
                if (paused) throw new ChangeRejected("BUSY");
                if (!Writable) throw new ChangeRejected("READ_ONLY");
                if (item.Recurring != (Text(args, "scope") == "occurrence")) throw new ChangeRejected("INVALID_INPUT");
                if (Text(args, "ifVersion") != $"v{item.Revision}") throw new ChangeRejected("CONFLICT");
                if (book.Demo) return Success(Actions!.Duplicate(item, null));
                var original = grants.Single(s => s.Id == item.SourceId);
                if (!scope!.CanWrite(item.SourceId) || DuplicateEvent == null ||
                    item.Options?.Attachments != null && !scope.Attachments ||
                    item.Notes != null && !scope.Notes || item.Location != null && !scope.Locations ||
                    item.Options?.Url != null && !scope.CalendarLinks) throw new ChangeRejected("FORBIDDEN");
                var copy = await WithAccess(original, ct => DuplicateEvent(original, item, ct), token);
                if (!Events.Contains(item)) throw new ChangeRejected("CONFLICT");
                return Success(Actions!.Duplicate(item, copy));
            }
            if (name == "task_get")
            {
                if (Todos.FirstOrDefault(t => t.Id == Text(args, "id")) is not { } task) return Missing();
                if (!book.Demo && !task.IsReminder && NotesRequested(args) && ReadTaskNotes != null)
                {
                    if (paused) throw new ChangeRejected("BUSY");
                    var list = grants.Single(s => s.Kind == SourceKind.Outlook && s.Id == task.SourceId);
                    string note = await WithAccess(list, ct => ReadTaskNotes(list, task, ct), token);
                    if (!Todos.Contains(task)) throw new ChangeRejected("CONFLICT");
                    if (note.Length > 4096 && !warnings.Contains("partial")) warnings.Add("partial");
                    task = task with { Notes = note };
                }
                return Success(TaskData(task, NotesRequested(args), attachments));
            }

            var source = Text(args, "sourceId");
            var query = Text(args, "query") ?? "";
            IEnumerable<object> rows;
            switch (name)
            {
                case "file_upload" or "file_download":
                    if (paused) throw new ChangeRejected("BUSY");
                    if (name == "file_download" && Text(args, "kind") == "subscription")
                    {
                        if (scope?.App.Subscriptions != true || !scope.Attachments || App == null)
                            throw new ChangeRejected("FORBIDDEN");
                        var inline = App.SubscriptionFile(args);
                        return Success(await files.GetAsync(args, () => Task.FromResult(
                            new AttachmentContent(inline.Name, inline.MediaType, inline.Bytes())), token));
                    }
                    var binding = grants.SingleOrDefault(row => row.Id == source);
                    if (book.Demo ? source is not (DemoWorkspace.Work or DemoWorkspace.Life) &&
                        !(source == "demo_notes" && name == "file_upload" && DemoNotes != null) :
                        scope?.Attachments != true || binding?.Kind is not (SourceKind.ICloud or SourceKind.Notes or SourceKind.Reminders))
                        throw new ChangeRejected("FORBIDDEN");
                    if (name == "file_upload")
                    {
                        if (!Writable || !book.Demo && !scope!.CanWrite(source!)) throw new ChangeRejected("FORBIDDEN");
                        return Success(files.Append(source!, args));
                    }
                    if (binding?.Kind == SourceKind.Notes && Cloud != null && Text(args, "kind") == "note" && !args.TryGetProperty("scope", out _))
                        return Success(await DownloadCloud(binding, args, token));
                    if (Text(args, "kind") != "event" || args.TryGetProperty("trash", out _))
                        throw new ChangeRejected("FORBIDDEN");
                    var entry = Events.SingleOrDefault(e => e.SourceId == source && e.Id == Text(args, "id"))
                        ?? throw new ChangeRejected("NOT_FOUND");
                    if (Text(args, "ifVersion") != $"v{entry.Revision}") throw new ChangeRejected("CONFLICT");
                    var file = SelectEvent(entry, args).Options?.Attachments?.Items.SingleOrDefault(f => f.Key == Text(args, "fileId"))
                        ?? throw new ChangeRejected("NOT_FOUND");
                    using (var authorized = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        if (scope != null) scope.PermissionsChanged += authorized.Cancel;
                        try
                        {
                            var part = await files.GetAsync(args, async () =>
                            {
                                var bytes = file.Kind is EventFileKind.Inline or EventFileKind.Upload ? file.Bytes() :
                                    !book.Demo && ReadFile != null && file.Kind == EventFileKind.Managed
                                        ? await ReadFile(binding!, entry, file, authorized.Token)
                                        : throw new ChangeRejected("READ_ONLY");
                                return new(file.Name, file.MediaType, bytes);
                            }, authorized.Token);
                            scope?.Reconcile();
                            if (authorized.IsCancellationRequested || !book.Demo && scope?.Attachments != true)
                                throw new ChangeRejected("FORBIDDEN");
                            if (!Events.Contains(entry)) throw new ChangeRejected("CONFLICT");
                            return Success(part);
                        }
                        finally { if (scope != null) scope.PermissionsChanged -= authorized.Cancel; }
                    }
                case "note_folders" or "note_list" or "note_get" or "note_document" or "note_create" or
                    "note_update" or "note_delete" or "note_folder_create" or "note_move" or "note_restore":
                    if (paused) throw new ChangeRejected("BUSY");
                    var account = grants.SingleOrDefault(s => s.Kind == SourceKind.Notes && s.Id == source)
                        ?? throw new ChangeRejected("FORBIDDEN");
                    bool write = Writable && scope!.CanWrite(account.Id);
                    if (name is "note_create" or "note_update" or "note_delete" or "note_move" or "note_restore" or "note_folder_create" &&
                        (!write || name == "note_delete" && !scope!.CanDelete(account.Id)))
                        throw new ChangeRejected("FORBIDDEN");
                    using (var authorized = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        scope!.PermissionsChanged += authorized.Cancel;
                        try
                        {
                            var result = await Cloud!.NotesAsync(account, name, args, write, authorized.Token,
                                scope.Attachments ? files : null);
                            scope.Reconcile();
                            if (authorized.IsCancellationRequested || !scope.Allows(SourceKind.Notes, account.Id))
                                throw new ChangeRejected("FORBIDDEN");
                            asOf = DateTimeOffset.UtcNow;
                            if (result is CloudMutation edit) return Success(Actions!.PreviewCloud(name, account, edit));
                            if (result is not object[] array) return Success(result);
                            rows = array;
                        }
                        finally { scope.PermissionsChanged -= authorized.Cancel; }
                    }
                    break;
                case "sync_refresh" when !book.Demo:
                    var refresh = scope!.RequestRefresh(source, paused);
                    return Success(source != null ? new { kind = "refresh", state = refresh, sourceId = source } :
                        new { kind = "refresh", state = refresh });
                case "reminder_list_get" or "reminder_list_create" or "reminder_list_update" or
                    "reminder_list_delete" or "reminder_section_create":
                    var catalog = grants.SingleOrDefault(g => g.Id == source && g.Kind == SourceKind.Reminders);
                    if (Cloud == null || catalog == null) throw new ChangeRejected("FORBIDDEN");
                    if (name == "reminder_list_get") return Success(Cloud.ReminderListInfo(catalog, args));
                    if (paused) throw new ChangeRejected("BUSY");
                    if (!Writable || !scope!.CanWrite(catalog.Id) ||
                        name == "reminder_list_delete" && !scope.CanDelete(catalog.Id)) throw new ChangeRejected("FORBIDDEN");
                    return Success(Actions!.PreviewCloud(name, catalog, Cloud.PrepareReminder(catalog, name, args)));
                case "source_list":
                    rows = Sources(Text(args, "kind"));
                    break;
                case "agenda_list":
                    var first = args.GetProperty("from").Deserialize<DateOnly>();
                    var after = args.GetProperty("toExclusive").Deserialize<DateOnly>();
                    var zone = Text(args, "timeZone")!;
                    if (after.DayNumber - first.DayNumber is < 1 or > 90 ||
                        !TimeZoneInfo.TryConvertIanaIdToWindowsId(zone, out _) ||
                        !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone)) return Invalid();
                    // All-day entries keep their calendar dates when querying in another zone.
                    Coverage(first, after.AddDays(-1));
                    var allDay = Events.Where(e => e.AllDay && DateOnly.FromDateTime(e.Start.Date) < after
                        && DateOnly.FromDateTime(e.End.Date) > first).OrderBy(e => e.Start);
                    var timed = Between(Midnight(first, timeZone), Midnight(after, timeZone)).Where(e => !e.AllDay);
                    rows = allDay.Concat(timed).Select(EventData).Concat(Tasks(args, first, after));
                    break;
                case "event_list":
                    var start = args.GetProperty("from").GetDateTimeOffset();
                    var end = args.GetProperty("toExclusive").GetDateTimeOffset();
                    if (start >= end || end - start > TimeSpan.FromDays(90)) return Invalid();
                    Coverage(DateOnly.FromDateTime(start.LocalDateTime), DateOnly.FromDateTime(end.AddTicks(-1).LocalDateTime));
                    if (source != null && !(book.Demo ? source is DemoWorkspace.Work or DemoWorkspace.Life :
                            scope!.Allows(SourceKind.ICloud, source))) return Missing();
                    rows = Between(start, end)
                        .Where(e => (source == null || e.SourceId == source) && e.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .Select(EventData);
                    break;
                case "task_list":
                    DateOnly? from = args.TryGetProperty("dueFrom", out var lower) ? lower.Deserialize<DateOnly>() : null;
                    DateOnly? until = args.TryGetProperty("dueBefore", out var upper) ? upper.Deserialize<DateOnly>() : null;
                    if (from >= until) return Invalid();
                    if (source != null && !(book.Demo ? source == TaskSource : scope!.Allows(SourceKind.Outlook, source) ||
                        scope.Allows(SourceKind.Reminders, source)))
                        return Missing();
                    rows = Tasks(args, from, until);
                    break;
                default:
                    if (!Writable) throw new ChangeRejected("READ_ONLY");
                    if (!book.Demo && name.StartsWith("task_", StringComparison.Ordinal))
                    {
                        if (paused) throw new ChangeRejected("BUSY");
                        string? target = name == "task_create" ? source :
                            Todos.FirstOrDefault(t => t.IsReminder && t.Id == Text(args, "id"))?.SourceId;
                        if (grants.SingleOrDefault(s => s.Id == target && s.Kind == SourceKind.Reminders) is { } list)
                        {
                            if (Cloud == null || !scope!.CanWrite(list.Id) || name == "task_delete" && !scope.CanDelete(list.Id))
                                throw new ChangeRejected("FORBIDDEN");
                            return Success(Actions!.PreviewCloud(name, list, Cloud.PrepareReminder(list, name, args, scope.Attachments ? files : null)));
                        }
                    }
                    return Success(Actions!.Call(name, args, paused, files));
            }
            var page = Page(name, args, rows);
            return page == null ? ReadTools.Error("INVALID_INPUT", "游标已失效或查询已改变，请从第一页重新查询。") : Success(page);
        }
        catch (OperationCanceledException) { return ReadTools.Error("FORBIDDEN", "请求已取消或本机授权已改变。"); }
        catch (ChangeRejected ex)
        {
            return ReadTools.Error(ex.Code, ex.Code switch
            {
                "CONFLICT" => "目标、版本或预览已改变，请重新读取后核对。",
                "NOT_FOUND" => "在授权范围内未找到该记录、来源或请求。",
                "TARGET_REQUIRED" => "请选择可用的目标清单或日历。",
                "PREVIEW_EXPIRED" => "预览已过期或授权已变更，请重新预览。",
                "IDEMPOTENCY_MISMATCH" => "同一请求号不能用于其他预览。",
                "READ_ONLY" => "当前只允许查询，请在桌面检查授权。",
                "SOURCE_UNAVAILABLE" => "此账户的服务暂不可用，请检查桌面上的连接和同步状态。",
                "FORBIDDEN" => "当前来源、字段或操作未获得本机授权。",
                "BUSY" => "桌面正在忙碌、已暂停或请求过于频繁，请稍后再试。",
                _ => "请检查操作参数或在电脑上重新核对。"
            }, ex.Code == "BUSY");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return Invalid();
        }
    }

    private async Task<T> WithAccess<T>(AccessSource source, Func<CancellationToken, Task<T>> read, CancellationToken token)
    {
        using var authorized = CancellationTokenSource.CreateLinkedTokenSource(token);
        scope!.PermissionsChanged += authorized.Cancel;
        try
        {
            var result = await read(authorized.Token);
            scope.Reconcile();
            if (authorized.IsCancellationRequested || !scope.Allows(source.Kind, source.Id))
                throw new ChangeRejected("FORBIDDEN");
            return result;
        }
        catch (Exception ex) when (ex is not (ChangeRejected or OperationCanceledException))
        { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
        finally { scope.PermissionsChanged -= authorized.Cancel; }
    }

    private async Task<object> DownloadCloud(AccessSource source, JsonElement args, CancellationToken token)
    {
        using var authorized = CancellationTokenSource.CreateLinkedTokenSource(token);
        scope!.PermissionsChanged += authorized.Cancel;
        try
        {
            var result = await files.GetAsync(args, async () =>
            {
                var loaded = await Cloud!.NotesAsync(source, "file_download", args, false, authorized.Token, files);
                return loaded as AttachmentContent ?? throw new ChangeRejected("NOT_FOUND");
            }, authorized.Token);
            scope.Reconcile();
            if (authorized.IsCancellationRequested || !scope.Attachments || !scope.Allows(source.Kind, source.Id))
                throw new ChangeRejected("FORBIDDEN");
            return result;
        }
        finally { scope.PermissionsChanged -= authorized.Cancel; }
    }

    private IEnumerable<object> Sources(string? kind)
    {
        if (!book.Demo)
        {
            foreach (var grant in scope!.Granted)
            {
                var type = grant.Kind switch { SourceKind.ICloud => "calendar", SourceKind.Notes => "noteAccount", _ => "taskList" };
                if (kind == null || kind == type)
                    yield return new { id = grant.Id, name = grant.DisplayName, sourceType = type, isDefault = grant.IsDefault,
                        provider = grant.Kind.ToString().ToLowerInvariant(),
                        capabilities = scope.Capabilities(grant) };
            }
            yield break;
        }
        object Source(string id, string name, string sourceType) =>
            new { id, name, sourceType, provider = "demo", isDefault = Writable && id != DemoWorkspace.Life,
                capabilities = Writable ? new[] { "read", "create", "update", "delete" } : ["read"] };
        if (kind is null or "calendar")
            foreach (var id in new[] { DemoWorkspace.Work, DemoWorkspace.Life })
                yield return Source(id, DemoWorkspace.SourceName(id), "calendar");
        if (kind is null or "taskList") yield return Source(TaskSource, DemoWorkspace.SourceName(TaskSource), "taskList");
    }

    private IEnumerable<Appointment> Between(DateTimeOffset first, DateTimeOffset after) =>
        Events.Where(e => EventSpan.Intersects(e.Start, e.End, first, after)).OrderByDescending(e => e.AllDay).ThenBy(e => e.Start);

    private IEnumerable<object> Tasks(JsonElement args, DateOnly? first, DateOnly? after)
    {
        var state = Text(args, "state") ?? "open";
        var query = Text(args, "query") ?? "";
        var undated = args.TryGetProperty("includeUndated", out var include)
            ? include.GetBoolean() : first == null && after == null;
        var filter = Text(args, "smartList") switch
        {
            "today" => TaskFilter.Today, "scheduled" => TaskFilter.Scheduled,
            "flagged" => TaskFilter.Flagged, "urgent" => TaskFilter.Urgent, _ => TaskFilter.All
        };
        var today = DateOnly.FromDateTime(DateTime.Today);
        bool multiple = args.TryGetProperty("tags", out _);
        if (args.TryGetProperty("anyTag", out _) && !multiple || multiple && args.TryGetProperty("tag", out _))
            throw new ChangeRejected("INVALID_INPUT");
        bool tag = multiple || args.TryGetProperty("tag", out _);
        bool filterReminder = tag || args.TryGetProperty("sectionId", out _) || args.TryGetProperty("parentId", out _);
        if (tag && scope?.ReminderDetails != true) throw new ChangeRejected("FORBIDDEN");
        var matching = Todos.Where(t => !filterReminder || t.IsReminder && Cloud?.MatchesReminder(t, args) == true)
            .Where(t => t.Matches(filter, today)).Where(t => !args.TryGetProperty("sourceId", out var source) || source.ValueEquals(t.SourceId ?? TaskSource))
            .Where(t => state == "all" || t.Completed == (state == "completed"))
            .Where(t => t.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(t => t.DueDate is { } d ? (first == null || d >= first) && (after == null || d < after) : undated);
        if (Text(args, "sort") is not { } sort)
        {
            if (args.TryGetProperty("reverse", out _)) throw new ChangeRejected("INVALID_INPUT");
            if (state == "completed") return TaskOrdering.ByCompletion(matching).Select(TaskData);
            return matching.OrderBy(t => t.DueDate ?? DateOnly.MaxValue).Select(TaskData);
        }
        var order = Enum.Parse<TaskOrder>(sort, true);
        bool reverse = args.TryGetProperty("reverse", out var invert) && invert.GetBoolean();
        if (order == TaskOrder.Manual && (App == null || scope?.App.Desktop != true)) throw new ChangeRejected("FORBIDDEN");
        if (order == TaskOrder.Manual && reverse) throw new ChangeRejected("INVALID_INPUT");
        return TaskOrdering.Sort(matching, order, reverse, order == TaskOrder.Manual ? App!.ManualOrder() : null).Select(TaskData);
    }

    private static bool NotesRequested(JsonElement args) =>
        args.TryGetProperty("includeNotes", out var value) && value.ValueKind == JsonValueKind.True;

    private static bool ValidTitle(string title) => title.Length <= 256 && !string.IsNullOrWhiteSpace(title);

    private static string Title(string title)
    {
        if (ValidTitle(title)) return title;
        if (string.IsNullOrWhiteSpace(title)) return "无标题";
        return title[..(char.IsHighSurrogate(title[254]) ? 254 : 255)] + "…";
    }

    private static string? Detail(string? value, int limit) => value is { Length: > 0 } && value.Length <= limit ? value : null;

    private object TaskData(Todo task) => TaskData(task, false, null);
    private object TaskData(Todo task, bool includeNotes, bool? attachments)
    {
        var data = new Dictionary<string, object?>
        {
            ["kind"] = "task", ["id"] = task.Id, ["version"] = task.IsReminder && task.ReminderVersion != null
                ? task.ReminderVersion : $"v{task.Revision}", ["sourceId"] = task.SourceId ?? TaskSource,
            ["title"] = Title(task.Title), ["completed"] = task.Completed, ["dueDate"] = task.DueDate,
            ["writable"] = task.IsReminder ? Writable && scope?.CanWrite(task.SourceId!) == true &&
                Cloud?.CanAutomate(task) == true : CanModify(task.Id)
        };
        if (task.Completed && task.CompletedAt is { } at) data["completedAt"] = at;
        else if (task.Completed && task.CompletedDate is { } date) data["completedDate"] = date;
        if (task.Flagged is { } flagged) data["flagged"] = flagged;
        if (task.Urgent is { } urgent) data["urgent"] = urgent;
        if (task.Priority is { } priority) data["priority"] = priority.ToString().ToLowerInvariant();
        if (!task.UnresolvedReminder) data["remindAt"] = task.RemindAt;
        if (includeNotes) data["notes"] = Detail(task.Notes, 4096);
        if (task.IsReminder && attachments is { } readFiles) Cloud?.AddReminderDetails(task, data, readFiles);
        return data;
    }

    private static Appointment SelectEvent(Appointment entry, JsonElement args)
    {
        if (Text(args, "scope") != "series") return entry;
        if (entry.SeriesMaster is not { When: { } when } master || master.SourceId != entry.SourceId)
            throw new ChangeRejected("NOT_FOUND");
        return entry with { Title = master.Title, Notes = master.Notes, Location = master.Location,
            AllDay = when.AllDay, Start = when.Start, End = when.End, Zone = when.Zone,
            ReminderMinutes = master.ReminderMinutes, UnresolvedReminder = master.UnresolvedReminder, Options = master.Options };
    }

    private object EventData(Appointment entry) => EventData(entry, false);
    private object EventData(Appointment entry, bool includeNotes, bool includeAttachments = false, bool series = false)
    {
        object when = entry.AllDay
            ? new { startDate = DateOnly.FromDateTime(entry.Start.Date), endDateExclusive = DateOnly.FromDateTime(entry.End.Date) }
            : entry.Start == entry.End ? new { start = entry.Start, timeZone = entry.Zone ?? Zone }
            : new { start = entry.Start, end = entry.End, timeZone = entry.Zone ?? Zone };
        var data = new Dictionary<string, object?>
        {
            ["kind"] = "event", ["id"] = entry.Id, ["version"] = $"v{entry.Revision}", ["sourceId"] = entry.SourceId,
            ["title"] = Title(entry.Title), ["writable"] = CanModify(entry.Id), ["when"] = when
        };
        if (!entry.UnresolvedReminder) data["reminderMinutes"] = entry.ReminderMinutes;
        else if (entry.AllDay && entry.Options is { First: { } first, Second: null }) data["reminderMinutes"] = first;
        if (entry.Options?.First != null || entry.ReminderMinutes.HasValue)
            data["alarms"] = new[] { entry.ReminderMinutes ?? entry.Options?.First, entry.Options?.Second,
                entry.Options?.Third }.OfType<int>().ToArray();
        if (entry.Options?.TravelMinutes is { } minutes) data["travelMinutes"] = minutes;
        if ((book.Demo || scope?.CalendarLinks == true) && Detail(entry.Options?.Url, 2048) is { } url) data["url"] = url;
        if (Detail(entry.Options?.Repeat ?? entry.SeriesMaster?.Options?.Repeat, 2048) is { } rule)
            data["repeat"] = rule;
        if (entry.Recurring || entry.Options?.Repeat != null)
        {
            data["recurring"] = true;
            data["scope"] = series || book.Demo ? "series" : "occurrence";
            data["hasExceptions"] = entry.HasExceptions;
            data["canEditSeries"] = (book.Demo || entry.SeriesMaster != null) && CanModify(entry.Id);
        }
        if (book.Demo || scope?.Locations == true) data["location"] = Detail(entry.Location, 256);
        if (includeNotes) data["notes"] = Detail(entry.Notes, 4096);
        if (includeAttachments)
            data["attachments"] = (entry.Options?.Attachments?.Items ?? []).Select(AutomationFiles.Describe);
        return data;
    }

    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        var time = day.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(time)) throw new FormatException();
        var offset = zone.IsAmbiguousTime(time) ? zone.GetAmbiguousTimeOffsets(time).Max() : zone.GetUtcOffset(time);
        return new DateTimeOffset(time, offset);
    }

    // Opaque, short-lived tokens never carry titles, IDs or filters to the caller.
    private object? Page(string name, JsonElement args, IEnumerable<object> rows)
    {
        int limit = args.TryGetProperty("limit", out var size) ? size.GetInt32() : 30;
        var query = name + JsonSerializer.Serialize(args.EnumerateObject().Where(p => p.Name != "cursor")
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value));
        if (name is "note_list" or "note_folders")
            query += Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows)));
        long now = Environment.TickCount64;
        cursors.RemoveAll(c => c.Expires <= now);
        int offset = 0;
        if (Text(args, "cursor") is { } token)
        {
            var cursor = cursors.Find(c => c.Token == token && c.Query == query);
            if (cursor == null) return null;
            offset = cursor.Offset;
        }
        var items = new List<object>();
        int available = 60 * 1024;
        bool hasMore = false;
        foreach (var item in rows.Skip(offset))
        {
            int bytes = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
            if (items.Count == limit || bytes > available) { hasMore = true; break; }
            available -= bytes;
            items.Add(item);
        }
        string? nextCursor = null;
        if (hasMore)
        {
            if (items.Count == 0) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            int next = offset + items.Count;
            var cursor = cursors.Find(c => c.Query == query && c.Offset == next);
            if (cursor == null)
            {
                cursor = new(Guid.NewGuid().ToString("N"), query, next, now + 300_000);
                if (cursors.Count >= 128) cursors.RemoveAt(0);
                cursors.Add(cursor);
            }
            nextCursor = cursor.Token;
        }
        return new { kind = "page", items, nextCursor };
    }

    private static string Invalid() => ReadTools.Error("INVALID_INPUT", "请检查工具名、字段和日期范围。");
    private static string Missing() => ReadTools.Error("NOT_FOUND", "在可读范围内未找到该条目或来源。");
}
