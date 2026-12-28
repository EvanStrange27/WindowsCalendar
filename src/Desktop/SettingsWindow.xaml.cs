using System.Threading;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class SettingsWindow : Window
{
    private readonly PanelState state;
    private readonly bool demo;
    private readonly CalendarBook book;
    private readonly UpdateCheck updates;
    private readonly CancellationToken stopping;
    private bool syncing;
    private bool trayFailed;
    private AssistantWindow? assistantWindow;
    internal event Action? OutlookRequested;
    internal event Action? ICloudRequested;
    internal event Action? EditorRequested;
    internal event Action<bool, bool, bool>? PermissionChanged;
    internal event Action? RequestsOpened;
    private readonly string version = typeof(App).Assembly.GetName().Version!.ToString(3);

    public SettingsWindow(PanelState state, CalendarBook book, bool desktop, Action refresh, Action reset,
        Action privacy, Action exit, Action restart, UpdateCheck updates, CancellationToken stopping,
        StartupShortcut? startup = null, Func<AppLauncher.ShortcutReport>? shortcuts = null)
    {
        this.state = state;
        this.book = book;
        demo = book.Demo;
        this.updates = updates;
        this.stopping = stopping;
        InitializeComponent();
        MacFrame.Prepare(this, 53, Palette.ResolveDark(state.Theme));
        AccountTab.Visibility = demo ? Visibility.Collapsed : Visibility.Visible;
        foreach (System.Windows.Controls.RadioButton category in Navigation.Children)
            category.Checked += (_, _) =>
            {
                Heading.Text = category.Content.ToString();
                for (int i = 0; i < Pages.Children.Count; i++)
                    Pages.Children[i].Visibility = Navigation.Children[i] == category ? Visibility.Visible : Visibility.Collapsed;
                PageScroll.ScrollToTop();
            };
        Brand.Source = CalendarIcon.Draw(DateOnly.FromDateTime(DateTime.Today), 96);
        var full = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(App).Assembly.Location).ProductVersion ?? version;
        BuildInfo.Text = full.Length > version.Length + 8 ? full[..(version.Length + 8)] : full;
        BuildInfo.ToolTip = full;
        UpdateStatus.Text = demo ? "离线演示不会连接网络。" : "从 GitHub 检查稳定版。安装前会核对签名，保留本机数据和设置。";
        RestoreHeadline(desktop);
        Help.Text = demo ? "仅使用虚构数据。CLI 与 MCP 可在本机读取演示内容，演示不会联网。" :
            "应用常驻时后台刷新。iCloud 日历每 2 分钟，提醒事项和备忘录每 3 分钟，Outlook 每 1 分钟。右键托盘图标可全局同步。可在「自动化权限」中设置 MCP 和 CLI 自动批准。";
        Connections.Visibility = demo ? Visibility.Collapsed : Visibility.Visible;
        Automation.Visibility = Connections.Visibility;
        Editor.Visibility = demo ? Visibility.Visible : Visibility.Collapsed;
        Editor.Click += (_, _) => EditorRequested?.Invoke();
        DemoAccess.Visibility = demo ? Visibility.Visible : Visibility.Collapsed;
        if (!demo && startup != null)
        {
            StartOnLogin.Visibility = Visibility.Visible;
            AppShortcuts.Visibility = Visibility.Visible;
            string[] links = [];
            AppShortcuts.Click += (_, _) =>
            {
                var report = shortcuts?.Invoke() ?? AppLauncher.Install(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Environment.ProcessPath!, PanelState.DirectoryFor(false));
                links = report.Paths;
                ShortcutResult.Text = report.Message;
                ShortcutResult.Visibility = Visibility.Visible;
                ShowShortcuts.Visibility = links.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                ShortcutResult.ToolTip = links.Length == 0 ? null : string.Join(Environment.NewLine, links);
                Dispatcher.BeginInvoke(() =>
                {
                    if (links.Length > 0) ShowShortcuts.BringIntoView();
                    else ShortcutResult.BringIntoView();
                });
            };
            ShowShortcuts.Click += (_, _) =>
            {
                if (!AppLauncher.Reveal(links)) ShortcutResult.Text = "未找到快捷方式。请重新点击创建。";
            };
            void ShowStartup(bool? enabled)
            {
                StartOnLogin.IsChecked = enabled;
                StartOnLogin.IsEnabled = enabled.HasValue;
                StartOnLogin.Content = enabled.HasValue ? "登录 Windows 时自动启动" : "启动项不可用，请检查启动文件夹";
            }
            Activated += (_, _) => ShowStartup(startup.Apply());
            StartOnLogin.Click += (_, _) => ShowStartup(startup.Apply(StartOnLogin.IsChecked));
            ShowStartup(startup.Apply());
        }
        if (demo) Pause.Content = "暂停读取 · 停止接受修改申请";
        void ChangeDemoAccess(object sender, RoutedEventArgs args)
        {
            if (!syncing) PermissionChanged?.Invoke(AllowChanges.IsChecked == true, AutoApprove.IsChecked == true,
                AutoApproveDeletes.IsChecked == true);
        }
        AllowChanges.Checked += ChangeDemoAccess;
        AllowChanges.Unchecked += ChangeDemoAccess;
        AutoApprove.Checked += ChangeDemoAccess;
        AutoApprove.Unchecked += ChangeDemoAccess;
        AutoApproveDeletes.Checked += ChangeDemoAccess;
        AutoApproveDeletes.Unchecked += ChangeDemoAccess;
        SelectAllApprovals.SelectionRequested += selected =>
            PermissionChanged?.Invoke(AllowChanges.IsChecked == true, selected, selected);
        Requests.Click += (_, _) => RequestsOpened?.Invoke();
        OutlookButton.Click += (_, _) => OutlookRequested?.Invoke();
        ICloudButton.Click += (_, _) => ICloudRequested?.Invoke();
        Assistants.Click += (_, _) =>
        {
            if (state.Privacy || state.Paused) return;
            if (assistantWindow == null)
            {
                assistantWindow = new AssistantWindow(demo, AppContext.BaseDirectory) { Owner = this };
                assistantWindow.Closed += (_, _) => assistantWindow = null;
                assistantWindow.Show();
            }
            assistantWindow.WindowState = WindowState.Normal;
            assistantWindow.Activate();
        };
        VersionText.Text = $"WindowsCalendar   {version}";
        LayoutChoice.ItemsSource = PanelState.LayoutNames;
        ThemeChoice.ItemsSource = new[] { "跟随系统", "浅色", "深色" };
        FontOptions.Expanded += (_, _) =>
        {
            if (ChineseFont.ItemsSource == null) BindFonts(WidgetFonts.Available, refresh);
        };
        Sync();
        LayoutChoice.SelectionChanged += (_, _) => { if (!syncing) { state.Layout = LayoutChoice.SelectedIndex; refresh(); } };
        ThemeChoice.SelectionChanged += (_, _) => { if (!syncing) { state.Theme = (ThemePreference)ThemeChoice.SelectedIndex; refresh(); } };
        ScaleChoice.ValueChanged += (_, _) => { if (!syncing) { state.Scale = ScaleChoice.Value / 100; refresh(); } };
        OpacityChoice.ValueChanged += (_, _) => { if (!syncing) { state.Opacity = OpacityChoice.Value / 100; refresh(); } };
        void ApplyPrivacy(object sender, RoutedEventArgs e)
        {
            if (!syncing && Private.IsChecked != state.Privacy) privacy();
        }
        void ApplyCompatibility(object sender, RoutedEventArgs e)
        {
            if (syncing) return;
            state.Compatibility = Compat.IsChecked == true;
            refresh();
        }
        Private.Checked += ApplyPrivacy;
        Private.Unchecked += ApplyPrivacy;
        void ApplyPause(object sender, RoutedEventArgs args)
        {
            if (syncing) return;
            state.Paused = Pause.IsChecked == true;
            refresh();
        }
        void ApplyLock(object sender, RoutedEventArgs args)
        {
            if (syncing) return;
            state.Locked = LockPosition.IsChecked == true;
            refresh();
        }
        Pause.Checked += ApplyPause;
        Pause.Unchecked += ApplyPause;
        LockPosition.Checked += ApplyLock;
        LockPosition.Unchecked += ApplyLock;
        void ApplyThrough(object sender, RoutedEventArgs args)
        {
            if (syncing || !Through.IsEnabled) return;
            state.ClickThrough = Through.IsChecked == true;
            refresh();
        }
        Through.Checked += ApplyThrough;
        Through.Unchecked += ApplyThrough;
        Compat.Checked += ApplyCompatibility;
        Compat.Unchecked += ApplyCompatibility;
        Update.Click += (_, _) => CheckNow();
        InstallUpdate.Click += InstallClicked;
        Closed += (_, _) => { dismissed = true; download?.Cancel(); };
        Reset.Click += (_, _) => reset();
        Restart.Click += (_, _) => restart();
        Exit.Click += (_, _) => exit();
        Closing += (_, e) =>
        {
            if (trayFailed && !stopping.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
            {
                e.Cancel = true;
                WindowState = WindowState.Minimized;
            }
        };
    }

    internal void ShowRecovery()
    {
        SetTrayAvailable(false);
        trayFailed = true;
        Headline.Text = "托盘不可用，请从此窗口重启或退出。";
    }

    internal void RestoreHeadline(bool desktop) =>
        Headline.Text = (desktop ? "桌面组件" : "兼容窗口") + (demo ? "  ·  离线演示" : "  ·  账户模式");

    internal void SetTrayAvailable(bool available)
    {
        Through.IsEnabled = available;
        if (available) trayFailed = false;
        else state.ClickThrough = false;
        Sync();
    }

    internal void SetAccess(bool enabled, bool autoApprove, bool autoApproveDeletes)
    {
        if (!demo)
        {
            Automation.Content = (autoApprove, autoApproveDeletes) switch
            {
                (true, true) => "自动化权限 · 自动批准修改和删除…",
                (false, true) => "自动化权限 · 自动批准删除…",
                (true, false) => "自动化权限 · 自动批准修改…",
                _ => "自动化权限 · CLI 与 MCP…"
            };
            return;
        }
        syncing = true;
        AllowChanges.IsChecked = enabled;
        AutoApprove.IsEnabled = enabled;
        AutoApprove.IsChecked = autoApprove;
        AutoApproveDeletes.IsEnabled = enabled;
        AutoApproveDeletes.IsChecked = autoApproveDeletes;
        SelectAllApprovals.UpdateSelection((autoApprove ? 1 : 0) + (autoApproveDeletes ? 1 : 0), enabled ? 2 : 0);
        syncing = false;
    }

    internal void Sync()
    {
        MacFrame.Theme(this, Palette.ResolveDark(state.Theme));
        syncing = true;
        LayoutChoice.SelectedIndex = state.Layout;
        ThemeChoice.SelectedIndex = (int)state.Theme;
        ScaleChoice.Value = state.Scale * 100;
        SizeText.Text = $"{ScaleChoice.Value:0}%";
        OpacityChoice.Value = state.Opacity * 100;
        OpacityText.Text = $"{OpacityChoice.Value:0}%";
        Through.IsChecked = state.ClickThrough;
        Private.IsChecked = state.Privacy;
        Pause.IsChecked = state.Paused;
        LockPosition.IsChecked = state.Locked;
        Connections.IsEnabled = !state.Privacy && !state.Paused;
        Editor.IsEnabled = !state.Privacy;
        DemoAccess.IsEnabled = !state.Privacy && !state.Paused;
        Activity.IsEnabled = !state.Privacy && !state.Paused;
        Assistants.IsEnabled = !state.Privacy && !state.Paused;
        if (!Assistants.IsEnabled) assistantWindow?.Close();
        LastRead.Text = state.Privacy ? "隐私模式已开启。" : state.Paused ? "已暂停读取，恢复后将自动连接已记住的来源。" :
            $"iCloud  {ReadTime(book.CalendarStatus?.ReadAt.ToLocalTime())}{SnapshotText.Changes(book.CalendarStatus)}" +
            (book.UnsupportedEvents > 0 ? $"（{book.UnsupportedEvents} 项暂未显示）" : "") +
            (book.SubscriptionsReadAt == null ? "" : $"\nICS  {ReadTime(book.SubscriptionsReadAt)}" +
                (book.SubscriptionsPartial ? "（部分未更新或已跳过）" : "")) +
            $"\nOutlook  {ReadTime(book.TasksReadAt)}{SnapshotText.Changes(book.TaskStatus)}" +
            (book.RemindersReadAt == null ? "" : $"\n提醒事项  {ReadTime(book.RemindersReadAt)}");
        Compat.IsChecked = state.Compatibility;
        syncing = false;
    }

    private static string ReadTime(DateTimeOffset? value) =>
        value is { } read ? $"上次读取 {read:M/d HH:mm}" : "尚未读取";

    internal void OpenPage(string target)
    {
        switch (target)
        {
            case "layout": LayoutTab.IsChecked = true; break;
            case "general": GeneralTab.IsChecked = true; break;
            case "accounts": AccountTab.IsChecked = true; break;
            case "automation": AutomationTab.IsChecked = true; break;
            case "updates": UpdateTab.IsChecked = true; break;
            case "checkUpdate": CheckNow(); break;
            case "installUpdate":
                UpdateTab.IsChecked = true;
                if (updates.Available == null) CheckNow();
                else { InstallUpdate.Visibility = Visibility.Visible; InstallUpdate.Focus(); }
                break;
            case "assistants":
                AutomationTab.IsChecked = true;
                Assistants.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                break;
            case "fontsFolder":
                LayoutTab.IsChecked = FontOptions.IsExpanded = true;
                OpenFonts.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                break;
        }
    }

    internal async void CheckNow()
    {
        UpdateTab.IsChecked = true;
        if (!Update.IsEnabled) return;
        InstallUpdate.Visibility = Visibility.Collapsed;
        Update.IsEnabled = false;
        UpdateStatus.Text = "正在检查…";
        UpdateStatus.Text = await updates.CheckAsync(demo, stopping);
        if (!dismissed && !demo && updates.Available != null) InstallUpdate.Visibility = Visibility.Visible;
        Update.IsEnabled = true;
    }
}
