using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class ReminderAccountsWindow : Window
{
    private readonly ReminderManager reminders;
    private readonly CancellationTokenSource closing = new();
    private readonly Func<string, bool> canImport;
    private bool running;
    private string? error;
    private ReminderBatch? displayed;
    private (ReminderAccount Account, int Number, string? Login)[] order = [];
    private int displayedNumber;
    private bool displayedLive;
    private bool rendering;
    private ReminderAccount Current => order[Math.Max(0, Region.SelectedIndex)].Account;

    internal ReminderAccountsWindow(ReminderManager reminders, Func<string, bool>? available = null)
    {
        this.reminders = reminders;
        canImport = available ?? (r => PyiCloudClient.ProbeFile(r) != null);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        var installer = Path.Combine(AppContext.BaseDirectory, "Reminders", "Install.ps1");
        InstallCommand.Text = $"pwsh -NoProfile -File '{installer.Replace("'", "''")}'";
        BindAccounts(null);
        Region.SelectionChanged += (_, _) =>
        {
            if (rendering || Region.SelectedIndex < 0) return;
            ClearLogin();
            error = null;
            displayed = null;
            Scroll.ScrollToTop();
            Render();
        };
        Dismiss.Click += (_, _) => Close();
        SelectAllLists.SelectionRequested += selected =>
        {
            foreach (var choice in Lists.Children.OfType<CheckBox>()) choice.IsChecked = selected;
            ShowCount();
        };
        UseCalendar.Click += (_, _) => Run(() => reminders.EnableEditingAsync(Current, null, closing.Token));
        Enable.Click += (_, _) => Run(() =>
        {
            string password = AppPassword.Password.Trim();
            AppPassword.Clear();
            return reminders.EnableEditingAsync(Current, password, closing.Token);
        });
        Detect.Click += (_, _) => Render();
        Adopt.Click += (_, _) => Run(() =>
            reminders.ConnectAsync(PyiCloudClient.Import(Current.Region), null, closing.Token));
        Reload.Click += (_, _) => Run(() => reminders.RefreshAsync(Current, closing.Token));
        Connect.Click += (_, _) => Run(() =>
        {
            var login = new ReminderLogin(LoginName.Text.Trim(), Secret.Password);
            LoginName.Clear();
            Secret.Clear();
            if (login.User.Length == 0 || login.Password.Length == 0) throw new ReminderException("input");
            return reminders.ConnectAsync(new("login", Current.Region, Login: login), Challenge, closing.Token);
        });
        Apply.Click += (_, _) => Run(() =>
        {
            var visible = Lists.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
                .Select(c => (string)c.Tag).ToArray();
            reminders.Select(Current, visible, AutoRefresh.IsChecked == true);
            return Task.CompletedTask;
        });
        Forget.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"忘记「{Current.Name}」的提醒事项连接和本机分区？日历连接、iCloud 数据和验证工具的登录不受影响。",
                    "iCloud 提醒事项", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            Run(() => { reminders.Forget(Current); return Task.CompletedTask; });
        };
        Activated += (_, _) => Render();
        reminders.StatusChanged += Render;
        Closed += (_, _) =>
        {
            reminders.StatusChanged -= Render;
            closing.Cancel();
            closing.Dispose();
            ClearLogin();
        };
        Render();
    }

    private void ClearLogin()
    {
        LoginName.Clear();
        Secret.Clear();
        AppPassword.Clear();
        DavCredentials.IsExpanded = Credentials.IsExpanded = false;
    }

    private async void Run(Func<Task> work)
    {
        if (running || !reminders.Active) return;
        running = true;
        error = null;
        Render();
        try
        {
            await work();
            ClearLogin();
            displayed = null;
        }
        catch (OperationCanceledException) { }
        catch (ReminderException ex) { error = ex.Code; }
        catch (Exception ex) when (App.IsStorageError(ex)) { error = "storage"; }
        finally { running = false; Render(); }
    }

    private string? Challenge(bool sms)
    {
        var input = new PasswordBox { MaxLength = 6, FontSize = 20, Padding = new(6), Margin = new(0, 12, 0, 12) };
        var ok = new Button { Content = "验证", IsDefault = true, Padding = new(12, 6, 12, 6) };
        var pane = new StackPanel { Margin = new Thickness(20) };
        pane.Children.Add(new TextBlock { Text = sms ? "请输入短信中的六位验证码。" : "请输入受信任设备显示的六位验证码。" });
        pane.Children.Add(input);
        pane.Children.Add(ok);
        var window = new Window
        {
            Owner = this, Title = "Apple 双重认证", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 340, SizeToContent = SizeToContent.Height, Content = pane, ResizeMode = ResizeMode.NoResize
        };
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => input.Focus();
        var result = window.ShowDialog() == true ? input.Password : null;
        input.Clear();
        return result;
    }

    private void BindAccounts(ReminderAccount? active)
    {
        var updated = reminders.DisplayOrder();
        var names = updated.Select(pair => pair.Login != null ? ConnectionControls.Label(pair.Number, pair.Login) :
            (pair.Account.Saved != null ? "已保存 · " : "未连接 · ") + pair.Account.Name).ToArray();
        if (names.SequenceEqual(Region.Items.Cast<string>()) && order.SequenceEqual(updated)) return;
        rendering = true;
        order = updated;
        Region.ItemsSource = names;
        Region.SelectedIndex = Math.Max(0, Array.FindIndex(order, pair => pair.Account == active));
        rendering = false;
    }

    private void ShowCount()
    {
        var checks = Lists.Children.OfType<CheckBox>().ToArray();
        SelectAllLists.UpdateSelection(checks.Count(c => c.IsChecked == true), checks.Length);
    }

    private void Render()
    {
        if (closing.IsCancellationRequested) return;
        var a = Current;
        BindAccounts(a);
        bool busy = running || a.Busy;
        var batch = a.Batch;
        bool saved = reminders.Saved(a);
        Region.IsEnabled = !running;
        SignIn.IsEnabled = Selection.IsEnabled = Forget.IsEnabled = Legacy.IsEnabled = !busy;
        Apply.IsEnabled = !busy && a.Live;
        Working.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignIn.Visibility = reminders.Installed ? Visibility.Visible : Visibility.Collapsed;
        Installation.Visibility = reminders.Installed ? Visibility.Collapsed : Visibility.Visible;
        bool canAdopt = canImport(a.Region) && !a.Live;
        Adopt.Visibility = ImportNote.Visibility = canAdopt ? Visibility.Visible : Visibility.Collapsed;
        Credentials.Header = a.Live ? "重新登录 Apple 账户" : "使用 Apple 账户登录";
        if (!canAdopt && !saved) Credentials.IsExpanded = true;
        string mode = batch?.Backend switch
        {
            "cloudkit" => "CloudKit",
            "caldav" => "CalDAV",
            "legacy" => "旧版 · 只读",
            _ => ""
        };
        Badge.Text = a.Name + (mode.Length == 0 ? "" : " · " + mode);
        Summary.Text = busy ? a.Writing ? "正在保存并读回…" : "正在连接或读取…" :
            batch != null ? $"{mode}  ·  {batch.Lists.Length} 个清单，{batch.Tasks.Length} 项  ·  " +
                $"上次读取 {a.LastRead?.LocalDateTime:M/d HH:mm}" + (a.Live ? "" : "  ·  暂停编辑和共享") :
            saved ? "已保存登录，尚未读取。" : "尚未连接";
        Problem.Text = (error ?? a.Error ?? a.DavIssue) is { } code ? ReminderInfo.Message(code) : "";
        Problem.Visibility = Problem.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Selection.Visibility = Apply.Visibility = batch == null ? Visibility.Collapsed : Visibility.Visible;
        Forget.Visibility = Reload.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        Reload.IsEnabled = !busy && a.Saved != null && reminders.Installed;
        bool old = batch?.Backend is "legacy" or "caldav";
        Legacy.Visibility = old && a.Live ? Visibility.Visible : Visibility.Collapsed;
        bool enabled = batch?.Backend == "caldav" && batch.Lists.Any(l => l.Writable);
        bool matching = old && !enabled && reminders.CanUseCalendarLogin(a);
        UseCalendar.Visibility = matching ? Visibility.Visible : Visibility.Collapsed;
        DavCredentials.Header = enabled ? "更新 App 专用密码" : "使用 App 专用密码";
        DavHint.Text = enabled ? "已启用 CalDAV 编辑。App 专用密码单独加密保存，忘记日历连接不会影响这里。" :
            matching ? "可以导入同名日历账户的 App 专用密码。验证成功后单独加密保存，两项连接可分别移除。" :
            "使用这个 Apple 账户的 App 专用密码验证私人清单的写入权限。验证成功后单独加密保存。";
        var number = order[Region.SelectedIndex].Number;
        if (batch == displayed && batch != null && number == displayedNumber && displayedLive == a.Live) return;
        displayedNumber = number;
        displayedLive = a.Live;
        var previous = displayed;
        displayed = batch;
        var proposed = Lists.Children.OfType<CheckBox>().ToDictionary(c => (string)c.Tag, c => c.IsChecked);
        Lists.Children.Clear();
        if (batch == null) return;
        if (previous == null) AutoRefresh.IsChecked = a.Saved!.Refresh;
        foreach (var list in batch.Lists)
        {
            var label = ConnectionControls.Label(number, a.ListName(list));
            bool selected = previous != null && proposed.TryGetValue(list.Id, out var proposedValue)
                ? proposedValue == true : a.Visible(list.Id);
            var choice = ConnectionControls.Row(list.Id, label, list.Color, a.Live && list.Writable, selected);
            choice.Click += (_, _) => ShowCount();
            Lists.Children.Add(choice);
        }
        ShowCount();
    }
}
