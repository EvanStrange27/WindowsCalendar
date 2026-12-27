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
    private ReminderAccount Current => reminders.Account(Region.SelectedIndex == 0 ? "CN" : "US");

    internal ReminderAccountsWindow(ReminderManager reminders, Func<string, bool>? available = null)
    {
        this.reminders = reminders;
        canImport = available ?? (r => PyiCloudClient.ProbeFile(r) != null);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        var installer = Path.Combine(AppContext.BaseDirectory, "Reminders", "Install.ps1");
        InstallCommand.Text = $"pwsh -NoProfile -File '{installer.Replace("'", "''")}'";
        Region.SelectionChanged += (_, _) => { ClearLogin(); error = null; displayed = null; Render(); };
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
            if (MessageBox.Show(this, $"忘记「{Current.Name}」的本机连接和本机分区？iCloud 数据及验证工具的登录将保留。",
                    "iCloud 提醒事项", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            Run(() => { reminders.Forget(Current); return Task.CompletedTask; });
        };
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
        Credentials.IsExpanded = false;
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

    private void Render()
    {
        if (closing.IsCancellationRequested) return;
        var a = Current;
        var busy = running || a.Busy;
        var batch = a.Batch;
        var saved = reminders.Saved(a);
        Region.IsEnabled = !running;
        SignIn.IsEnabled = Selection.IsEnabled = SavedButtons.IsEnabled = !busy;
        Working.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignIn.Visibility = reminders.Installed ? Visibility.Visible : Visibility.Collapsed;
        Installation.Visibility = reminders.Installed ? Visibility.Collapsed : Visibility.Visible;
        var canAdopt = canImport(a.Region);
        Adopt.Visibility = ImportNote.Visibility = canAdopt ? Visibility.Visible : Visibility.Collapsed;
        if (!canAdopt && !saved) Credentials.IsExpanded = true;
        Summary.Text = busy ? a.Writing ? "正在保存并读回…" : "正在连接或读取…" :
            batch != null ? $"{(batch.Backend == "cloudkit" ? "新版 · CloudKit" : "旧版 · 只读")}    {batch.Lists.Length} 个清单，{batch.Tasks.Length} 项\n" +
                $"上次读取 {a.LastRead?.LocalDateTime:M/d HH:mm}" + (a.Live ? "" : "  ·  暂停编辑和共享") :
            saved ? "已保存登录，尚未读取。" : "尚未连接";
        Problem.Text = (error ?? a.Error) is { } code ? ReminderInfo.Message(code) : "";
        Problem.Visibility = Problem.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Selection.Visibility = batch == null ? Visibility.Collapsed : Visibility.Visible;
        SavedButtons.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        Reload.IsEnabled = a.Saved != null && reminders.Installed;
        if (batch == displayed) return;
        var previous = displayed;
        displayed = batch;
        var proposed = Lists.Children.OfType<CheckBox>().ToDictionary(c => (string)c.Tag, c => c.IsChecked);
        Lists.Children.Clear();
        if (batch == null) return;
        if (previous == null) AutoRefresh.IsChecked = a.Saved!.Refresh;
        foreach (var list in batch.Lists)
        {
            var label = a.Label(list);
            Lists.Children.Add(new CheckBox
            {
                Tag = list.Id, Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 330 },
                IsChecked = previous != null && proposed.TryGetValue(list.Id, out var proposedValue) ? proposedValue : a.Visible(list.Id),
                Margin = new(0, 5, 0, 1)
            });
        }
    }
}
