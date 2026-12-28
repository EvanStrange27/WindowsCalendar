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
    private readonly ICloudAccounts client = new();
    private readonly HashSet<string> remembered = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> reconnect = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> regions = new(StringComparer.OrdinalIgnoreCase);
    private string[] managed = [];
    private IReadOnlyList<CloudCalendar> catalog = [];
    private CloudCalendar? boundDefault;
    private CalendarSelection? tracked;
    private CalendarSelection? browsing;
    private readonly Dictionary<string, CloudEvent> files = [];

    internal async Task<byte[]> ReadFileAsync(string id, EventFile file, CancellationToken ct)
    {
        if (browsing is not { } selection || !files.TryGetValue(id, out var item))
            throw new ChangeRejected("CONFLICT");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var bytes = await item.ReadFileAsync(client, selection, file, stop.Token);
        stop.Token.ThrowIfCancellationRequested();
        if (browsing != selection || !files.ContainsKey(id)) throw new ChangeRejected("CONFLICT");
        return bytes;
    }
    internal (ICloudSession Client, CalendarSelection Books)? Applied =>
        !lifetime.IsCancellationRequested && Credentials.Visibility != Visibility.Visible &&
        Track.IsChecked == true && tracked != null ? (client, tracked) : null;
    private bool editing, rebuilding, initialized, trackingPending;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(2) };
    private DateTimeOffset retryAfter;
    internal TimeSpan PollInterval { get => poll.Interval; set => poll.Interval = value; }
    internal Func<ICloudSession, CalendarSelection, CalendarSnapshot, CancellationToken, Task>? VerifyPending { get; init; }
    internal event Action<CalendarSelection, CalendarSnapshot, DateOnly, DateOnly>? TrackedRead;
    internal event Action<ICloudSession, CalendarSelection, EditorRequest>? EditorRequested;
    internal event Action? TrackingEnded;

    internal ICloudWindow(Action<CalendarSnapshot, DateOnly, DateOnly> onRead, Action clearRead,
        Func<string, string, bool, ICloudClient>? openSession = null, SavedConnections? saved = null)
    {
        this.onRead = onRead;
        this.clearRead = clearRead;
        this.openSession = openSession ?? ((account, password, region) => new ICloudClient(account, password, region));
        this.saved = saved;
        InitializeComponent();
        SelectAllBooks.SelectionRequested += selected => SelectCalendars(selected);
        SelectAllBooks.UpdateSelection(0, 0);
        if (saved != null) Remember.Visibility = Visibility.Visible;
        MaxHeight = SystemParameters.WorkArea.Height;
        Track.Checked += (_, _) =>
        {
            // Only a manual read can opt an existing in-memory session into local storage.
            trackingPending = Proceed.IsEnabled;
            Notice.Text = "请点「读取所选日程」，将所选日历的原件加密保存在本机。";
        };
        Track.Unchecked += (_, _) =>
        {
            trackingPending = false;
            TrackReceipts([]);
            ResetEditor();
            Notice.Text = "后续只在内存中显示。已保存的本机副本不会自动删除。";
            UpdateSelection(s => s with { Track = false }, revoking: true);
        };
        Watch.Checked += (_, _) =>
        {
            if (Watch.Visibility == Visibility.Visible && !lifetime.IsCancellationRequested)
            {
                poll.Start();
                if (round >= 5) review.Stop();
            }
        };
        Watch.Unchecked += (_, _) => { poll.Stop(); ScheduleReview(); };
        poll.Tick += (_, _) => Poll();
        review.Tick += async (_, _) => await ReviewDueAsync();
        Loaded += async (_, _) =>
        {
            await RestoreAsync();
            if (Credentials.IsVisible) Account.Focus();
        };
    }

    private void ResetEditor()
    {
        bool wasTracking = tracked != null;
        tracked = browsing = null;
        files.Clear();
        Editor.Visibility = Visibility.Collapsed;
        if (wasTracking) TrackingEnded?.Invoke();
    }

    private void EnablePolling()
    {
        Watch.Visibility = Visibility.Visible;
        if (Watch.IsChecked == true) poll.Start();
        ScheduleReview();
    }

    private void StopPolling()
    {
        poll.Stop();
        review.Stop();
        waiting.Clear();
        round = 0;
        Watch.Visibility = Visibility.Collapsed;
        reconnect.Clear();
        retryAfter = default;
    }

    private void InvalidateSelection()
    {
        StopPolling();
        ResetEditor();
    }

    internal SyncWarnings? Warnings { get; set; }

    internal void Poll() => _ = RefreshSelectionAsync();

    internal async Task RefreshSelectionAsync(bool manual = false)
    {
        if (!manual && (!poll.IsEnabled || Watch.IsChecked != true) || !CanReadSelection) return;
        // Even a tray request cannot submit a login, enable storage, or apply
        // uncommitted choices from the picker.
        if (Credentials.Visibility == Visibility.Visible && (IsVisible || client.Accounts.Count > 0)) return;
        if (DefaultBook.IsDropDownOpen || Accounts.IsDropDownOpen ||
            Watch.Visibility != Visibility.Visible) return;
        if (reconnect.Count > 0) await RunAsync(restore: true, retry: true, background: true);
        else if (Choices.Visibility == Visibility.Visible) await RunAsync(restore: false, background: true);
    }

    internal async Task UseVerified(Func<ICloudSession, CalendarSelection, CancellationToken, Task> action,
        bool desktopDelivery = false)
    {
        if (Credentials.Visibility == Visibility.Visible || tracked == null || !Proceed.IsEnabled || Track.IsChecked != true ||
            editing && !(desktopDelivery && WaitingForCalendar?.Invoke() == true))
            throw new ChangeRejected("BUSY");
        // Proceed guards asynchronous provider work. The modal editor has a
        // separate lifetime and may close while this operation awaits I/O.
        Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = false;
        try { await action(client, tracked, lifetime.Token); }
        finally
        {
            if (!lifetime.IsCancellationRequested) Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = true;
        }
    }

    private void OpenEditor(object sender, RoutedEventArgs args) => TryOpenEditor(new());

    internal bool TryOpenEditor(EditorRequest request)
    {
        if (Credentials.Visibility == Visibility.Visible || tracked == null || !Proceed.IsEnabled || Track.IsChecked != true || editing ||
            EditorRequested == null || lifetime.IsCancellationRequested) return false;
        editing = true;
        try { EditorRequested(client, tracked, request); return true; }
        catch (Exception ex) when (ex is ChangeRejected || App.IsStorageError(ex))
        {
            InvalidateSelection();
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
    private async void ProceedClick(object sender, RoutedEventArgs e)
    {
        if (Choices.Visibility == Visibility.Visible && Proceed.IsEnabled) trackingPending = false;
        await RunAsync(restore: false);
    }

    private async Task RunAsync(bool restore, bool retry = false, bool background = false)
    {
        if (editing && !(background && WaitingForCalendar?.Invoke() == true) || !Proceed.IsEnabled || lifetime.IsCancellationRequested) return;
        initialized = true;
        var ct = lifetime.Token;
        Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = false;
        ClearSkipDetails();
        Notice.Foreground = Brushes.Black;
        bool adding = !restore && Credentials.Visibility == Visibility.Visible;
        try
        {
            if (restore) await RestoreAccountsAsync(ct, retry);
            else if (!adding) await ReadAsync(client, ct);
            else
            {
                var login = new SavedICloud(Account.Text.Trim(), Secret.Password, Mainland.IsChecked == true,
                    [], null, false);
                Secret.Clear();
                await ConnectAsync(login, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            if (!adding && !(background && waiting.Count > 0 && error is CalDavException { Retryable: true }))
                Warnings?.Failed("calendar:read", "日历");
            if (!adding || client.Accounts.Count == 0)
            {
                ResetEditor();
                ClearSkipDetails();
                // A network outage revokes live access but leaves the last view in place.
                // Identity, permission and selection failures must still clear it.
                if (!background || error is not CalDavException { Retryable: true, AuthenticationRequired: false })
                    clearRead();
                if (!adding && error is CalDavException { Retryable: true } transient)
                {
                    RespectRetryDelay(transient);
                    EnablePolling();
                }
                else StopPolling();
            }
            if (!adding && error is CalDavException { AuthenticationRequired: true } && client.RejectedAccount is { } rejected)
                RequireLogin(rejected);
            if (client.Accounts.Count == 0)
            {
                if (error is CalDavException { AuthenticationRequired: true }) Retry.Visibility = Visibility.Collapsed;
                else if (restore && error is CalDavException) Retry.Visibility = Visibility.Visible;
            }
            Notice.Foreground = new SolidColorBrush(Color.FromRgb(255, 56, 60));
            Notice.Text = error is CalDavException ? error.Message : App.IsStorageError(error)
                ? "本机加密数据不可用，请检查目录权限或忘记连接后重试。" : "未能读取 iCloud 日历，请稍后重试。";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                Inputs.IsEnabled = Proceed.IsEnabled = Forget.IsEnabled = true;
                SyncBookSelection();
            }
        }
    }

    private void RequireLogin(string account)
    {
        // Keep the previous selection behind the login form, never the rejected transport.
        client.Remove(account);
        Accounts.SelectedIndex = Array.FindIndex(managed, a => Same(a, account));
        Account.Text = account;
        Secret.Clear();
        Mainland.IsChecked = regions.GetValueOrDefault(account);
        Remember.IsChecked = remembered.Contains(account);
        Choices.Visibility = BackToBooks.Visibility = Retry.Visibility = Visibility.Collapsed;
        Credentials.Visibility = Forget.Visibility = Visibility.Visible;
        Intro.Text = "请为此账户重新输入 App 专用密码。原日历选择会按标识核对。";
        Proceed.Content = "查找日历";
    }

    private void RespectRetryDelay(CalDavException error)
    {
        if (error.RetryAfter is { } delay && delay > TimeSpan.Zero)
        {
            var now = DateTimeOffset.UtcNow;
            var next = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
            if (next > retryAfter) retryAfter = next;
        }
    }

    private async Task RestoreAccountsAsync(CancellationToken ct, bool retry)
    {
        Forget.Visibility = Visibility.Visible;
        var logins = saved!.LoadAccounts();
        if (logins.Length == 0) { StopPolling(); return; }
        remembered.UnionWith(logins.Select(l => l.Account));
        var connected = new List<SavedICloud>();
        CalDavException? failure = null;
        if (retry && client.Accounts.Count > 0)
            await client.DiscoverAsync(new CalendarSelection(VisibleBooks(), boundDefault), ct);
        if (!retry) reconnect.Clear();
        foreach (var login in logins)
        {
            regions[login.Account] = login.Mainland;
            if (client.Accounts.Contains(login.Account, StringComparer.OrdinalIgnoreCase))
            {
                connected.Add(login);
                continue;
            }
            // A transient failure on one account must never retry a sibling's rejected password.
            if (retry && !reconnect.Remove(login.Account)) continue;
            Account.Text = login.Account;
            Mainland.IsChecked = login.Mainland;
            Secret.Clear();
            try
            {
                await client.AddAsync(login.Account, openSession(login.Account, login.Password, login.Mainland), ct);
                connected.Add(login);
            }
            catch (CalDavException error)
            {
                if (error.Retryable)
                {
                    reconnect.Add(login.Account);
                    RespectRetryDelay(error);
                }
                if (failure == null || error.Retryable) failure = error;
            }
        }
        ct.ThrowIfCancellationRequested();
        if (connected.Count == 0) throw failure ?? new CalDavException("请重新选择要读取的账户。");
        var calendars = client.Calendars;
        var visible = calendars.Where(c => connected.Any(login =>
            client.Owns(login.Account, c.Id) && login.Visible.Contains(c.Id))).ToArray();
        var defaultId = connected.Select(l => l.DefaultId).SingleOrDefault(id => id != null);
        var target = calendars.SingleOrDefault(c => c.Id == defaultId && c.CanWrite && !c.HasDuplicateName);
        var selection = new CalendarSelection(visible, target);
        ShowCalendars(calendars, connected.All(l => l.Visible.Length == 0) && defaultId == null ? null : selection);
        if (visible.Length != connected.Sum(l => l.Visible.Length))
            throw new CalDavException("部分已保存的日历不再可用，请重新选择。");
        if (visible.Length != 0)
        {
            if (!trackingPending) Track.IsChecked = connected.Where(l => l.Visible.Length != 0).All(l => l.Track);
            await ReadSelectionAsync(client, selection, defaultId != null && target == null, ct);
        }
        else if (reconnect.Count > 0) EnablePolling();
        else StopPolling();
        if (failure != null) Notice.Text += " 部分账户连接失败，可通过「添加账户」重新登录。";
    }

    private async Task ConnectAsync(SavedICloud login, CancellationToken ct)
    {
        var previous = catalog.Count == 0 ? null : new CalendarSelection(VisibleBooks(), boundDefault);
        SavedICloud? prior = null;
        Notice.Text = "";
        await client.AddAsync(login.Account, openSession(login.Account, login.Password, login.Mainland), ct);
        try
        {
            if (saved != null)
            {
                var accounts = saved.LoadAccounts();
                prior = accounts.SingleOrDefault(a => Same(a.Account, login.Account));
                var other = accounts.Where(a => !Same(a.Account, login.Account)).ToArray();
                if (Remember.IsChecked == true)
                {
                    if (prior != null)
                        login = login with { Visible = prior.Visible, DefaultId = prior.DefaultId, Track = prior.Track };
                    saved.SaveAccounts([.. other, login]);
                    remembered.Add(login.Account);
                }
                else if (remembered.Contains(login.Account))
                {
                    saved.SaveAccounts(other);
                    remembered.Remove(login.Account);
                }
            }
        }
        catch
        {
            client.Remove(login.Account);
            throw;
        }
        regions[login.Account] = login.Mainland;
        InvalidateSelection();
        clearRead();
        if (previous != null || prior != null)
        {
            var ids = (previous?.Visible.Select(c => c.Id) ?? []).Concat(prior?.Visible ?? []).ToHashSet();
            var target = previous?.ConfirmedDefault?.Id ?? prior?.DefaultId;
            var calendars = client.Calendars;
            if (prior != null && previous == null) Track.IsChecked = prior.Track;
            previous = new CalendarSelection(calendars.Where(c => ids.Contains(c.Id)),
                calendars.SingleOrDefault(c => c.Id == target && c.CanWrite && !c.HasDuplicateName));
        }
        ShowCalendars(client.Calendars, previous);
        Accounts.SelectedIndex = Array.FindIndex(managed, a => Same(a, login.Account));
        if (previous != null) Notice.Text = "账户已连接。请核对日历选择，再读取所选日程。";
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void UpdateSelection(Func<SavedICloud, SavedICloud> update, bool revoking = false, bool strict = false)
    {
        if (rebuilding || remembered.Count == 0 || saved == null) return;
        try
        {
            var old = saved.LoadAccounts();
            var next = old.Select(update).ToArray();
            if (old.Zip(next).Any(p => p.First.Track != p.Second.Track || p.First.DefaultId != p.Second.DefaultId ||
                    !p.First.Visible.SequenceEqual(p.Second.Visible))) saved.SaveAccounts(next);
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            if (strict) throw;
            if (!revoking)
            {
                Notice.Text += "未能保存新选择，请检查目录权限和磁盘空间。";
                return;
            }
            try
            {
                saved.ForgetICloud();
                remembered.Clear();
                Notice.Text += "未能更新连接设置，已关闭自动连接。";
            }
            catch (Exception removal) when (App.IsStorageError(removal))
            {
                Notice.Text += "未能保存新选择，下次启动可能仍使用旧设置。";
            }
        }
    }

    private void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Accounts.SelectedIndex < 0) return;
        var selected = managed[Accounts.SelectedIndex];
        Forget.Content = remembered.Contains(selected) ? "忘记所选账户" : "断开所选账户";
        Forget.ToolTip = "仅移除 " + selected + " 的连接。已保存的日程副本不受影响。";
    }

    private void AddAccountClick(object sender, RoutedEventArgs e)
    {
        ClearSkipDetails();
        Secret.Clear();
        Account.Clear();
        Mainland.IsChecked = false;
        Remember.IsChecked = true;
        if (Accounts.SelectedIndex >= client.Accounts.Count)
        {
            Account.Text = managed[Accounts.SelectedIndex];
            Mainland.IsChecked = regions.GetValueOrDefault(Account.Text);
        }
        BackToBooks.Visibility = Visibility.Visible;
        Credentials.Visibility = Visibility.Visible;
        Choices.Visibility = Retry.Visibility = Forget.Visibility = Visibility.Collapsed;
        Intro.Text = "现有账户会保持连接。请使用另一个 Apple 账户和专用密码。";
        Proceed.Content = "查找日历";
        Notice.Text = "";
        Account.Focus();
    }

    private void BackClick(object sender, RoutedEventArgs e)
    {
        Secret.Clear();
        Account.Clear();
        Credentials.Visibility = Visibility.Collapsed;
        Choices.Visibility = Forget.Visibility = Visibility.Visible;
        Proceed.Content = "读取所选日程";
        Intro.Text = RangeTip;
        Notice.Text = "";
    }

    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        if (editing || !Forget.IsEnabled) return;
        string? account = Accounts.SelectedIndex >= 0 ? managed[Accounts.SelectedIndex] :
            remembered.FirstOrDefault(a => Same(a, Account.Text));
        if (account == null && remembered.Count > 0)
        {
            Notice.Text = "请填写要忘记的原 Apple 账户，避免误删其他连接。";
            return;
        }
        try
        {
            if (saved != null && account != null && remembered.Contains(account))
                saved.SaveAccounts(saved.LoadAccounts().Where(l => !Same(l.Account, account)).ToArray());
            else if (saved != null && account == null && remembered.Count == 0) saved.ForgetICloud();
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Notice.Text = "未能移除本机连接，请检查目录权限后重试。";
            return;
        }
        if (account != null)
        {
            remembered.Remove(account);
            regions.Remove(account);
            client.Remove(account);
        }
        InvalidateSelection();
        ClearSkipDetails();
        clearRead();
        if (client.Accounts.Count > 0)
        {
            var remaining = client.Calendars;
            var ids = remaining.Select(c => c.Id).ToHashSet();
            ShowCalendars(remaining, new CalendarSelection(VisibleBooks().Where(b => ids.Contains(b.Id)),
                boundDefault != null && ids.Contains(boundDefault.Id) ? boundDefault : null));
            Notice.Text = "已断开所选账户。请重新读取其余日历。";
            return;
        }
        catalog = [];
        managed = [];
        Accounts.ItemsSource = null;
        Books.Children.Clear();
        SyncBookSelection();
        DefaultBook.ItemsSource = null;
        boundDefault = null;
        Track.IsChecked = false;
        Secret.Clear();
        Account.Text = remembered.FirstOrDefault() ?? "";
        Choices.Visibility = BackToBooks.Visibility = Visibility.Collapsed;
        Forget.Visibility = Retry.Visibility = remembered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Credentials.Visibility = Visibility.Visible;
        Intro.Text = "使用 Apple 账户和 App 专用密码连接。";
        Proceed.Content = "查找日历";
        Notice.Text = "已断开连接。已保存的日程副本不受影响。";
        Account.Focus();
    }

    private const string RangeTip = "读取过去 30 天至未来 180 天的日程。各账户分别记住选择。";

    private void ShowCalendars(IReadOnlyList<CloudCalendar> calendars, CalendarSelection? previous = null)
    {
        catalog = calendars;
        rebuilding = true;
        Confirm.IsChecked = false;
        Books.Children.Clear();
        var visible = previous?.Visible.Select(c => c.Id).ToHashSet();
        var last = Accounts.SelectedIndex < 0 ? null : managed[Accounts.SelectedIndex];
        var online = client.Accounts;
        managed = online.Concat(remembered.Except(online, StringComparer.OrdinalIgnoreCase)).ToArray();
        Accounts.ItemsSource = managed.Select((a, i) => i >= online.Count ? "未连接 · " + a :
            ConnectionControls.Label(i + 1, a) + (remembered.Contains(a) ? "" : "（仅本次）")).ToArray();
        Accounts.SelectedIndex = Math.Max(0, Array.IndexOf(managed, last));
        Height = Math.Min(MaxHeight, 690);
        Account.Clear();
        Credentials.Visibility = Retry.Visibility = Visibility.Collapsed;
        Choices.Visibility = Forget.Visibility = Visibility.Visible;
        Intro.Text = RangeTip;
        Proceed.Content = "读取所选日程";
        AccountChoices.Children.Clear();
        foreach (var group in calendars.GroupBy(c => c.AccessAccountId).Where(g => g.Key != null))
        {
            var name = group.First().AccountLabel ?? "iCloud";
            var account = new SelectAllBox { Tag = group.Key, Margin = new Thickness(0, 1, 16, 3) };
            System.Windows.Automation.AutomationProperties.SetName(account, "选择" + name + "的全部日历");
            account.SelectionRequested += selected => SelectCalendars(selected, group.Key);
            AccountChoices.Children.Add(account);
        }
        AccountChoices.Visibility = AccountChoices.Children.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var book in calendars)
        {
            var choice = ConnectionControls.Row(book, book.DisplayName, book.DisplayColor, book.CanWrite,
                visible?.Contains(book.Id) == true);
            choice.Checked += VisibilityChanged;
            choice.Unchecked += VisibilityChanged;
            Books.Children.Add(choice);
        }
        var candidates = calendars.Where(c => !c.HasDuplicateName && c.CanWrite).ToArray();
        DefaultBook.ItemsSource = candidates;
        DefaultBook.IsEnabled = candidates.Length > 0;
        DefaultBook.SelectedItem = previous is null ? CalendarSelection.SuggestDefault(calendars)
            : previous.ConfirmedDefault;
        Confirm.IsChecked = previous?.ConfirmedDefault is not null;
        rebuilding = false;
        SyncBookSelection();
        if (previous is not null) return;
        Notice.Text = DefaultBook.SelectedItem is null
            ? "请勾选要读取的日历。只读或同一账户内重名的日历不能设为默认。"
            : "已建议「工作」。确认前不会设为默认日历。";
    }

    private void DefaultChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rebuilding) InvalidateSelection();
        Confirm.IsChecked = false;
        Confirm.IsEnabled = DefaultBook.SelectedItem is CloudCalendar;
    }

    private CloudCalendar[] VisibleBooks() => Books.Children.OfType<CheckBox>().Where(b => b.IsChecked == true)
        .Select(b => (CloudCalendar)b.Tag).ToArray();

    private void SyncBookSelection()
    {
        if (!Inputs.IsEnabled) return; // Refresh again when the read finishes.
        var available = Books.Children.OfType<CheckBox>().Where(b => b.IsEnabled).ToArray();
        SelectAllBooks.UpdateSelection(available.Count(b => b.IsChecked == true), available.Length);
        foreach (SelectAllBox account in AccountChoices.Children)
        {
            var group = available.Where(b => ((CloudCalendar)b.Tag).AccessAccountId == (string)account.Tag).ToArray();
            account.UpdateSelection(group.Count(b => b.IsChecked == true), group.Length);
            account.Content = $"{((CloudCalendar?)group.FirstOrDefault()?.Tag)?.AccountLabel ?? "iCloud"} · {account.Content}";
        }
    }

    private void SelectCalendars(bool selected, string? account = null)
    {
        if (rebuilding || editing || !Inputs.IsEnabled || lifetime.IsCancellationRequested) return;
        var changes = Books.Children.OfType<CheckBox>().Where(b => b.IsEnabled && b.IsChecked != selected &&
            (account == null || ((CloudCalendar)b.Tag).AccessAccountId == account)).ToArray();
        if (changes.Length == 0) return;
        rebuilding = true;
        try { foreach (var box in changes) box.IsChecked = selected; }
        finally { rebuilding = false; }
        ApplyVisibilityChange(true, selected ? [] : changes.Select(b => ((CloudCalendar)b.Tag).Id).ToHashSet());
    }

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
        if (rebuilding) return;
        if (sender is CheckBox { Tag: CloudCalendar book } choice)
            ApplyVisibilityChange(true, choice.IsChecked == true ? [] : [book.Id]);
        else ApplyVisibilityChange(false, []);
    }

    private void ApplyVisibilityChange(bool changed, HashSet<string> hidden)
    {
        InvalidateSelection();
        if (changed)
        {
            SyncBookSelection();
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
        if (hidden.Count > 0)
            UpdateSelection(s => s with { Visible = s.Visible.Where(id => !hidden.Contains(id)).ToArray() }, revoking: true);
        else if (!changed && boundDefault == null)
            UpdateSelection(s => s with { DefaultId = null }, revoking: true);
    }

    private async Task ReadAsync(ICloudAccounts session, CancellationToken ct)
    {
        var visible = VisibleBooks();
        if (visible.Length == 0) throw new CalDavException("请先勾选要读取的日历。");
        var current = await session.DiscoverAsync(new CalendarSelection(visible, boundDefault), ct);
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

    private async Task ReadSelectionAsync(ICloudAccounts session, CalendarSelection selection, bool defaultLost,
        CancellationToken ct)
    {
        var today = DateTime.Today;
        var from = today.AddDays(-30);
        var until = today.AddDays(181);
        bool track = !trackingPending && Track.IsChecked == true && TrackedRead != null;
        var snapshot = await (track ? session.ReadForSyncAsync(selection, from, until, ct)
            : session.ReadAsync(selection, from, until, ct));
        ct.ThrowIfCancellationRequested();
        if (track)
        {
            if (VerifyPending != null) await VerifyPending(session, selection, snapshot, ct);
            ct.ThrowIfCancellationRequested();
            tracked = selection;
            TrackedRead!(selection, snapshot, DateOnly.FromDateTime(from), DateOnly.FromDateTime(until));
            browsing = null;
            files.Clear();
            Editor.Visibility = Visibility.Visible;
        }
        else
        {
            ResetEditor();
            browsing = selection;
            foreach (var row in snapshot.Events.Where(e => e.FileHandle != null)) files.Add(row.FileHandle!, row);
            onRead(snapshot, DateOnly.FromDateTime(from), DateOnly.FromDateTime(until));
        }
        EnablePolling();
        if (reconnect.Count == 0) Warnings?.Success("calendar:read");
        else Warnings?.Failed("calendar:read", "日历");
        var recurring = snapshot.Events.Count(e => e.Recurring);
        var status = selection.IsDefaultHidden ? "默认日历已隐藏。" : defaultLost ? "默认日历已失效，请重新确认。" : "";
        if (track)
        {
            status += "已加密保存。";
            if (!selection.Visible.Any(c => c.CanWrite)) status += "所选日历均为只读。";
            else if (selection.ConfirmedDefault == null || selection.IsDefaultHidden) status += "新建时请选择目标日历。";
        }
        else if (trackingPending) status += "请点「读取所选日程」启用本机保存。";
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
        PersistSelection(selection, track);
    }

    private void PersistSelection(CalendarSelection selection, bool track = true, bool strict = false) =>
        UpdateSelection(s => client.Accounts.Contains(s.Account, StringComparer.OrdinalIgnoreCase)
            ? s with
            {
                Visible = selection.Visible.Where(c => client.Owns(s.Account, c.Id)).Select(c => c.Id).ToArray(),
                DefaultId = selection.ConfirmedDefault is { } target && client.Owns(s.Account, target.Id) ? target.Id : null,
                Track = track
            }
            : selection.ConfirmedDefault == null ? s : s with { DefaultId = null }, strict: strict);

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

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) return;
        // The connection owner hides this window. Never leave credentials in the hidden form.
        Secret.Clear();
        ClearSkipDetails();
        if (Credentials.Visibility == Visibility.Visible && BackToBooks.Visibility == Visibility.Visible)
            BackClick(this, new RoutedEventArgs());
    }

    protected override void OnClosed(EventArgs e)
    {
        poll.Stop();
        review.Stop();
        waiting.Clear();
        ClearSkipDetails();
        tracked = null;
        lifetime.Cancel();
        lifetime.Dispose();
        client.Dispose();
        boundDefault = null;
        catalog = [];
        Secret.Clear();
        Account.Clear();
        base.OnClosed(e);
    }
}
