using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed record DesktopView(bool Visible, bool TrayReady, bool OnDesktop, bool? Startup,
    Point? Position, string[] Windows, string[] Shortcuts, object? Undo, bool Busy = false);

// Commands use the live panel and account dispatcher. Only the WPF-specific window and
// shell operations are injected, so the isolated pipe tests exercise the same validation.
internal sealed partial class DesktopAutomation(PanelState state, Func<DesktopView> snapshot,
    Action<WindowRequest> open, Action<bool?, Point?, bool?> apply,
    Func<string, CancellationToken, Task> run) : IAppAutomation
{
    private static string? Text(JsonElement input, string key) =>
        input.TryGetProperty(key, out var v) ? v.GetString() : null;
    private static string Key<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
    private static string Version(object settings) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings)));
    private static object? Position(Point? point) => point is { } pos ? new { left = pos.X, top = pos.Y } : null;
    private static string[] Calendars(AccountScope scope) => scope.Granted
        .Where(g => g.Kind == SourceKind.ICloud).Select(g => g.Id).Order(StringComparer.Ordinal).ToArray();
    private string[] Visible(AccountScope scope) => Calendars(scope).Where(state.CalendarDisplay.Visible).ToArray();

    private string Current(AccountScope scope, DesktopView view) => Version(new
    {
        state.Layout, state.Theme, state.Opacity, state.Scale, state.TaskSort, state.TaskSize,
        state.ReverseTaskSort, state.Locked, state.ClickThrough, state.Compatibility, state.Fonts,
        state.CalendarPeriod, state.CalendarSidebarWidth, state.CalendarSidebarHidden, state.CalendarMiniHidden,
        state.CalendarDisplay.MondayFirst, state.CalendarDisplay.CompletedReminders,
        scheduled = state.CalendarDisplay.Visible(CalendarVisibility.Scheduled),
        calendars = Calendars(scope), visible = Visible(scope), view.Visible, view.Startup, position = Position(view.Position)
    });

    private object Settings(AccountScope scope)
    {
        var v = snapshot();
        var fonts = state.Fonts ?? new();
        return new
        {
            kind = "appSettings", version = Current(scope, v), theme = Key(state.Theme), layout = state.Layout,
            scalePercent = Math.Round(state.Scale * 100, 4), opacityPercent = Math.Round(state.Opacity * 100, 4),
            visible = v.Visible, locked = state.Locked, clickThrough = state.ClickThrough, compatibility = state.Compatibility,
            taskSize = Key(state.TaskSize), taskSort = Key(state.TaskSort), reverseSort = state.ReverseTaskSort,
            period = Key(state.CalendarPeriod), sidebarWidth = state.CalendarSidebarWidth,
            sidebarHidden = state.CalendarSidebarHidden, miniHidden = state.CalendarMiniHidden,
            mondayFirst = state.CalendarDisplay.MondayFirst,
            scheduledReminders = state.CalendarDisplay.Visible(CalendarVisibility.Scheduled),
            completedReminders = state.CalendarDisplay.CompletedReminders,
            fonts = new { chinese = fonts.Chinese, latin = fonts.Latin, display = fonts.Display, numerals = fonts.Numerals },
            startOnLogin = v.Startup, position = Position(v.Position), trayReady = v.TrayReady, desktopLayer = v.OnDesktop,
            automatic = scope.App.Automatic, visibleSources = Visible(scope), openWindows = v.Windows,
            hasUndo = v.Undo != null, shortcuts = v.Shortcuts
        };
    }

    private static object Fonts(JsonElement args)
    {
        var term = Text(args, "query") ?? "";
        int offset = args.TryGetProperty("offset", out var skip) ? skip.GetInt32() : 0;
        int limit = args.TryGetProperty("limit", out var size) ? size.GetInt32() : 40;
        var page = WidgetFonts.Available.Choices.Where(f => f.Key.Length <= 256 && f.Label.Length <= 256 &&
            (f.Label.Contains(term, StringComparison.OrdinalIgnoreCase) || f.Key.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.Key, StringComparer.Ordinal).Skip(offset).Take(limit + 1).ToArray();
        return new { kind = "appFonts", items = page.Take(limit).Select(f => new { key = f.Key, label = f.Label }),
            nextOffset = page.Length > limit ? (int?)(offset + limit) : null };
    }

    internal SubscriptionManager? Feeds { get; init; }

    public EventFile SubscriptionFile(JsonElement args) => Feeds?.SubscriptionFile(args)
        ?? throw new ChangeRejected("FORBIDDEN");

    public bool Supports(string name) => AppAccess.Area(name) switch
    {
        "desktop" when name is "recovery_list" or "recovery_open" or "recovery_discard" => Recovery != null,
        "desktop" when name is "source_preferences" or "source_configure" => Preferences != null,
        "desktop" => name is not ("task_order" or "task_reorder") || OrderStore != null && TaskSnapshot != null,
        "subscriptions" => Feeds != null,
        _ => false
    };

    public object Prepare(string name, JsonElement args, AccountScope scope)
    {
        if (!scope.App.Supports(name)) throw new ChangeRejected("FORBIDDEN");
        if (AppAccess.Area(name) == "subscriptions" && Feeds != null)
            return Feeds.PrepareAutomation(name, args, scope, state.CalendarDisplay);
        switch (name)
        {
            case "recovery_list" or "recovery_open" or "recovery_discard": return RecoveryAction(name, args, scope);
            case "source_preferences" or "source_configure": return SourceOptions(name, args, scope);
            case "task_order" or "task_reorder": return Order(name, args, scope);
            case "app_settings": return Settings(scope);
            case "app_fonts": return Fonts(args);
            case "app_open":
                var view = WindowRequest.Parse(args, scope);
                var target = view.Target;
                open(view);
                return new { kind = "appOpen", target, state = view.NoteLink != null || target is "installUpdate" or "permissions" or "assistants" or
                    "approvals" or "icloud" or "outlook" or "reminderAccounts" ? "interactionRequired" : "requested" };
            case "app_command": return Command(Text(args, "action")!);
            case "app_configure": return Configure(scope, Text(args, "ifVersion")!, args.GetProperty("patch"));
            case "calendar_display": return Display(scope, args);
            default: throw new ChangeRejected("INVALID_INPUT");
        }
    }

    private void Check(AccountScope scope, string version)
    {
        var view = snapshot();
        if (view.Busy) throw new ChangeRejected("BUSY");
        if (version != Current(scope, view)) throw new ChangeRejected("CONFLICT");
    }

    private AppMutation Display(AccountScope scope, JsonElement args)
    {
        string[] ids = args.GetProperty("sourceIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        string version = Text(args, "ifVersion")!;
        bool visible = args.GetProperty("visible").GetBoolean();
        if (ids.Distinct().Count() != ids.Length) throw new ChangeRejected("INVALID_INPUT");
        void Verify()
        {
            if (ids.Except(Calendars(scope)).Any()) throw new ChangeRejected("FORBIDDEN");
            Check(scope, version);
        }
        Verify();
        var labels = ids.Select(id => scope.Granted.Single(g => g.Id == id).DisplayName);
        return new($"{(visible ? "显示" : "隐藏")} {ids.Length} 个日历", string.Join("\n", labels), ["visible"], Verify, ct =>
        {
            ct.ThrowIfCancellationRequested();
            state.CalendarDisplay.Show(ids, visible);
            if (state.CalendarDisplay.Warning != null) throw new ChangeRejected("NEEDS_REVIEW");
            apply(null, null, null);
            return Task.FromResult<CloudConfirmation?>(null);
        });
    }

    private AppMutation Command(string action)
    {
        var title = action switch
        {
            "syncAll" => "全局同步", "shortcuts" => "创建或修复三个桌面快捷方式", "revealShortcuts" => "在文件夹中显示桌面快捷方式",
            "resetLayout" => "重置布局和位置", "pause" => "暂停读取和共享", "privacy" => "开启隐私模式",
            "restart" => "重启应用", "quit" => "退出应用", "undoDelete" => "撤销最近一次桌面删除",
            _ => throw new ChangeRejected("INVALID_INPUT")
        };
        var details = action switch
        {
            "syncAll" => "与托盘的全局同步相同，会刷新所有连接和订阅，继续提交本机队列中的修改。",
            "resetLayout" => "恢复默认布局、大小、不透明度、位置和交互方式，显示面板。",
            "privacy" or "pause" => "自动化访问也会暂停。恢复时需要在本机进行操作。",
            "restart" or "quit" => "将检查编辑窗口和待写入内容。请先处理未完成的编辑。",
            "shortcuts" => "为日历、提醒事项和备忘录创建入口，保留同名的其他文件。",
            _ => title
        };
        var initial = snapshot();
        void Validate()
        {
            var view = snapshot();
            if (view.Busy) throw new ChangeRejected("BUSY");
            if (action == "undoDelete" && (initial.Undo == null || !ReferenceEquals(initial.Undo, view.Undo)))
                throw new ChangeRejected("CONFLICT");
            if (action == "revealShortcuts" && view.Shortcuts.Length == 0) throw new ChangeRejected("NOT_FOUND");
        }
        return new(title, details, [action], Validate, async ct =>
        {
            ct.ThrowIfCancellationRequested();
            await run(action, ct);
            return null;
        }, Manual: action is not ("shortcuts" or "revealShortcuts" or "resetLayout"),
            Requested: action is "syncAll" or "restart" or "quit" or "pause" or "privacy" or "revealShortcuts");
    }
}
