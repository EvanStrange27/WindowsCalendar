using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private static string DesktopDirectory => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    private DesktopView DesktopSnapshot()
    {
        var windows = new List<string>();
        void Track(Window? window, string target)
        {
            if (window?.IsVisible == true) windows.Add(target);
        }
        Track(panel, "widget");
        Track(calendarWindow, "calendar");
        Track(remindersWindow, "reminders");
        Track(notesWindow, "notes");
        Track(settings, "settings");
        Track(activityWindow, "activity");
        Track(confirmation, "approvals");
        Track(accessWindow, "permissions");
        Track(connections?.Cloud, "icloud");
        Track(connections?.Outlook, "outlook");
        Track(reminderAccounts, "reminderAccounts");
        Track(subscriptionWindow, "subscriptions");
        var links = AppLauncher.Existing(DesktopDirectory, Environment.ProcessPath!);
        return new(panel.IsVisible, tray.Ready, panel.OnDesktop, StartupShortcut.ForCurrentUser()?.Apply(),
            PanelState.Bounds(panel)?.TopLeft, windows.ToArray(),
            links.Select(l => l.App.ToString().ToLowerInvariant()).ToArray(), deletions.Latest,
            exiting || finishing || panel.Dragging || panel.Tasks.IsReordering || remindersWindow?.Card.IsReordering == true);
    }

    private void ScheduleWindow(WindowRequest view)
    {
        if (!AccountActive() || accounts == null) throw new ChangeRejected("FORBIDDEN");
        bool Live() => AccountActive() && view.Authorized(accounts.Access);
        string? source = view.SourceId;
        if (view.Target == "calendar" && source?.StartsWith("feed_", StringComparison.Ordinal) == true)
            source = subscriptions!.CalendarSource(source);
        var entry = view.Target == "calendar" && view.Id != null
            ? book.Events.SingleOrDefault(e => e.Id == view.Id && e.SourceId == source) ?? throw new ChangeRejected("NOT_FOUND")
            : null;
        var task = view.Target is "reminders" or "widget" && view.Id != null
            ? book.Tasks.SingleOrDefault(t => t.Id == view.Id && t.SourceId == source) ?? throw new ChangeRejected("NOT_FOUND")
            : null;
        if (view.Target is "reminders" or "widget" && source != null && !book.TaskLists.ContainsKey(source))
            throw new ChangeRejected("TARGET_REQUIRED");
        // Never hold the single pipe across a window activation or a native dialog.
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await Navigate(); }
            catch (Exception ex) when (IsStorageError(ex) || ex is InvalidOperationException or ChangeRejected)
            {
                // Navigation is a request, never re-open an expired view after a source is closed.
            }
        }));

        async Task Navigate()
        {
            if (!Live()) return;
            string target = view.Target;
            switch (target)
            {
                case "calendar":
                    if (entry != null && !book.Events.Contains(entry)) return;
                    DateTime? day = entry == null ? view.Date?.ToDateTime(TimeOnly.MinValue) :
                        entry.AllDay ? entry.Start.Date : entry.Start.LocalDateTime;
                    OpenFullApp(FullApp.Calendar, day);
                    if (calendarWindow != null)
                    {
                        if (view.Period != null)
                            calendarWindow.ChangePeriod(Enum.Parse<CalendarWindow.Period>(view.Period, true), calendarWindow.SelectedDay);
                        if (view.Query != null) calendarWindow.Search.Text = view.Query;
                        if (entry != null) FromDesktop(new(Id: entry.Id, Revision: entry.Revision));
                    }
                    break;
                case "reminders" or "widget":
                    if (task != null && !book.Tasks.Contains(task)) return;
                    if (target == "widget")
                    {
                        if (!panel.IsVisible) { ShowPanel(); Save(); }
                    }
                    else Launch(FullApp.Reminders);
                    var card = target == "widget" ? panel.Tasks : remindersWindow?.Card;
                    if (view.HasTaskOptions && card?.ApplyView(view) != true) return;
                    if (task?.IsReminder == true)
                    {
                        if (accounts.Reminders?.Item(task.Id) is { } item) accounts.ReminderUI?.Open(item);
                    }
                    else if (task != null) FromDesktop(new(Id: task.Id, Revision: task.Revision));
                    break;
                case "notes":
                    Launch(FullApp.Notes);
                    if (view.HasNoteOptions && notesWindow != null) await notesWindow.NavigateCloudAsync(view, Live);
                    break;
                case "permissions": OpenAccess(); break;
                case "activity": OpenActivity(); break;
                case "approvals": ShowApproval(true); break;
                case "icloud": OpenICloud(); break;
                case "outlook": OpenOutlook(); break;
                case "reminderAccounts": OpenReminderAccounts(); break;
                case "subscriptions": OpenSubscriptions(); break;
                default:
                    OpenSettings();
                    settings!.OpenPage(target);
                    break;
            }
        }
    }

    private void ApplyPreferences(bool? visible, Point? position, bool? startup)
    {
        if (startup.HasValue && StartupShortcut.ForCurrentUser()?.Apply(startup) != startup)
            throw new ChangeRejected("NEEDS_REVIEW");
        if (position is { } at)
        {
            var screens = PanelState.Screens();
            if (screens.Length == 0) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            double dpi = VisualTreeHelper.GetDpi(panel).DpiScaleX;
            var size = panel.LogicalSize;
            var pixels = new Rect(at.X, at.Y, size.Width * state.Scale * dpi, size.Height * state.Scale * dpi);
            state.Anchor = PanelAnchor.Capture(screens, pixels, dpi);
        }
        WidgetFonts.Apply(state.Fonts);
        settings?.SyncFontChoices();
        if (startup.HasValue && settings != null) settings.StartOnLogin.IsChecked = startup;
        calendarWindow?.ApplyPreferences();
        state.Position(panel);
        if (visible == true && !panel.IsVisible) ShowPanel();
        if (visible == false && panel.IsVisible) HidePanel();
        if (!RefreshView()) throw new ChangeRejected("NEEDS_REVIEW");
    }

    private async Task RunDesktopAsync(string action, CancellationToken token)
    {
        if (!AccountActive() || accounts?.Access.App.Desktop != true) throw new ChangeRejected("FORBIDDEN");
        token.ThrowIfCancellationRequested();
        switch (action)
        {
            case "syncAll":
                if (syncingAll) throw new ChangeRejected("BUSY");
                await SyncAllAsync();
                break;
            case "shortcuts":
                var report = AppLauncher.Install(DesktopDirectory, Environment.ProcessPath!, PanelState.DirectoryFor(false));
                if (report.Paths.Length != 3) throw new ChangeRejected("NEEDS_REVIEW");
                break;
            case "revealShortcuts":
                var links = AppLauncher.Existing(DesktopDirectory, Environment.ProcessPath!);
                if (!AppLauncher.Reveal(links.Select(l => l.Path).ToArray())) throw new ChangeRejected("NOT_FOUND");
                break;
            case "resetLayout": Reset(); break;
            case "undoDelete": deletions.Undo(); break;
            case "pause" or "privacy" or "restart" or "quit":
                // Persist the decision before closing the pipe or revoking the grant.
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!AccountActive() || accounts?.Access.App.Desktop != true) return;
                    if (action == "pause") { state.Paused = true; Refresh(); }
                    else if (action == "privacy") TogglePrivacy();
                    else Finish(action == "restart");
                });
                break;
            default: throw new ChangeRejected("INVALID_INPUT");
        }
    }
}
