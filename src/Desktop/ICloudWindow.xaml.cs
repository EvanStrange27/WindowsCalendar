using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;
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

    internal ICloudWindow(Action<CalendarSnapshot, DateOnly, DateOnly> onRead, Action clearRead,
        Func<string, string, bool, ICloudClient>? openSession = null)
    {
        this.onRead = onRead;
        this.clearRead = clearRead;
        this.openSession = openSession ?? ((account, password, region) => new ICloudClient(account, password, region));
        InitializeComponent();
        Loaded += (_, _) => Account.Focus();
    }

    private async void ProceedClick(object sender, RoutedEventArgs e)
    {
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
        Confirm.IsChecked = false;
        Books.Children.Clear();
        var visible = previous?.Visible.Select(c => c.Id).ToHashSet();
        Account.Clear();
        Credentials.Visibility = Visibility.Collapsed;
        Choices.Visibility = Visibility.Visible;
        Intro.Text = "读取过去 30 天至未来 180 天的普通日程，仅在本机内存中显示。";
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
        if (previous is not null) return;
        Notice.Text = DefaultBook.SelectedItem is null
            ? "请勾选要读取的日历。只读或同名日历不能设为默认。"
            : "已建议「工作」。确认前不会设为默认日历。";
    }

    private void DefaultChanged(object sender, SelectionChangedEventArgs e)
    {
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
        var snapshot = await session.ReadAsync(selection, from, until, ct);
        ct.ThrowIfCancellationRequested();
        onRead(snapshot, DateOnly.FromDateTime(from), DateOnly.FromDateTime(until));
        Notice.Text = $"已读取 {snapshot.Events.Count} 条日程。" +
            (selection.IsDefaultHidden ? "默认日历已隐藏。" : defaultNotice) +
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
