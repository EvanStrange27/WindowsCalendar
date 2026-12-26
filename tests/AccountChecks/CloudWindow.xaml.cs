using System.Windows;
using WindowsCalendar.ICloud;

namespace AccountChecks;

internal partial class CloudWindow : Window
{
    private readonly Receipt<EventRecord> file;
    private readonly FakeServer? fixture;
    private readonly CancellationTokenSource lifetime = new();
    private CalendarCheck? session;
    private EventStatus? current;

    internal CloudWindow(Receipt<EventRecord> file, FakeServer? fixture = null)
    {
        this.file = file;
        this.fixture = fixture;
        InitializeComponent();
        Loaded += (_, _) => Account.Focus();
    }

    private async void ConnectClick(object sender, RoutedEventArgs e) => await Run(async ct =>
    {
        CalendarCheck pending;
        try { pending = new CalendarCheck(file, Account.Text, Password.Password, China.IsChecked == true, fixture); }
        finally { Password.Clear(); }
        try
        {
            var record = await pending.PrepareAsync(ct);
            ct.ThrowIfCancellationRequested();
            session = pending;
            Account.Clear();
            Login.Visibility = Visibility.Collapsed;
            Commands.Visibility = Visibility.Visible;
            EventTitle.Text = record.Title;
            Time.Text = record.Start.LocalDateTime.ToString("M 月 d 日 HH:mm");
            Notice.Text = record.Stage == EventStage.Prepared ? "已核对唯一可写的「工作」日历，尚未创建。"
                : "检测到本机回执，请只读核对原日程。";
        }
        catch { pending.Dispose(); throw; }
    });

    private async void CreateClick(object sender, RoutedEventArgs e) =>
        await Run(async ct => ShowResult(await session!.CreateAsync(ct)));
    private async void InspectClick(object sender, RoutedEventArgs e) =>
        await Run(async ct => ShowResult(await session!.InspectAsync(ct)));
    private async void ChangeClick(object sender, RoutedEventArgs e) =>
        await Run(async ct => ShowResult(await session!.AddLocationAsync(current!, ct)));

    private void ShowResult(EventStatus result)
    {
        current = result;
        Time.Text = $"{result.Start.LocalDateTime:M 月 d 日 HH:mm} – {result.End.LocalDateTime:HH:mm}";
        Notice.Text = result.Record.Stage == EventStage.Conflict ? "曾发生版本冲突，已停用写入。" :
            result.HasLocation ? "已读回同一条日程及测试地点。" : "已读回同一条日程。可在手机上改期后再次核对。";
    }

    private async Task Run(Func<CancellationToken, Task> operation)
    {
        if (!Form.IsEnabled) return;
        Form.IsEnabled = false;
        Notice.Text = "正在核对 iCloud…";
        try { await operation(lifetime.Token); }
        catch (Exception error)
        {
            current = null;
            Notice.Text = error is GuardFailure or CalDavException ? error.Message : "未确认结果。请核对连接后只读检查。";
        }
        finally
        {
            if (!lifetime.IsCancellationRequested)
            {
                Create.IsEnabled = Inspect.IsEnabled = Change.IsEnabled = false;
                try
                {
                    if (session != null && file.Read() is { } record)
                    {
                        Create.IsEnabled = record.Stage == EventStage.Prepared;
                        Inspect.IsEnabled = !Create.IsEnabled;
                        Change.IsEnabled = record.Stage == EventStage.Created && current is { HasLocation: false };
                    }
                }
                catch { Notice.Text = "无法核对本机回执，已停止写入。"; }
                Form.IsEnabled = true;
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        session?.Dispose();
        Account.Clear();
        Password.Clear();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
