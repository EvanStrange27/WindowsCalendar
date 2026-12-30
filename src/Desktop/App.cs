global using System;
global using System.Linq;
global using System.Windows;
global using WindowsCalendar.Core;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace WindowsCalendar.Desktop;

internal sealed partial class App : Application
{
    private readonly CancellationTokenSource stopping = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly CalendarBook book;
    private readonly ReadService service;
    private readonly UpdateCheck updates = new();
    private readonly PanelState state;
    private readonly Tray tray;
    private readonly PanelWindow panel;
    private readonly DemoWorkspace? workspace;
    private readonly WorkspaceStore? store;
    private readonly AccountWorkspace? accounts;
    private AgendaWindow? agenda;
    private AgendaWindow? accountEditor;
    private SettingsWindow? settings;
    private AccessWindow? accessWindow;
    private OutlookTaskReader? outlook;
    private readonly AccountConnections? connections;
    private readonly SubscriptionManager? subscriptions;
    private SubscriptionsWindow? subscriptionWindow;
    private ReminderAccountsWindow? reminderAccounts;
    private bool exiting;
    private bool restarting;

    // Loading WPF controls in Main's JIT prologue can lock the process into system DPI
    // before SetHighDpiMode runs. Keep the offline resource probe out of that path.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int CheckInstallation()
    {
        // Exercise the installed runtime and WPF resources without opening user data or any provider.
        using var check = new UpdateCheck();
        var test = new SettingsWindow(new(), new CalendarBook(true, DateOnly.FromDateTime(DateTime.Today)), false,
            () => { }, () => { }, () => { }, () => { }, () => { }, check, default);
        test.Close();
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        if (args.FirstOrDefault() == "--apply-update") return UpdateHelper.Run(args);
        if (args is ["--check-installation"]) return CheckInstallation();
        bool demo = args.Contains("--demo");
        using var gate = new Mutex(false, DesktopPipe.Name(demo),
            new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true });
        bool acquired;
        try { acquired = gate.WaitOne(args.Contains("--restart") || args.Contains(DesktopStartup.ViaExplorer) ? 5000 : 0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            using var timeout = new CancellationTokenSource(4000);
            try
            {
                var command = args.Contains("--settings") ? "settings" : AppLauncher.Parse(args)?.Argument ?? "show";
                return DesktopPipe.CallAsync(demo, command, timeout.Token, AppLauncher.ForwardActivation)
                    .GetAwaiter().GetResult() == "ok" ? 0 : 1;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
            {
                MessageBox.Show("当前会话已有实例，暂时无法连接。请从通知区域恢复。", "WindowsCalendar");
                return 1;
            }
        }

        try
        {
            // Only the first account instance touches storage. An existing writer
            // always receives the request through the pipe, even across launchers.
            if (!demo && DesktopStartup.IsRedirected(PanelState.DirectoryFor(false)))
            {
                if (DesktopStartup.Relaunch(args)) return 0;
                MessageBox.Show("当前环境把应用数据重定向到了独立目录。请从 Windows 桌面或文件资源管理器打开 WindowsCalendar，原配置已保留。", "WindowsCalendar");
                return 1;
            }
            var book = new CalendarBook(demo, DateOnly.FromDateTime(DateTime.Today));
            var state = PanelState.Load(book);
            using var store = demo ? new WorkspaceStore(Path.Combine(PanelState.DirectoryFor(true), "workspace.sqlite")) : null;
            var app = new App(book, state, args, store);
            return app.Run();
        }
        catch (Exception e) when (IsStorageError(e))
        {
            MessageBox.Show("无法打开本机数据或配置。已保留原文件，请检查账户、目录权限和磁盘空间。", "WindowsCalendar");
            return 1;
        }
        finally { gate.ReleaseMutex(); }
    }

    internal static bool IsStorageError(Exception e) => e is IOException or UnauthorizedAccessException
        or JsonException or CryptographicException or SqliteException or InvalidDataException or RevisionConflict;

    private App(CalendarBook book, PanelState state, string[] args, WorkspaceStore? store)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        this.book = book;
        this.store = store;
        if (store != null) workspace = new DemoWorkspace(book, store);
        else
        {
            var directory = PanelState.DirectoryFor(false);
            var saved = new SavedConnections(directory);
            accounts = new AccountWorkspace(book, () =>
                new WorkspaceStore(Path.Combine(directory, "workspace.sqlite")), saved);
            desktopDelivery = new(UseDesktop, desktopChanges, () => interaction.Token, WaitForUndo, syncWarnings, accounts.Backup);
            connections = new AccountConnections(saved, CreateICloud, CreateOutlook, UpdateConnectionHint) { Warnings = syncWarnings };
            subscriptions = new SubscriptionManager(saved, book) { Warnings = syncWarnings, Undo = WaitForUndo };
            subscriptions.Changed += RefreshAccount;
            accounts.Reminders!.Changed += RefreshAccount;
            accounts.ReminderUI = new ReminderActions(accounts.Reminders, desktopChanges, () => interaction.Token,
                WaitForUndo, RefreshAccount, () => Widgets.Palette.ResolveDark(state.Theme));
        }
        accounts?.EnableRefresh(UseAccount);
        service = accounts?.CreateService(UseAccount) ?? new ReadService(book);
        if (accounts != null) accounts.Access.PermissionsChanged += service.ResetTransfers;
        this.state = state;
        Widgets.WidgetFonts.Apply(state.Fonts);
        AppMenu.IncludeSystemMenus();
        tray = new Tray(book.Demo);
        notes = book.Demo ? new NotesStore(PanelState.DirectoryFor(true)) :
            new NotesStore(new NotesArchive(PanelState.DirectoryFor(false)));
        if (book.Demo) service.DemoNotes = new DemoNotesAutomation(notes, () => notesWindow?.LocalBusy == true).Prepare;
        syncWarnings.Show = tray.SyncWarning;
        if (accounts?.Reminders is { } manager && notes.Archive != null)
        {
            manager.Warnings = syncWarnings;
            manager.Notes = new NotesSync(manager, notes.Archive, syncWarnings) { Undo = WaitForUndo };
            manager.NoteConfirmed += (account, owner) =>
            {
                if (account.Saved?.Account == owner) _ = manager.Notes.RefreshAsync(account, manual: true);
            };
        }
        panel = new PanelWindow(book, state, OpenSettings, tray.Ready, accounts,
            new SavedConnections(PanelState.DirectoryFor(book.Demo)), notes);
        panel.FullRequested += OpenFullApp;
        panel.TodayRequested += () =>
        {
            if (state.Privacy || exiting || !book.Demo && state.Paused) return;
            OpenFullApp(FullApp.Calendar, null);
            calendarWindow?.OpenToday();
        };
        panel.NoteRequested += OpenNote;
        panel.Tasks.SortChanged += () => remindersWindow?.RefreshData();
        notes.Changed += panel.RefreshNotes;
        if (accounts != null)
            service.App = new DesktopAutomation(state, DesktopSnapshot, ScheduleWindow, ApplyPreferences, RunDesktopAsync)
            {
                Recovery = Copies,
                SelectingReminders = () => reminderAccounts?.IsVisible == true,
                Preferences = source => accounts.Preferences(source, connections, state.CalendarDisplay, () =>
                {
                    calendarWindow?.ApplyPreferences();
                    if (!RefreshView()) throw new ChangeRejected("NEEDS_REVIEW");
                }),
                Feeds = subscriptions, OrderStore = new SavedConnections(PanelState.DirectoryFor(false)),
                TaskSnapshot = () => book.Tasks.Concat(accounts.Reminders?.AutomationTasks() ?? [])
                    .DistinctBy(t => t.Id).ToArray(),
                OrderChanged = () =>
                {
                    panel.Tasks.ReloadOrder();
                    panel.Tasks.Render();
                    remindersWindow?.RefreshData();
                }
            };
        MainWindow = panel;
        BindTaskEditing(panel.Tasks);
        if (workspace != null)
        {
            panel.Edit += FromDesktop;
            panel.ToggleTask += ToggleDemoTask;
            workspace.Changed += () =>
            {
                service.ClearCursors();
                panel.RefreshView();
                RefreshFullApps();
                agenda?.RefreshList();
                RefreshActivity();
            };
            tray.AddItem("日程、待办与草稿…", () => OpenAgenda(new()));
            BindRequests(new AutomationRequests(workspace));
            tray.Separator();
        }
        tray.Toggle += Toggle;
        tray.Failed += Rescue;
        tray.Restored += () =>
        {
            settings?.SetTrayAvailable(true);
            settings?.RestoreHeadline(panel.OnDesktop);
        };
        tray.AddItem("显示 / 隐藏面板", Toggle);
        if (!book.Demo) tray.AddItem("全局同步", SyncAll, enabled: AccountActive);
        tray.AddItem("撤销删除", deletions.Undo, visible: () => !state.Privacy && !state.Paused && deletions.Available);
        tray.AddItem("锁定位置", () => { state.Locked = !state.Locked; settings?.Sync(); Save(); }, () => state.Locked);
        tray.AddItem("点击穿透", () => { state.ClickThrough = !state.ClickThrough; Refresh(); }, () => state.ClickThrough);
        tray.AddItem("重置布局", Reset);
        tray.Separator();
        tray.AddItem("隐私模式", TogglePrivacy, () => state.Privacy);
        tray.AddItem("暂停读取", () => { state.Paused = !state.Paused; Refresh(); }, () => state.Paused);
        if (!book.Demo)
        {
            Startup += (_, _) => SetConnectionsActive();
            panel.Edit += FromDesktop;
            panel.Connect += kind =>
            {
                if (kind == SourceKind.ICloud) OpenICloud();
                if (kind == SourceKind.Outlook) OpenOutlook();
                if (kind == SourceKind.Reminders) OpenReminderAccounts();
            };
            tray.AddItem("自动化权限…", OpenAccess);
            accounts!.Access.PermissionsChanged += () => Dispatcher.BeginInvoke(RefreshAuthorization);
        }
        tray.AddItem("设置与布局…", OpenSettings);
        tray.AddItem("检查更新…", () => { OpenSettings(); settings!.CheckNow(); });
        tray.Separator();
        tray.AddItem("重启应用", () => Finish(true));
        tray.AddItem("退出", () => Finish(false));

        panel.Closing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            if (tray.Ready) HidePanel(); else Dispatcher.BeginInvoke(() => Finish(false));
        };
        panel.Changed += () => Save();
        var launcher = AppLauncher.Parse(args);
        if (!tray.Ready) Rescue();
        else if (!state.Hidden || (!args.Contains("--restart") && launcher == null)) ShowPanel();
        if (args.Contains("--settings")) OpenSettings();
        else if (launcher != null) Startup += (_, _) => Launch(launcher.App);

        timer.Tick += (_, _) =>
        {
            CheckExpiration();
            RefreshCalendarDay();
            if (!panel.IsVisible) return;
            panel.CheckLayer();
            panel.Tick();
        };
        timer.Start();
        SystemEvents.TimeChanged += OnDisplayChange;
        SystemEvents.DisplaySettingsChanged += OnDisplayChange;
        SystemEvents.PowerModeChanged += OnPowerChange;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SessionEnding += (_, _) =>
        {
            restarting = false;
            exiting = true;
            agenda?.FlushChanges();
            eventSheet?.FlushDraft();
            notesWindow?.Flush();
            accountEditor?.FlushChanges();
            SetPermission(false);
            SetConnectionsActive();
            Save();
        };
        var server = new PipeHost(book.Demo, (request, token) =>
            Dispatcher.InvokeAsync(() => DispatchAsync(request, token), DispatcherPriority.Normal, token).Task.Unwrap());
        _ = Task.Run(() => server.ListenAsync(stopping.Token));
    }

    private async Task<string> DispatchAsync(string request, CancellationToken token)
    {
        if (AppLauncher.Find(request) is { } launcher)
        {
            // Opening a WPF window can run a nested event loop. Acknowledge the
            // request first so a modal editor cannot hold the single pipe open.
            _ = Dispatcher.BeginInvoke(() => Launch(launcher.App));
            return "ok";
        }
        switch (request)
        {
            case "show": ShowPanel(); return "ok";
            case "settings": OpenSettings(); return "ok";
            default:
                try { return await service.HandleAsync(request, state.Privacy, state.Paused, token); }
                catch (Exception e) when (IsStorageError(e))
                {
                    return ReadTools.Error("INTERNAL_ERROR", "本机存储不可用，请先按请求号核对结果。");
                }
        }
    }

    private DateOnly iconDay;

    private void RefreshCalendarDay()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (exiting || today == iconDay) return;
        iconDay = today;
        if (calendarWindow != null) AppLauncher.ChangeDate(calendarWindow, today);
        if (!book.Demo)
            AppLauncher.RefreshCalendar(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.ProcessPath!, PanelState.DirectoryFor(false), today);
    }

    private void OnPowerChange(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) OnDisplayChange(sender, e);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock) OnDisplayChange(sender, e);
    }

    private void OnDisplayChange(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (exiting) return;
            RefreshCalendarDay();
            state.Position(panel);
            if (panel.IsVisible) panel.Tick();
        });

    private void ShowPanel()
    {
        state.Position(panel);
        panel.Tick();
        panel.Show();
        ApplyPanelSettings();
        if (panel.OnDesktop) panel.CheckLayer();
        else panel.Activate();
    }

    private void Rescue()
    {
        state.ClickThrough = false;
        ShowPanel();
        OpenSettings();
        settings!.ShowRecovery();
        Save();
    }

    private void ApplyPanelSettings()
    {
        state.ClickThrough &= tray.Ready;
        if (!DesktopLayer.SetClickThrough(panel, state.ClickThrough))
        {
            state.ClickThrough = false;
            settings?.Sync();
            if (DesktopLayer.IsClickThrough(panel))
            {
                OpenSettings();
                settings!.Headline.Text = "暂时无法恢复面板点击。请在设置中重启应用。";
            }
        }
    }

    private void Toggle()
    {
        if (panel.IsVisible) HidePanel(); else ShowPanel();
    }

    private void HidePanel()
    {
        if (!tray.Ready) { Rescue(); return; }
        panel.Hide();
        if (!state.HintShown) { state.HintShown = true; tray.Hint(); }
        Save();
    }

    private void Reset()
    {
        state.Locked = false;
        state.ClickThrough = false;
        state.Opacity = 1;
        state.Scale = 1;
        state.Layout = 0;
        state.TaskSize = TaskCardSize.Medium;
        state.Position(panel, true);
        Refresh();
        ShowPanel();
    }

    private void TogglePrivacy()
    {
        state.Privacy = !state.Privacy;
        service.ClearCursors();
        Refresh();
    }

    private readonly SyncWarnings syncWarnings = new();

    private void Refresh() => RefreshView();

    private bool RefreshView()
    {
        bool suspended = state.Privacy || state.Paused;
        if (accessWindow != null && accessWindow.Suspended != suspended) accessWindow.Close();
        if (suspended)
        {
            syncWarnings.Reset();
            interaction.Cancel();
            interaction.Dispose();
            interaction = new();
            activityWindow?.Close();
            SetPermission(false);
            accountEditor?.FlushChanges();
            accountEditor?.HidePrivate();
            accountEditor?.Close();
        }
        SetConnectionsActive();
        if (eventSheet != null)
        {
            eventSheet.Interaction = interaction.Token;
            eventSheet.Suspend(state.Privacy || !book.Demo && state.Paused);
        }
        if (state.Privacy) agenda?.HidePrivate();
        panel.RefreshView();
        RefreshFullApps();
        ApplyPanelSettings();
        settings?.Sync();
        return Save();
    }

    private void OpenAgenda(EditorRequest request)
    {
        if (workspace == null || state.Privacy) return;
        if (IsEventSheet(request))
        {
            if (agenda?.FlushChanges() == false) { agenda.Activate(); return; }
            ShowSheet(new EditorSession(workspace), request);
            agenda?.RefreshList();
            return;
        }
        if (agenda == null)
        {
            agenda = new AgendaWindow(workspace, () => store!.CreateRecoveryPoint()) { CalendarDisplay = state.CalendarDisplay };
            agenda.Closed += (_, _) => agenda = null;
        }
        agenda.Open(request);
        agenda.Show();
        if (agenda.WindowState == WindowState.Minimized) agenda.WindowState = WindowState.Normal;
        agenda.Activate();
    }

    private void OpenFromPanel(EditorRequest request)
    {
        if (!AccountActive() || accountEditor != null || accounts == null || eventSheet != null) return;
        if (request.Id is { } id && book.Events.FirstOrDefault(a => a.Id == id) is { } appointment &&
            (!accounts.CanOpenCalendars || appointment.SourceId.StartsWith("ics:", StringComparison.Ordinal)))
        {
            ShowSheet(null, request);
            return;
        }
        if (request.NewTask || request.Id != null && book.Tasks.Any(task => task.Id == request.Id))
        {
            if (accounts.CanOpenTasks && connections?.Outlook?.TryOpenEditor(request) == true) return;
            if (connections?.Outlook is { } tasks && CurrentEditor(SourceKind.Outlook) is { } session)
                EditAccount(tasks, session, request);
            else OpenOutlook();
        }
        else if (request.NewEvent || request.Day != null ||
            request.Id != null && book.Events.Any(item => item.Id == request.Id) ||
            request.Recover && Guid.TryParseExact(request.Id, "N", out var key) &&
                CurrentEditor(SourceKind.ICloud)?.RestoredCreation(key) != null)
        {
            if (!accounts.CanOpenCalendars || connections?.Cloud?.TryOpenEditor(request) != true)
            {
                if (connections?.Cloud is { } calendar && CurrentEditor(SourceKind.ICloud) is { } session)
                    EditAccount(calendar, session, request);
                else if (request.Id != null && IsEventSheet(request)) ShowSheet(null, request);
                else OpenICloud();
            }
        }
    }

    private void OpenOutlook() => connections?.Show(SourceKind.Outlook, settings);
    private void OpenICloud() => connections?.Show(SourceKind.ICloud, settings);

    private void UpdateConnectionHint(SourceKind kind, string? hint)
    {
        if (accounts == null) return;
        if (kind == SourceKind.ICloud)
        {
            if (book.EventsReadAt != null) hint = null;
            if (accounts.CloudHint == hint) return;
            accounts.CloudHint = hint;
        }
        else
        {
            if (book.TasksReadAt != null) hint = null;
            if (accounts.OutlookHint == hint) return;
            accounts.OutlookHint = hint;
        }
        RefreshAccount();
    }

    private OutlookWindow CreateOutlook(SavedConnections saved)
    {
        outlook ??= new OutlookTaskReader();
        var window = new OutlookWindow(outlook, (batch, track) =>
        {
            try
            {
                accounts!.ReadOutlook(batch, track);
                if (track) Dispatcher.BeginInvoke(() => ResumeDesktop(SourceKind.Outlook), DispatcherPriority.Background);
            }
            finally { RefreshAccount(); }
        }, () =>
        {
            if (book.TasksReadAt == null) return;
            accounts!.DetachOutlook();
            RefreshAccount();
        }, saved);
        window.EditorRequested += (reader, folder, request) =>
        {
            if (!AccountActive()) return;
            var session = accounts!.OutlookEditor(reader, folder, AccountActive, RefreshAccount);
            EditAccount(window, session, request);
        };
        window.TrackingEnded += () => StopSharing(SourceKind.Outlook);
        window.Track.Unchecked += (_, _) => StopSharing(SourceKind.Outlook);
        window.Closed += (_, _) => StopSharing(SourceKind.Outlook);
        return window;
    }

    private bool AccountActive() => !book.Demo && !exiting && !state.Privacy && !state.Paused;

    private bool syncingAll;

    private void SyncAll() => _ = SyncAllAsync();

    private async Task SyncAllAsync()
    {
        if (!AccountActive() || syncingAll) return;
        syncingAll = true;
        var token = interaction.Token;
        try
        {
            await Task.WhenAll(connections!.RefreshAllAsync(), accounts!.Reminders!.RefreshAllAsync(),
                subscriptions!.RefreshAsync());
            if (!token.IsCancellationRequested)
            {
                ResumeDesktop(SourceKind.Outlook);
                ResumeDesktop(SourceKind.ICloud);
                syncWarnings.Success("global");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) syncWarnings.Failed("global", "全局"); }
        finally { syncingAll = false; }
    }

    private void SetConnectionsActive()
    {
        var active = AccountActive();
        if (!active)
        {
            subscriptionWindow?.Close();
            reminderAccounts?.Close();
        }
        if (active && accounts?.Reminders?.Active != true) accounts?.Permissions.RestoreApp();
        accounts?.ReminderUI?.SetActive(active);
        if (accounts?.Reminders is { } reminders) _ = reminders.SetActiveAsync(active);
        connections?.SetActive(active);
        if (subscriptions != null) _ = subscriptions.SetActiveAsync(active);
    }

    private void OpenReminderAccounts()
    {
        if (!AccountActive() || accounts?.Reminders == null) return;
        if (reminderAccounts == null)
        {
            reminderAccounts = new ReminderAccountsWindow(accounts.Reminders) { Owner = settings };
            reminderAccounts.Closed += (_, _) => reminderAccounts = null;
        }
        reminderAccounts.Show();
        reminderAccounts.WindowState = WindowState.Normal;
        reminderAccounts.Activate();
    }

    private void OpenSubscriptions()
    {
        if (!AccountActive() || subscriptions == null) return;
        if (subscriptionWindow == null)
        {
            subscriptionWindow = new SubscriptionsWindow(subscriptions) { Owner = settings };
            subscriptionWindow.Closed += (_, _) => subscriptionWindow = null;
        }
        subscriptionWindow.Show();
        subscriptionWindow.WindowState = WindowState.Normal;
        subscriptionWindow.Activate();
    }

    private void RefreshAccount()
    {
        if (!AccountActive()) return;
        RefreshCalendarReview();
        accessWindow?.RefreshSources();
        RefreshActivity();
        panel.RefreshView();
        RefreshFullApps();
        settings?.Sync();
    }

    private void EditAccount(Window owner, EditorSession session, EditorRequest request)
    {
        if (!AccountActive() || accountEditor != null) return;
        session.Desktop = desktopDelivery;
        if (IsEventSheet(request))
        {
            if (request.NewEvent && session.WritableCalendars.Length == 0)
            {
                MessageBox.Show("当前没有可写日历。请在设置中启用可写日历后重新读取。", "新建日程");
                return;
            }
            try { ShowSheet(session, request); }
            finally { RefreshAccount(); }
            return;
        }
        accountEditor = new AgendaWindow(session, accounts!.Backup) { CalendarDisplay = state.CalendarDisplay };
        if (owner.IsVisible) accountEditor.Owner = owner;
        try
        {
            accountEditor.Open(request);
            accountEditor.ShowDialog();
        }
        finally { accountEditor = null; RefreshAccount(); }
    }

    private ICloudWindow CreateICloud(SavedConnections saved)
    {
        var window = new ICloudWindow((snapshot, from, until) =>
        {
            accounts!.DetachCalendars();
            var events = snapshot.Events.Select(e => new Appointment(e.FileHandle ?? Guid.NewGuid().ToString("N"),
                e.Title, e.Start, e.End, e.Calendar.Id, e.Calendar.DisplayName, e.AllDay, e.Calendar.DisplayColor,
                ReminderMinutes: e.ReminderMinutes, UnresolvedReminder: e.UnresolvedReminder, Recurring: e.Recurring,
                SeriesId: e.SeriesId) { Options = e.Options });
            book.DisplayCalendarSnapshot(events, snapshot.UnsupportedCount, from, until);
            RefreshAccount();
        }, () =>
        {
            accounts!.DetachCalendars();
            RefreshAccount();
        }, saved: saved)
        {
            VerifyPending = accounts!.VerifyPendingAsync,
            WaitingForCalendar = () => eventSheet?.WaitingForCalendar == true || accountEditor?.WaitingForCalendar == true
        };
        window.TrackedRead += (selection, snapshot, from, until) =>
        {
            try
            {
                accounts!.ReadCalendars(selection, snapshot, from, until);
                Dispatcher.BeginInvoke(() => ResumeDesktop(SourceKind.ICloud), DispatcherPriority.Background);
            }
            finally { RefreshAccount(); }
        };
        window.EditorRequested += (client, selected, request) =>
        {
            if (!AccountActive()) return;
            var session = accounts!.CalendarEditor(client, selected, AccountActive, RefreshAccount);
            EditAccount(window, session, request);
        };
        window.TrackingEnded += () => StopSharing(SourceKind.ICloud);
        window.Closed += (_, _) => StopSharing(SourceKind.ICloud);
        return window;
    }

    private void StopSharing(SourceKind kind)
    {
        accounts!.StopSharing(kind);
        if (!exiting) panel.RefreshView();
        accessWindow?.Reload();
        service.ClearCursors();
    }

    private void OpenAccess()
    {
        if (accounts == null || exiting) return;
        if (accessWindow == null)
        {
            accessWindow = new AccessWindow(accounts.Permissions, suspended: !AccountActive());
            if (settings != null) accessWindow.Owner = settings;
            accessWindow.Changed += RefreshAuthorization;
            accessWindow.Approvals.Click += (_, _) => ShowApproval(true);
            accessWindow.Closed += (_, _) => accessWindow = null;
        }
        else accessWindow.Reload();
        SyncApprovals();
        accessWindow.Show();
        accessWindow.WindowState = WindowState.Normal;
        accessWindow.Activate();
    }

    private void OpenSettings()
    {
        if (settings == null)
        {
            settings = new SettingsWindow(state, book, panel.OnDesktop, Refresh, Reset,
                TogglePrivacy, () => Finish(false), () => Finish(true), updates, stopping.Token,
                book.Demo ? null : StartupShortcut.ForCurrentUser());
            settings.InstallRequested = start => { Finish(false, start); return exiting; };
            settings.Closed += (_, _) => settings = null;
            settings.OutlookRequested += OpenOutlook;
            settings.ICloudRequested += OpenICloud;
            settings.RemindersButton.Click += (_, _) => OpenReminderAccounts();
            settings.SubscriptionsButton.Click += (_, _) => OpenSubscriptions();
            settings.EditorRequested += () => OpenAgenda(new());
            settings.Automation.Click += (_, _) => OpenAccess();
            settings.Activity.Click += (_, _) => OpenActivity();
            settings.SetTrayAvailable(tray.Ready);
            settings.PermissionChanged += SetPermission;
            settings.RequestsOpened += () => ShowApproval(true);
            SyncApprovals();
        }
        settings.Show();
        settings.WindowState = WindowState.Normal;
        settings.Activate();
    }

    private bool Save()
    {
        try { state.Save(panel, book); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("无法保存面板状态，请检查目录权限和剩余空间。", "WindowsCalendar");
            return false;
        }
    }

    private bool finishing;
    private bool Sending => desktopDelivery?.Writing == true || eventSheet?.Busy == true || accounts?.Reminders?.Writing == true;

    private async Task FinishAfterWriteAsync(bool restart, Func<bool>? install)
    {
        finishing = true;
        try
        {
            while (Sending && !exiting) await Task.Delay(120);
            if (!exiting) Finish(restart, install);
        }
        finally { finishing = false; }
    }

    private void Finish(bool restart, Func<bool>? install = null)
    {
        if (exiting || install != null && (approving || confirmation != null || automation?.HasActiveRequests == true)) return;
        if (agenda?.FlushChanges() == false)
        {
            if (state.Privacy) MessageBox.Show("有尚未保存的输入，请退出隐私模式后检查编辑器。", "WindowsCalendar");
            else { agenda.Show(); agenda.Activate(); }
            return;
        }
        if (Sending)
        {
            if (!finishing) _ = FinishAfterWriteAsync(restart, install);
            return;
        }
        if (eventSheet?.CanExit() == false || remindersWindow?.CanExit() == false || notesWindow?.Flush() == false)
        {
            MessageBox.Show("有尚未保存的编辑。请先在相应窗口检查后再退出。", "WindowsCalendar");
            return;
        }
        if (!panel.Tasks.CloseInline() || accounts?.ReminderUI?.CanExit() == false || accountEditor?.FlushChanges() == false || !Save()) return;
        if (install != null && !install()) return;
        exiting = true;
        eventSheet?.FinishExit();
        interaction.Cancel();
        SetPermission(false);
        SetConnectionsActive();
        restarting = restart;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopping.Cancel();
        subscriptions?.Dispose();
        updates.Dispose();
        outlook?.Dispose();
        accounts?.Dispose();
        timer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplayChange;
        SystemEvents.TimeChanged -= OnDisplayChange;
        SystemEvents.PowerModeChanged -= OnPowerChange;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        tray.Dispose();
        if (restarting && Environment.ProcessPath is { } path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path, book.Demo ? "--demo --restart" : "--restart")
                    { UseShellExecute = false })?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show("未能重新启动，请手动打开 WindowsCalendar。", "WindowsCalendar");
            }
        }
        base.OnExit(e);
    }
}
