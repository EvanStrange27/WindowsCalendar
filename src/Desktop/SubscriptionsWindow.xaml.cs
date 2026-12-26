using System.Windows.Controls;
using System.Windows.Input;

namespace WindowsCalendar.Desktop;

internal partial class SubscriptionsWindow : Window
{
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
        Loaded += (_, _) => FeedName.Focus();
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
        if (!manager.Busy) Feeds.ItemsSource = rows;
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
        await manager.AddAsync(FeedName.Text, url);
        if (manager.Rows.Count > count)
        {
            FeedName.Clear();
            Scroll.ScrollToEnd();
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await manager.RefreshAsync();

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
