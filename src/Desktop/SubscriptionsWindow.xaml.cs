using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using WindowsCalendar.ICloud;
using Forms = System.Windows.Forms;

namespace WindowsCalendar.Desktop;

internal partial class SubscriptionsWindow : Window
{
    private sealed record RegionChoice(AppleHolidayCalendar Calendar, SubscriptionRow? Current)
    {
        public string Label => Calendar.Code == "us_en" ? "美国 US" : Calendar.Region;
        public bool Available => Current?.Enabled != true;
        public string Color => Current?.Color ?? Calendar.Color;
        public string Action => Current == null ? "＋订阅" : Available ? "显示" : "已订阅";
        public string Description => $"{Label}节假日 · {Action}";
    }

    private readonly SubscriptionManager manager;
    private SubscriptionRow? removing;

    internal SubscriptionsWindow(SubscriptionManager manager)
    {
        this.manager = manager;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        FeedName.TextChanged += (_, _) => UpdateAdd();
        FeedAddress.PasswordChanged += (_, _) => UpdateAdd();
        SelectAllSubscriptions.SelectionRequested += async selected =>
        {
            if (manager.CanModify && removing == null) await manager.SetAllEnabledAsync(selected);
        };
        Closed += (_, _) =>
        {
            manager.Changed -= Render;
            FeedAddress.Clear();
        };
        manager.Changed += Render;
        Render();
    }

    private void Render()
    {
        var rows = manager.Rows;
        if (!manager.Busy)
        {
            Feeds.ItemsSource = rows;
            var choices = AppleHolidayCalendar.Catalog.Select(c =>
                new RegionChoice(c, rows.FirstOrDefault(r => r.Holidays == c))).ToArray();
            Favorites.ItemsSource = choices[..2];
            Regions.ItemsSource = choices[2..];
        }
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Inputs.IsEnabled = manager.CanModify && removing == null;
        int selected = rows.Count(row => row.Enabled);
        SelectAllSubscriptions.UpdateSelection(selected, rows.Count);
        RefreshAll.IsEnabled = manager.CanModify && selected > 0;
        Confirm.IsEnabled = manager.CanModify;
        Notice.Text = manager.Busy ? "正在读取订阅…" : manager.Message;
        Notice.Visibility = Notice.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Actions.Visibility = removing == null ? Visibility.Visible : Visibility.Collapsed;
        Confirmation.Visibility = removing == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateAdd();
    }

    private void UpdateAdd()
    {
        using var secret = FeedAddress.SecurePassword;
        Add.IsEnabled = !string.IsNullOrWhiteSpace(FeedName.Text) && secret.Length > 0;
    }

    private async void AddClick(object sender, RoutedEventArgs e)
    {
        if (!Add.IsEnabled) return;
        var count = manager.Rows.Count;
        var url = FeedAddress.Password;
        FeedAddress.Clear();
        await manager.AddAsync(FeedName.Text, url, DefaultProxy.IsChecked == true, DefaultProxyDns.IsChecked == true);
        if (manager.Rows.Count > count)
        {
            FeedName.Clear();
            Feeds.BringIntoView();
        }
    }

    private void MoreClick(object sender, RoutedEventArgs e) => ShowRegions(Regions.Visibility != Visibility.Visible);

    private void ShowRegions(bool expand)
    {
        Regions.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        More.Content = expand ? "收起地区 ︿" : "更多地区 ﹀";
    }

    private async void SubscribeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RegionChoice { Available: true } choice }) return;
        await manager.SubscribeAsync(choice.Calendar, DefaultProxy.IsChecked == true, DefaultProxyDns.IsChecked == true);
        if (manager.Rows.Any(r => r.Holidays == choice.Calendar && r.Enabled))
        {
            ShowRegions(false);
            Scroll.ScrollToTop();
        }
    }

    private async void SolarTermsClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: SubscriptionRow row } box)
            await manager.ShowSolarTermsAsync(row.Id, box.IsChecked == true);
    }

    private void ColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SubscriptionRow row, Tag: string tag } button ||
            !Enum.TryParse<SubscriptionColor>(tag, out var target)) return;
        var menu = ColorMenu(row, target);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    internal ContextMenu ColorMenu(SubscriptionRow row, SubscriptionColor target)
    {
        var current = target switch
        {
            SubscriptionColor.DayOff => row.DayOffColor,
            SubscriptionColor.Workday => row.WorkdayColor,
            _ => row.Color
        };
        var menu = new ContextMenu();
        foreach (var (name, color) in new[] { ("红色", "#E43848"), ("橙色", "#E87B14"), ("黄色", "#D69C00"),
            ("绿色", "#168750"), ("青色", "#00898A"), ("蓝色", "#007AFF"), ("紫色", "#AF52DE"),
            ("粉色", "#E05286"), ("灰色", "#70717A") })
        {
            var item = new MenuItem
            {
                Header = name, InputGestureText = string.Equals(color, current, StringComparison.OrdinalIgnoreCase) ? "✓" : "",
                Icon = new Border { Width = 12, Height = 12, CornerRadius = new(6), Background = Widgets.Palette.Color(color) }
            };
            item.Click += async (_, _) => await manager.SetColorAsync(row.Id, target, color);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var custom = new MenuItem { Header = "自定义颜色…" };
        custom.Click += async (_, _) =>
        {
            using var dialog = new Forms.ColorDialog
            {
                FullOpen = true, Color = System.Drawing.ColorTranslator.FromHtml(current)
            };
            if (dialog.ShowDialog(new DialogOwner(this)) != Forms.DialogResult.OK) return;
            var c = dialog.Color;
            await manager.SetColorAsync(row.Id, target, $"#{c.R:X2}{c.G:X2}{c.B:X2}");
        };
        menu.Items.Add(custom);
        var reset = new MenuItem { Header = "恢复默认颜色" };
        reset.Click += async (_, _) => await manager.SetColorAsync(row.Id, target, null);
        menu.Items.Add(reset);
        return menu;
    }

    private sealed class DialogOwner(Window window) : Forms.IWin32Window
    {
        public IntPtr Handle => new WindowInteropHelper(window).Handle;
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await manager.RefreshAsync();

    private async void IntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: SubscriptionRow row, SelectedItem: RefreshPeriod period } &&
            period.Hours != row.RefreshHours && manager.CanModify && removing == null)
            await manager.SetIntervalAsync(row.Id, period.Hours);
    }

    private async void ProxyClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: SubscriptionRow row } box)
            await manager.SetProxyAsync(row.Id, box.IsChecked == true, row.ResolveAtProxy);
    }

    private async void ProxyDnsClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: SubscriptionRow { UseSystemProxy: true } row } box)
            await manager.SetProxyAsync(row.Id, true, box.IsChecked == true);
    }

    private async void ToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: SubscriptionRow row } box)
            await manager.SetEnabledAsync(row.Id, box.IsChecked == true);
    }

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SubscriptionRow row }) return;
        removing = row;
        Question.Text = $"从本机移除「{row.Name}」的订阅？原日历不受影响。";
        Render();
        Keep.Focus();
    }

    private void KeepClick(object sender, RoutedEventArgs e)
    {
        removing = null;
        Render();
    }

    private void ConfirmClick(object sender, RoutedEventArgs e)
    {
        if (removing == null || !manager.CanModify) return;
        var id = removing.Id;
        removing = null;
        manager.Remove(id);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (removing != null) KeepClick(sender, e);
            else Close();
        }
        else if (e.Key == Key.F5 && removing == null && RefreshAll.IsEnabled)
        {
            e.Handled = true;
            await manager.RefreshAsync();
        }
    }
}
