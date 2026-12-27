using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private readonly NotesStore notes;
    private NotesWindow? notesWindow;
    private RemindersWindow? remindersWindow;
    private CalendarWindow? calendarWindow;
    private readonly HashSet<Window> hiddenWindows = [];

    private void ToggleDemoTask(Todo task)
    {
        try { if (!state.Privacy) workspace?.Toggle(task, DateTimeOffset.UtcNow); }
        catch (Exception e) when (IsStorageError(e) || e is ChangeRejected)
        {
            panel.RefreshView();
            remindersWindow?.RefreshData();
            MessageBox.Show("这条待办已变化或无法保存，请重新打开核对。", "WindowsCalendar");
        }
    }

    private static void Present(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void Launch(FullApp app)
    {
        if (exiting) return;
        if (state.Privacy || !book.Demo && state.Paused && app != FullApp.Notes)
        {
            OpenSettings();
            return;
        }
        // Reopening a shortcut must not switch away from a search, list or draft.
        if (app == FullApp.Reminders && remindersWindow != null) Present(remindersWindow);
        else OpenFullApp(app, null);
    }

    private void OpenFullApp(FullApp app, DateTime? day)
    {
        if (state.Privacy || exiting || !book.Demo && state.Paused && app != FullApp.Notes) return;
        switch (app)
        {
            case FullApp.Calendar:
                RefreshCalendarDay();
                if (calendarWindow == null)
                {
                    var calendar = new CalendarWindow(book, state, accounts, FromDesktop, OpenSettings, day)
                    {
                        ManageCloud = OpenICloud, ManageFeeds = OpenSubscriptions,
                        ManageReminders = OpenReminderAccounts, Subscriptions = subscriptions
                    };
                    AppLauncher.For(app).Attach(calendar, book.Demo);
                    calendar.Closed += (_, _) => { hiddenWindows.Remove(calendar); calendarWindow = null; };
                    calendarWindow = calendar;
                }
                else if (day.HasValue) calendarWindow.GoTo(day.Value);
                Present(calendarWindow);
                break;
            case FullApp.Reminders:
                if (!panel.Tasks.CloseInline()) return;
                if (remindersWindow == null)
                {
                    var reminders = new RemindersWindow(book, state, accounts,
                        new SavedConnections(PanelState.DirectoryFor(book.Demo)), OpenSettings);
                    AppLauncher.For(app).Attach(reminders, book.Demo);
                    BindTaskEditing(reminders.Card);
                    reminders.Card.Edit += FromDesktop;
                    reminders.Card.ToggleTask += ToggleDemoTask;
                    reminders.Card.ConnectRequested += OpenOutlook;
                    reminders.Card.ConnectRemindersRequested += OpenReminderAccounts;
                    reminders.Card.SortChanged += () => { panel.Tasks.ReloadOrder(); panel.Tasks.Render(); Save(); };
                    reminders.Closed += (_, _) => { hiddenWindows.Remove(reminders); remindersWindow = null; };
                    remindersWindow = reminders;
                }
                remindersWindow.GoTo(panel.Tasks.CurrentList, panel.Tasks.SmartList);
                Present(remindersWindow);
                break;
            case FullApp.Notes:
                OpenNote(null, false);
                break;
        }
    }

    private void OpenNote(string? id, bool create)
    {
        if (state.Privacy || exiting) return;
        if (notesWindow == null)
        {
            var window = new NotesWindow(notes, notes.Archive) { CloudUndo = WaitForUndo };
            AppLauncher.For(FullApp.Notes).Attach(window, book.Demo);
            window.SetCloud(!state.Paused ? accounts?.Reminders : null, OpenReminderAccounts);
            MacFrame.Theme(window, Palette.ResolveDark(state.Theme));
            window.Closed += (_, _) => { hiddenWindows.Remove(window); notesWindow = null; };
            notesWindow = window;
        }
        Present(notesWindow);
        if (id != null || create)
        {
            if (book.Demo) notesWindow.OpenNote(id, create);
            else _ = notesWindow.DefaultAccountAsync(id, create);
        }
    }

    private void RefreshFullApps()
    {
        void Sync(Window window, bool hidden, Action refresh)
        {
            if (hidden)
            {
                if (window.IsVisible)
                {
                    hiddenWindows.Add(window);
                    window.Hide();
                }
                return;
            }
            MacFrame.Theme(window, Palette.ResolveDark(state.Theme));
            refresh();
            if (hiddenWindows.Remove(window)) window.Show();
        }
        bool blocked = state.Privacy || !book.Demo && state.Paused;
        if (calendarWindow != null) Sync(calendarWindow, blocked, calendarWindow.RefreshData);
        if (remindersWindow != null)
        {
            if (blocked) remindersWindow.RefreshData();
            Sync(remindersWindow, blocked, remindersWindow.RefreshData);
        }
        if (blocked) notes.Archive?.ForgetMemory();
        if (notesWindow != null)
        {
            notesWindow.SetCloud(blocked ? null : accounts?.Reminders, OpenReminderAccounts);
            if (state.Privacy && !notesWindow.CloudActive) notesWindow.Flush();
            Sync(notesWindow, state.Privacy, () => { });
        }
    }
}
