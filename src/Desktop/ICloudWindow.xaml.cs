using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal partial class ICloudWindow : Window
{
    private readonly Action<CalendarSnapshot, DateOnly, DateOnly> onRead;
    private readonly Action clearRead;
    private readonly Func<string, string, bool, ICloudClient> openSession;
    private readonly SavedConnections? saved;
    private readonly CancellationTokenSource lifetime = new();
    private ICloudClient? client;
    private IReadOnlyList<CloudCalendar> catalog = [];
    private CloudCalendar? boundDefault;
    private CalendarSelection? tracked;
    private bool editing, rebuilding, initialized, remembered;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(2) };
    internal event Action<CalendarSelection, CalendarSnapshot, DateOnly, DateOnly>? TrackedRead;
    internal event Action<ICloudClient, CalendarSelection, EditorRequest>? EditorRequested;
    internal event Action? TrackingEnded;

    internal ICloudWindow(Action<CalendarSnapshot, DateOnly, DateOnly> onRead, Action clearRead,
        Func<string, string, bool, ICloudClient>? openSession = null, SavedConnections? saved = null)
    {
        this.onRead = onRead;
        this.clearRead = clearRead;
        this.openSession = openSession ?? ((account, password, region) => new ICloudClient(account, password, region));
        this.saved = saved;
        InitializeComponent();
        if (saved != null) Remember.Visibility = Visibility.Visible;
        MaxHeight = SystemParameters.WorkArea.Height;
        Track.Checked += (_, _) => Notice.Text = "下一次读取会将所选日历的原件加密保存在本机。";
        Track.Unchecked += (_, _) =>
        {
            ResetEditor();
            Notice.Text = "后续只在内存中显示。已保存的本机副本不会自动删除。";
            UpdateSelection(s => s with { Track = false }, revoking: true);
        };
        Watch.Checked += (_, _) => poll.Start();
        Watch.Unchecked += (_, _) => poll.Stop();
        poll.Tick += (_, _) => Poll();
        Loaded += async (_, _) =>
        {
            await RestoreAsync();
            if (Credentials.IsVisible) Account.Focus();
        };
    }

    private void ResetEditor()
    {
        bool wasTracking = tracked != null;
        tracked = null;
        Editor.Visibility = Watch.Visibility = Visibility.Collapsed;
        Watch.IsChecked = false;
        if (wasTracking) TrackingEnded?.Invoke();
    }

    internal void Poll()
    {
        if (!editing && tracked != null && Proceed.IsEnabled && Watch.IsChecked == true && Track.IsChecked == true)
            ProceedClick(Proceed, new RoutedEventArgs());
    }

    internal async Task UseVerified(Func<ICloudClient, CalendarSelection, CancellationToken, Task> action)
    {
        if (client == null || tracked == null || !Proceed.IsEnabled || Track.IsChecked != true || editing)
            throw new ChangeRejected("BUSY");
        editing = true;
        Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = false;
        try { await action(client, tracked, lifetime.Token); }
        finally
        {
            editing = false;
            if (!lifetime.IsCancellationRequested) Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = true;
        }
    }

    private void OpenEditor(object sender, RoutedEventArgs args) => TryOpenEditor(new());

    internal bool TryOpenEditor(EditorRequest request)
    {
        if (client == null || tracked == null || !Proceed.IsEnabled || Track.IsChecked != true || editing ||
            EditorRequested == null || lifetime.IsCancellationRequested) return false;
        editing = true;
        try { EditorRequested(client, tracked, request); return true; }
        catch (Exception ex) when (ex is ChangeRejected || App.IsStorageError(ex))
        {
            ResetEditor();
            Notice.Text = "无法使用此副本，请重新读取所选日历。";
        }
        finally { editing = false; }
        return false;
    }

    internal Task RestoreAsync()
    {
        if (initialized || lifetime.IsCancellationRequested) return Task.CompletedTask;
        initialized = true;
        return saved?.HasICloud == true ? RunAsync(restore: true) : Task.CompletedTask;
    }

    private async void RetryClick(object sender, RoutedEventArgs e) => await RunAsync(restore: true);
    private async void ProceedClick(object sender, RoutedEventArgs e) => await RunAsync(restore: false);

    private async Task RunAsync(bool restore)
    {
        if (editing || !Proceed.IsEnabled || lifetime.IsCancellationRequested) return;
        initialized = true;
        var ct = lifetime.Token;
        Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = false;
        ClearSkipDetails();
        Notice.Foreground = Brushes.Black;
        try
        {
            if (client != null) await ReadAsync(client, ct);
            else if (restore)
            {
                Forget.Visibility = Visibility.Visible;
                if (saved?.LoadICloud() is { } login) await ConnectAsync(login, true, ct);
            }
            else
            {
                var login = new SavedICloud(Account.Text.Trim(), Secret.Password, Mainland.IsChecked == true,
                    [], null, false);
                Secret.Clear();
                await ConnectAsync(login, false, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            ResetEditor();
            ClearSkipDetails();
            clearRead();
            if (error is CalDavException { AuthenticationRequired: true }) ShowCredentials();
            else if (restore && client == null && error is CalDavException) Retry.Visibility = Visibility.Visible;
            Notice.Foreground = new SolidColorBrush(Color.FromRgb(255, 56, 60));
            Notice.Text = error is CalDavException ? error.Message : App.IsStorageError(error)
                ? "本机加密数据不可用，请检查目录权限或忘记连接后重试。" : "未能读取 iCloud 日历，请稍后重试。";
        }
        finally
        {
            if (!ct.IsCancellationRequested) Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = true;
        }
    }

    private async Task ConnectAsync(SavedICloud login, bool restore, CancellationToken ct)
    {
        // A new session may belong to a different account. Drop the previous projection first.
        clearRead();
        Notice.Text = "正在查找日历…";
        if (restore)
        {
            Account.Text = login.Account;
            Mainland.IsChecked = login.Mainland;
            Secret.Clear();
        }
        var session = openSession(login.Account, login.Password, login.Mainland);
        IReadOnlyList<CloudCalendar> calendars;
        try
        {
            calendars = await session.DiscoverAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (calendars.Count == 0) throw new CalDavException("没有找到支持日程的日历。");
            if (saved != null)
            {
                remembered = Remember.IsChecked == true;
                if (!remembered && saved.HasICloud) saved.ForgetICloud();
                else if (remembered && !restore) saved.SaveICloud(login);
            }
        }
        catch
        {
            session.Dispose();
            throw;
        }
        client = session;
        Forget.Visibility = Visibility.Visible;
        Forget.Content = remembered ? "忘记连接" : "切换账户";
        Height = Math.Min(MaxHeight, 640);
        if (login.Visible.Length == 0 && login.DefaultId == null)
        {
            ShowCalendars(calendars);
            return;
        }

        // Reuse only the exact account-scoped IDs returned by fresh discovery.
        var ids = login.Visible.ToHashSet();
        var visible = calendars.Where(c => ids.Contains(c.Id)).ToArray();
        var target = calendars.SingleOrDefault(c => c.Id == login.DefaultId && c.CanWrite &&
            calendars.Count(other => other.Name == c.Name) == 1);
        var selection = new CalendarSelection(visible, target);
        ShowCalendars(calendars, selection);
        if (visible.Length != login.Visible.Length)
            throw new CalDavException("部分已保存的日历不再可用，请重新选择。");
        if (visible.Length == 0)
        {
            Notice.Text = "请勾选要读取的日历。";
            return;
        }
        Track.IsChecked = login.Track;
        await ReadSelectionAsync(session, selection, login.DefaultId != null && target == null, ct);
    }

    private void UpdateSelection(Func<SavedICloud, SavedICloud> update, bool revoking = false)
    {
        if (rebuilding || !remembered || saved == null) return;
        try
        {
            if (saved.LoadICloud() is not { } old) return;
            var next = update(old);
            if (old.Track != next.Track || old.DefaultId != next.DefaultId || !old.Visible.SequenceEqual(next.Visible))
                saved.SaveICloud(next);
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            if (!revoking)
            {
                Notice.Text += "未能保存新选择，请检查目录权限和磁盘空间。";
                return;
            }
            // Do not silently restore a scope or local copy that was just disabled.
            try
            {
                saved.ForgetICloud();
                remembered = false;
                Forget.Content = "切换账户";
                Intro.Text = "仅本次连接有效。";
                Notice.Text += "未能更新连接设置，已关闭自动连接。";
            }
            catch (Exception removal) when (App.IsStorageError(removal))
            {
                Notice.Text += "未能保存新选择，下次启动可能仍使用旧设置。";
            }
        }
    }

    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        if (editing || !Forget.IsEnabled) return;
        try { saved?.ForgetICloud(); }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Notice.Text = "未能移除本机连接，请检查目录权限后重试。";
            return;
        }
        clearRead();
        ShowCredentials();
        Account.Clear();
        Forget.Visibility = Visibility.Collapsed;
        Notice.Text = "已断开连接。已保存的日程副本不受影响。";
        Account.Focus();
    }

    private void ShowCredentials()
    {
        remembered = false;
        ClearSkipDetails();
        ResetEditor();
        client?.Dispose();
        client = null;
        catalog = [];
        Books.Children.Clear();
        DefaultBook.ItemsSource = null;
        boundDefault = null;
        Track.IsChecked = false;
        Secret.Clear();
        Choices.Visibility = Retry.Visibility = Visibility.Collapsed;
        Credentials.Visibility = Visibility.Visible;
        Intro.Text = "使用 Apple 账户和 App 专用密码连接。";
        Proceed.Content = "查找日历";
    }

    private void ShowCalendars(IReadOnlyList<CloudCalendar> calendars, CalendarSelection? previous = null)
    {
        catalog = calendars;
        rebuilding = true;
        Confirm.IsChecked = false;
        Books.Children.Clear();
        var visible = previous?.Visible.Select(c => c.Id).ToHashSet();
        Account.Clear();
        Credentials.Visibility = Visibility.Collapsed;
        Choices.Visibility = Visibility.Visible;
        Intro.Text = "读取过去 30 天至未来 180 天的日程。" +
            (remembered ? "下次启动将恢复已读取的日历。" : "仅本次连接有效。");
        Proceed.Content = "读取所选日程";
        foreach (var book in calendars)
        {
            var row = new DockPanel();
            var flag = new TextBlock { Text = book.CanWrite ? "可写" : "只读",
                Foreground = new SolidColorBrush(Color.FromRgb(138, 138, 141)), FontSize = 13 };
            DockPanel.SetDock(flag, Dock.Right);
            row.Children.Add(flag);
            row.Children.Add(new Border { Background = Widgets.Palette.Color(book.DisplayColor), Width = 9, Height = 9,
                Margin = new Thickness(6,0,7,0), CornerRadius = new CornerRadius(5) });
            row.Children.Add(new TextBlock { Text = book.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            var choice = new CheckBox { Content = row, Tag = book, IsChecked = visible?.Contains(book.Id) == true,
                Padding = new Thickness(2,5,4,5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            choice.Checked += VisibilityChanged;
            choice.Unchecked += VisibilityChanged;
            System.Windows.Automation.AutomationProperties.SetName(choice, book.Name);
            Books.Children.Add(choice);
        }
        var candidates = calendars.GroupBy(c => c.Name).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(c => c.CanWrite).ToArray();
        DefaultBook.ItemsSource = candidates;
        DefaultBook.IsEnabled = candidates.Length > 0;
        DefaultBook.SelectedItem = previous is null ? CalendarSelection.SuggestDefault(calendars)
            : previous.ConfirmedDefault;
        Confirm.IsChecked = previous?.ConfirmedDefault is not null;
        rebuilding = false;
        if (previous is not null) return;
        Notice.Text = DefaultBook.SelectedItem is null
            ? "请勾选要读取的日历。只读或同名日历不能设为默认。"
            : "已建议「工作」。确认前不会设为默认日历。";
    }

    private void DefaultChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rebuilding) ResetEditor();
        Confirm.IsChecked = false;
        Confirm.IsEnabled = DefaultBook.SelectedItem is CloudCalendar;
    }

    private CloudCalendar[] VisibleBooks() => Books.Children.OfType<CheckBox>().Where(b => b.IsChecked == true)
        .Select(b => (CloudCalendar)b.Tag).ToArray();

    private void ConfirmChanged(object sender, RoutedEventArgs e)
    {
        boundDefault = null;
        if (Confirm.IsChecked == true && DefaultBook.SelectedItem is CloudCalendar desired)
        {
            try
            {
                boundDefault = new CalendarSelection(VisibleBooks(), desired).Rebind(catalog).ConfirmedDefault;
            }
            catch (CalDavException error)
            {
                Confirm.IsChecked = false;
                Notice.Text = error.Message;
                return;
            }
        }
        VisibilityChanged(sender, e);
    }

    private void VisibilityChanged(object sender, RoutedEventArgs e)
    {
        if (!rebuilding) ResetEditor();
        bool changed = sender is CheckBox { Tag: CloudCalendar };
        if (changed)
        {
            ClearSkipDetails();
            clearRead();
        }
        Notice.Foreground = Brushes.Black;
        var visible = VisibleBooks();
        var status = boundDefault is null ? "未绑定默认日历。"
            : new CalendarSelection(visible, boundDefault).IsDefaultHidden
                ? "默认日历已隐藏。"
                : "已确认默认日历。";
        Notice.Text = visible.Length == 0 ? "未选择日历，桌面不显示日程。" : status + (changed ? "请读取所选日程。" : "");
        // Revocations take effect even if the window closes before the next successful read.
        if (sender is CheckBox { IsChecked: false, Tag: CloudCalendar hidden })
            UpdateSelection(s => s with { Visible = s.Visible.Where(id => id != hidden.Id).ToArray() }, revoking: true);
        else if (sender == Confirm && boundDefault == null)
            UpdateSelection(s => s with { DefaultId = null }, revoking: true);
    }

    private async Task ReadAsync(ICloudClient session, CancellationToken ct)
    {
        var visible = VisibleBooks();
        if (visible.Length == 0) throw new CalDavException("请先勾选要读取的日历。");
        Notice.Text = "正在核对日历与权限…";
        var current = await session.DiscoverAsync(ct);
        ct.ThrowIfCancellationRequested();
        // Revoking a write target must not block reads from still-visible calendars.
        CloudCalendar? target = null;
        bool defaultLost = false;
        if (boundDefault != null)
        {
            try { target = new CalendarSelection([], boundDefault).Rebind(current).ConfirmedDefault; }
            catch (CalDavException) { defaultLost = true; }
        }
        CalendarSelection selection;
        try
        {
            selection = new CalendarSelection(visible, target).Rebind(current);
        }
        catch (CalDavException)
        {
            // Show the new catalog without suggesting or binding a same-name replacement.
            ShowCalendars(current, new CalendarSelection(visible, target));
            throw;
        }
        ShowCalendars(current, selection);
        await ReadSelectionAsync(session, selection, defaultLost, ct);
    }

    private async Task ReadSelectionAsync(ICloudClient session, CalendarSelection selection, bool defaultLost,
        CancellationToken ct)
    {
        var today = DateTime.Today;
        Notice.Text = "正在读取所选日程…";
        var from = today.AddDays(-30);
        var until = today.AddDays(181);
        bool track = Track.IsChecked == true && TrackedRead != null;
        var snapshot = await (track ? session.ReadForSyncAsync(selection, from, until, ct)
            : session.ReadAsync(selection, from, until, ct));
        ct.ThrowIfCancellationRequested();
        if (track)
        {
            TrackedRead!(selection, snapshot, DateOnly.FromDateTime(from), DateOnly.FromDateTime(until));
            tracked = selection;
            Watch.Visibility = Editor.Visibility = Visibility.Visible;
        }
        else
        {
            ResetEditor();
            onRead(snapshot, DateOnly.FromDateTime(from), DateOnly.FromDateTime(until));
        }
        var recurring = snapshot.Events.Count(e => e.Recurring);
        var status = selection.IsDefaultHidden ? "默认日历已隐藏。" : defaultLost ? "默认日历已失效，请重新确认。" : "";
        if (track)
        {
            status += "已加密保存。";
            if (selection.ConfirmedDefault == null || selection.IsDefaultHidden) status += "新增需确认可见的默认日历。";
        }
        Notice.Text = $"已读取 {snapshot.Events.Count} 条日程（普通日程 {snapshot.Events.Count - recurring} 条，重复日程 {recurring} 次）。\n" +
            SkippedSummary(snapshot) + (snapshot.UnsupportedCount > 0 && status.Length > 0 ? "\n" : "") + status;
        if (snapshot.SkipDetails.Count > 0)
        {
            SkipDetails.Header = snapshot.SkipDetails.Count < snapshot.UnsupportedCount
                ? $"跳过详情（仅列出前 {snapshot.SkipDetails.Count} 项）" : "跳过详情";
            SkippedRows.ItemsSource = snapshot.SkipDetails;
            SkipScroll.ScrollToTop();
            SkipDetails.Visibility = Visibility.Visible;
        }
        UpdateSelection(s => s with { Visible = selection.Visible.Select(c => c.Id).ToArray(),
            DefaultId = selection.ConfirmedDefault?.Id, Track = track });
    }

    private void ClearSkipDetails()
    {
        SkipDetails.IsExpanded = false;
        SkipDetails.Visibility = Visibility.Collapsed;
        SkippedRows.ItemsSource = null;
    }

    private static string SkippedSummary(CalendarSnapshot snapshot)
    {
        if (snapshot.UnsupportedCount == 0) return "跳过 0 项。";
        static string Label(SkipReason reason) => reason switch
        {
            SkipReason.Recurrence => "重复或多实例",
            SkipReason.Cancelled => "已取消",
            SkipReason.Time => "时间或时区",
            _ => "其他格式"
        };
        var parts = snapshot.SkipCounts.Where(p => p.Value > 0).Select(p => $"{Label(p.Key)} {p.Value}");
        return $"跳过 {snapshot.UnsupportedCount} 项（{string.Join("、", parts)}）。";
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        poll.Stop();
        ClearSkipDetails();
        tracked = null;
        lifetime.Cancel();
        lifetime.Dispose();
        client?.Dispose();
        boundDefault = null;
        catalog = [];
        Secret.Clear();
        Account.Clear();
        base.OnClosed(e);
    }
}
