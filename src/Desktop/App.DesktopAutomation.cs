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
            exiting || finishing || panel.Dragging);
    }

    private void ScheduleWindow(string target, DateTime? day)
    {
        // Never hold the single pipe across a window activation or a native dialog.
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!AccountActive() || accounts?.Access.App.Desktop != true) return;
            switch (target)
            {
                case "calendar": OpenFullApp(FullApp.Calendar, day); break;
                case "reminders": Launch(FullApp.Reminders); break;
                case "notes": Launch(FullApp.Notes); break;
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
        });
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
