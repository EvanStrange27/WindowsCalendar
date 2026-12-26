using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.OutlookTasks;

namespace WindowsCalendar.Desktop;

internal partial class OutlookWindow : Window
{
    private readonly Action<IReadOnlyList<OutlookTask>, string> onRead;
    private readonly OutlookTaskReader reader;
    private OutlookTaskReader? activated;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool busy;

    public OutlookWindow(OutlookTaskReader reader, Action<IReadOnlyList<OutlookTask>, string> onRead)
    {
        this.reader = reader;
        this.onRead = onRead;
        InitializeComponent();
    }

    private async void Discover(object sender, RoutedEventArgs e)
    {
        Loaded -= Discover;
        await QueryAsync(null);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ReadButton.IsEnabled = false;
        ReadButton.Content = "读取待办";
        if (busy || Folders.SelectedItem is not OutlookTaskFolder folder) return;
        if (Folders.Items.Cast<OutlookTaskFolder>().Count(f => f.DisplayName == folder.DisplayName) > 1)
        {
            Status.Text = "有多个账户和清单显示为同一名称，请先在 Outlook 中区分后再刷新。";
            return;
        }
        ReadButton.IsEnabled = true;
        Status.Text = "点击「读取待办」后，桌面将显示所选清单。内容只保留在本次运行的内存中。";
    }

    private async void Read(object sender, RoutedEventArgs e)
    {
        if (Folders.SelectedItem is OutlookTaskFolder folder && ReadButton.IsEnabled)
            await QueryAsync(folder);
    }

    private async Task QueryAsync(OutlookTaskFolder? folder)
    {
        if (closed || busy) return;
        busy = true;
        RefreshButton.IsEnabled = Folders.IsEnabled = ReadButton.IsEnabled = false;
        if (folder == null) Folders.ItemsSource = null;
        Status.Text = folder == null ? "正在查找经典 Outlook 的任务清单…" : "正在读取所选清单…";
        try
        {
            var current = Activation.IsChecked == true ? activated ??= new OutlookTaskReader(true) : reader;
            var result = await (folder == null ? current.DiscoverAsync(lifetime.Token) : current.ReadAsync(folder, lifetime.Token));
            if (closed) return;
            if (result.State == OutlookState.NotRegistered) Activation.Visibility = Visibility.Visible;
            Status.Text = result.Message;
            if (folder == null)
            {
                Folders.ItemsSource = result.Folders;
                Folders.SelectedIndex = -1;
            }
            else if (result.State is OutlookState.TasksFound or OutlookState.Empty)
            {
                var label = folder.Name + (result.IsOffline ? "（离线）" : "") + (result.IsPartial ? "（部分）" : "");
                onRead(result.Tasks, label);
                ReadButton.Content = "重新读取";
            }
            else if (result.State == OutlookState.FolderChanged)
            {
                Folders.ItemsSource = null;
                Status.Text = "原清单已变化，请刷新清单后重新选择。";
            }
        }
        catch (OperationCanceledException) when (closed) { }
        finally
        {
            busy = false;
            if (!closed)
            {
                RefreshButton.IsEnabled = Folders.IsEnabled = true;
                ReadButton.IsEnabled = Folders.SelectedItem != null;
            }
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        lifetime.Cancel();
        activated?.Dispose();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
