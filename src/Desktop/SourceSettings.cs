using System.Text.Json;
using System.Threading.Tasks;
using WindowsCalendar.ICloud;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// A fresh handle is resolved on the dispatcher at preview, approval and application.
// It is always restricted to an already tracked, explicitly authorized source.
internal sealed record SourceSettings(bool Visible, bool Refresh, bool IsDefault, bool CanSetDefault,
    string? DefaultKey, Action<bool?, bool?, bool?> Change);

internal sealed partial class DesktopAutomation
{
    internal Func<AccessSource, SourceSettings>? Preferences { get; init; }
    internal Func<bool>? SelectingReminders { get; init; }

    private object SourceOptions(string name, JsonElement args, AccountScope scope)
    {
        string id = Text(args, "sourceId")!;
        var expected = Text(args, "ifVersion");
        (AccessSource, SourceSettings, string) Resolve()
        {
            var source = scope.Granted.SingleOrDefault(s => s.Id == id && s.Kind != SourceKind.Notes)
                ?? throw new ChangeRejected("FORBIDDEN");
            var settings = Preferences!(source);
            var version = Version(new { source.Id, source.Name, source.DisplayName, source.Kind,
                settings.Visible, settings.Refresh, settings.IsDefault, settings.CanSetDefault, settings.DefaultKey });
            if (expected != null && version != expected) throw new ChangeRejected("CONFLICT");
            return (source, settings, version);
        }
        var (source, options, version) = Resolve();
        bool reminders = source.Kind == SourceKind.Reminders;
        bool canShow = reminders || source.Kind == SourceKind.ICloud;
        if (name == "source_preferences")
            return new
            {
                kind = "sourcePreferences", sourceId = id, version, provider = Key(source.Kind),
                visible = options.Visible, isDefault = options.IsDefault, autoRefresh = options.Refresh,
                refreshScope = reminders ? "account" : "session",
                canSetDefault = options.CanSetDefault, canSetVisible = canShow
            };
        var patch = args.GetProperty("patch");
        bool? Get(string key) => patch.TryGetProperty(key, out var value) ? value.GetBoolean() : null;
        var show = Get("visible");
        var refresh = Get("autoRefresh");
        var standard = Get("isDefault");
        if (show != null && !canShow || standard != null && !options.CanSetDefault)
            throw new ChangeRejected("READ_ONLY");
        if (standard == false && !options.IsDefault) throw new ChangeRejected("TARGET_REQUIRED");
        if (source.Kind == SourceKind.ICloud && show != null && (refresh != null || standard != null))
            throw new ChangeRejected("INVALID_INPUT"); // Calendar visibility has its own settings file.
        if (show == null && refresh == null && standard == null) throw new ChangeRejected("INVALID_INPUT");
        var summary = new List<string> { source.DisplayName };
        if (show != null) summary.Add(show.Value ? "在本机显示" : "在本机隐藏");
        if (standard != null) summary.Add(standard.Value ? "设为默认新增目标，替换原选择" : "取消当前默认新增目标");
        if (refresh != null) summary.Add((refresh.Value ? "开启" : "关闭") +
            (reminders ? "这个提醒事项账户的自动刷新" : "这类来源在本次会话中的自动刷新"));
        void CheckTarget()
        {
            if (snapshot().Busy || reminders && SelectingReminders?.Invoke() == true) throw new ChangeRejected("BUSY");
            _ = Resolve();
        }
        CheckTarget();
        return new AppMutation("修改来源偏好", string.Join("\n", summary),
            patch.EnumerateObject().Select(p => p.Name).ToArray(), CheckTarget, ct =>
            {
                ct.ThrowIfCancellationRequested();
                var (_, current, _) = Resolve();
                current.Change(show, refresh, standard);
                var final = Preferences!(source);
                if (show != null && show != final.Visible || refresh != null && refresh != final.Refresh ||
                    standard != null && standard != final.IsDefault) throw new ChangeRejected("NEEDS_REVIEW");
                return Task.FromResult<CloudConfirmation?>(null);
            }, Manual: true);
    }
}

internal sealed partial class AccountWorkspace
{
    internal SourceSettings Preferences(AccessSource source, AccountConnections? connections,
        CalendarVisibility display, Action refreshView)
    {
        if (source.Kind == SourceKind.Reminders && Reminders != null) return Reminders.Preferences(source.Id);
        if (source.Kind == SourceKind.ICloud && connections?.Cloud is { Applied: { } cloud } picker &&
            selection == cloud.Books && selection.Visible.SingleOrDefault(c =>
                visible.TryGetValue(c.Id, out var bound) && bound.Id == source.Id) is { } calendar)
        {
            bool shown = display.Visible(source.Id);
            return new(shown, picker.Watch.IsChecked == true, selection.ConfirmedDefault?.Id == calendar.Id,
                calendar.CanWrite && !calendar.HasDuplicateName, selection.ConfirmedDefault?.Id, (show, refresh, standard) =>
                {
                    if (show.HasValue)
                    {
                        display.Show([source.Id], show.Value);
                        if (display.Warning != null) throw new ChangeRejected("NEEDS_REVIEW");
                        refreshView();
                        return;
                    }
                    selection = picker.Configure(cloud.Books, calendar, refresh, standard);
                    if (standard != null) Permissions.Restore();
                    refreshView();
                });
        }
        if (source.Kind == SourceKind.Outlook && connections?.Outlook is { Applied: { } active } outlook &&
            taskSources.Values.SingleOrDefault(t => t.Id == source.Id) is { } folder &&
            active.Lists.Folders.Any(f => f.Identity == folder.Identity))
        {
            return new(true, outlook.Watch.IsChecked == true, TaskSource == folder, true, active.Lists.DefaultIdentity,
                (_, refresh, standard) =>
                {
                    outlook.Configure(active.Lists, folder.Identity, refresh, standard);
                    if (standard.HasValue)
                    {
                        TaskSource = standard.Value ? folder : null;
                        Permissions.Restore();
                    }
                    refreshView();
                });
        }
        throw new ChangeRejected("SOURCE_UNAVAILABLE");
    }
}

internal sealed partial class ReminderManager
{
    internal SourceSettings Preferences(string id)
    {
        if (!Active || !automationLists.TryGetValue(id, out var item) || !item.Owner.Live ||
            item.Owner.Saved is not { } saved) throw new ChangeRejected("SOURCE_UNAVAILABLE");
        var owner = item.Owner;
        return new(owner.Visible(id), saved.Refresh, false, false, null, (show, refresh, _) =>
        {
            if (!Active || owner.Busy || owner.Writing || owner.Saved != saved) throw new ChangeRejected("BUSY");
            var ids = saved.Visible.ToList();
            if (show == true && !ids.Contains(id)) ids.Add(id);
            if (show == false) ids.Remove(id);
            try { Select(owner, ids.ToArray(), refresh ?? saved.Refresh); }
            catch (ReminderException) { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
        });
    }
}

internal partial class ICloudWindow
{
    internal CalendarSelection Configure(CalendarSelection current, CloudCalendar target, bool? refresh, bool? standard)
    {
        if (editing || !Proceed.IsEnabled || rebuilding || DefaultBook.IsDropDownOpen ||
            Applied?.Books != current || !current.Visible.Contains(target)) throw new ChangeRejected("BUSY");
        if (standard.HasValue)
        {
            CalendarSelection next;
            try { next = new CalendarSelection(current.Visible, standard.Value ? target : null).Rebind(catalog); }
            catch (CalDavException) { throw new ChangeRejected("CONFLICT"); }
            PersistSelection(next, strict: true);
            ShowCalendars(catalog, next);
            boundDefault = next.ConfirmedDefault;
            tracked = next;
        }
        if (refresh != null) Watch.IsChecked = refresh;
        return tracked!;
    }
}

internal partial class OutlookWindow
{
    internal void Configure(OutlookSelection current, string target, bool? refresh, bool? standard)
    {
        if (closed || busy || editing || NewList.IsDropDownOpen || Applied?.Lists != current || selection != current ||
            !current.Folders.Any(f => f.Identity == target)) throw new ChangeRejected("BUSY");
        if (standard.HasValue)
        {
            var next = current with { DefaultIdentity = standard.Value ? target : null };
            SaveSelection(next.Remember(true), strict: true);
            SetSelection(next);
            verified = next;
        }
        if (refresh != null) Watch.IsChecked = refresh;
    }
}
