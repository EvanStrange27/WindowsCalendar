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
    private readonly CancellationTokenSource lifetime = new();
    private ICloudClient? client;
    private IReadOnlyList<CloudCalendar> catalog = [];
    private CloudCalendar? boundDefault;
    private CalendarSelection? tracked;
    private bool editing, rebuilding;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(2) };
    internal event Action<CalendarSelection, CalendarSnapshot, DateOnly, DateOnly>? TrackedRead;
    internal event Action<ICloudClient, CalendarSelection, EditorRequest>? EditorRequested;
    internal event Action? TrackingEnded;

    internal ICloudWindow(Action<CalendarSnapshot, DateOnly, DateOnly> onRead, Action clearRead,
        Func<string, string, bool, ICloudClient>? openSession = null)
    {
        this.onRead = onRead;
        this.clearRead = clearRead;
        this.openSession = openSession ?? ((account, password, region) => new ICloudClient(account, password, region));
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        Track.Checked += (_, _) => Notice.Text = "下一次读取会将所选日历的原件加密保存在本机。";
        Track.Unchecked += (_, _) =>
        {
            ResetEditor();
            Notice.Text = "后续只在内存中显示。已保存的本机副本不会自动删除。";
        };
        Watch.Checked += (_, _) => poll.Start();
        Watch.Unchecked += (_, _) => poll.Stop();
        poll.Tick += (_, _) => Poll();
        Loaded += (_, _) => Account.Focus();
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
        Inputs.IsEnabled = Proceed.IsEnabled = false;
        try { await action(client, tracked, lifetime.Token); }
        finally
        {
            editing = false;
            if (IsLoaded) Inputs.IsEnabled = Proceed.IsEnabled = true;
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

    private async void ProceedClick(object sender, RoutedEventArgs e)
    {
        if (editing || !Proceed.IsEnabled) return;
        var ct = lifetime.Token;
        Inputs.IsEnabled = Proceed.IsEnabled = false;
        Notice.Foreground = Brushes.Black;
        try
        {
            if (client is null) await ConnectAsync(ct);
            else await ReadAsync(client, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            ResetEditor();
            clearRead();
            Notice.Foreground = new SolidColorBrush(Color.FromRgb(255, 56, 60));
            Notice.Text = error is CalDavException ? error.Message : "未能读取 iCloud 日历，请稍后重试。";
        }
        finally
        {
            if (!ct.IsCancellationRequested) Inputs.IsEnabled = Proceed.IsEnabled = true;
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        // A new session may belong to a different account. Drop the previous projection first.
        clearRead();
        Notice.Text = "正在查找日历…";
        ICloudClient session;
        try { session = openSession(Account.Text, Secret.Password, Mainland.IsChecked == true); }
        finally { Secret.Clear(); }
        IReadOnlyList<CloudCalendar> calendars;
        try
        {
            calendars = await session.DiscoverAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (calendars.Count == 0) throw new CalDavException("没有找到支持日程的日历。");
        }
        catch
        {
            session.Dispose();
            throw;
        }
        client = session;
        ShowCalendars(calendars);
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
        if (previous == null) Height = Math.Min(MaxHeight, 640);
        Intro.Text = "读取过去 30 天至未来 180 天的日程。默认仅在内存中显示。";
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
        if (changed) clearRead();
        Notice.Foreground = Brushes.Black;
        var visible = VisibleBooks();
        if (visible.Length == 0)
        {
            Notice.Text = "未选择日历，桌面不显示日程。";
            return;
        }
        var status = boundDefault is null ? "未绑定默认日历。"
            : new CalendarSelection(visible, boundDefault).IsDefaultHidden
                ? "默认日历已隐藏。"
                : "已确认默认日历，仅在本次连接中生效。";
        Notice.Text = status + (changed ? "请读取所选日程。" : "");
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
        string defaultNotice = "";
        if (boundDefault != null)
        {
            try { target = new CalendarSelection([], boundDefault).Rebind(current).ConfirmedDefault; }
            catch (CalDavException) { defaultNotice = "默认日历已失效，请重新确认。"; }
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
        Notice.Text = $"已读取 {snapshot.Events.Count} 条日程。" +
            (selection.IsDefaultHidden ? "默认日历已隐藏。" : defaultNotice) +
            (track ? "已加密保存。新增需确认可见的默认日历。" : "") +
            SkippedSummary(snapshot);
    }

    private static string SkippedSummary(CalendarSnapshot snapshot)
    {
        if (snapshot.UnsupportedCount == 0) return "";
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
