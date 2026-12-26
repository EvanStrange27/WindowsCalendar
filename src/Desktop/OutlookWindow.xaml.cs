using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.OutlookTasks;

namespace WindowsCalendar.Desktop;

internal partial class OutlookWindow : Window
{
    private readonly Action<OutlookTaskFolder, OutlookSnapshot, bool> onRead;
    private readonly Action clear;
    private readonly OutlookTaskReader reader;
    private readonly SavedConnections? saved;
    private SavedOutlook? remembered;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool busy;
    private bool editing;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer retry = new();
    private int startupRetries;
    private OutlookTaskReader? verified;
    internal event Action<OutlookTaskReader, OutlookTaskFolder, EditorRequest>? EditorRequested;
    internal event Action<string?>? RestoreHint;

    public OutlookWindow(OutlookTaskReader reader, Action<OutlookTaskFolder, OutlookSnapshot, bool> onRead,
        Action clear, SavedConnections? saved = null, TimeSpan? retryInterval = null)
    {
        this.reader = reader;
        this.onRead = onRead;
        this.clear = clear;
        this.saved = saved;
        InitializeComponent();
        if (saved == null) Reconnect.Visibility = Visibility.Collapsed;
        else if (saved.HasOutlook) Forget.Visibility = Visibility.Visible;
        Remember.Checked += (_, _) => Status.Text = "下次读取成功后将记住所选清单。";
        Remember.Unchecked += (_, _) => ForgetSelection();
        Track.Checked += (_, _) => Status.Text = "下一次完整在线读取将加密保存所选清单。不会自动开启写入。";
        Track.Unchecked += (_, _) =>
        {
            ResetEditor();
            Status.Text = "后续读取仅保留在内存中。原有本机副本不会被删除。";
            if (!busy && Folders.SelectedItem is OutlookTaskFolder folder && remembered?.Identity == folder.Identity)
                SaveSelection(folder, false);
        };
        Watch.Checked += (_, _) => poll.Start();
        Watch.Unchecked += (_, _) => poll.Stop();
        poll.Tick += (_, _) => Poll();
        retry.Interval = retryInterval ?? TimeSpan.FromSeconds(15);
        retry.Tick += async (_, _) =>
        {
            retry.Stop();
            if (!Folders.HasItems && (IsVisible || saved?.HasOutlook == true))
                await RestoreAsync();
        };
    }

    internal async void Poll()
    {
        if (closed || busy || editing || verified == null || Watch.IsChecked != true || Track.IsChecked != true ||
            Folders.SelectedItem is not OutlookTaskFolder folder) return;
        await QueryAsync(folder);
    }

    internal async Task UseVerified(Func<OutlookTaskReader, OutlookTaskFolder, CancellationToken, Task> action)
    {
        if (closed || busy || editing || verified == null || Track.IsChecked != true ||
            Folders.SelectedItem is not OutlookTaskFolder folder) throw new ChangeRejected("BUSY");
        editing = true;
        IsEnabled = false;
        try { await action(verified, folder, lifetime.Token); }
        finally
        {
            editing = false;
            if (!closed) IsEnabled = true;
        }
    }

    private void ResetEditor(bool stop = true)
    {
        verified = null;
        Editor.Visibility = Visibility.Collapsed;
        Watch.Visibility = Visibility.Collapsed;
        if (stop) Watch.IsChecked = false;
    }

    private void OpenEditor(object sender, RoutedEventArgs e) => TryOpenEditor(new());

    internal bool TryOpenEditor(EditorRequest request)
    {
        if (closed || busy || editing || verified == null || Track.IsChecked != true || EditorRequested == null ||
            Folders.SelectedItem is not OutlookTaskFolder folder) return false;
        var verifiedReader = verified;
        editing = true;
        try { EditorRequested(verifiedReader, folder, request); return true; }
        catch (ChangeRejected)
        {
            ResetEditor();
            Status.Text = "来源需要重新核对，请再次读取所选清单。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            ResetEditor();
            Status.Text = "本机副本暂时不可用，请检查目录和磁盘空间。";
        }
        finally { editing = false; }
        return false;
    }

    private async void Discover(object sender, RoutedEventArgs e) => await RestoreAsync();

    internal async Task<OutlookState?> RestoreAsync()
    {
        // The desktop can reconnect before the user first shows the picker.
        Loaded -= Discover;
        retry.Stop();
        var result = await QueryAsync(null);
        if (closed) return null;
        // Windows can start the widget first. Wait for a classic window, and allow
        // a few retries while its account is loading. Never retry a lost identity.
        if (result == OutlookState.NotRunning) startupRetries = 0;
        bool starting = result is OutlookState.Busy or OutlookState.NotRegistered
            or OutlookState.NotConfigured or OutlookState.Unavailable;
        if (starting) startupRetries++;
        if (!Folders.HasItems && (result == OutlookState.NotRunning || starting && startupRetries <= 3))
        {
            if (result == OutlookState.NotRunning)
                Status.Text = "等待已登录的经典 Outlook。请从开始菜单打开经典版，加载后会自动连接。新版 Outlook 不支持本地任务接口。";
            retry.Start();
            if (!IsVisible) RestoreHint?.Invoke("等待经典 Outlook 就绪后自动连接");
        }
        else if (!IsVisible)
            RestoreHint?.Invoke(result is OutlookState.TasksFound or OutlookState.Empty
                ? null : "点此检查连接或重新选择清单");
        return result;
    }

    private void SaveSelection(OutlookTaskFolder folder, bool track)
    {
        if (saved == null || Remember.IsChecked != true) return;
        var choice = new SavedOutlook(folder.Identity, track);
        if (choice == remembered) return;
        try
        {
            saved.SaveOutlook(choice);
            remembered = choice;
            Forget.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            if (!track && remembered?.Track == true)
            {
                // A failed preference change must not silently opt back into task storage.
                Remember.IsChecked = false;
                if (Remember.IsChecked == false) Status.Text = "无法更新清单设置，已关闭自动连接。";
                return;
            }
            Status.Text += "无法更新自动连接设置，请检查目录权限和磁盘空间。";
        }
    }

    private void ForgetSelection()
    {
        if (saved == null) return;
        try
        {
            saved.ForgetOutlook();
            retry.Stop();
            remembered = null;
            Forget.Visibility = Visibility.Collapsed;
            Status.Text = "已关闭自动连接。保留原有本机副本。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Remember.IsChecked = true;
            Status.Text = "无法移除自动连接设置，请检查目录权限后重试。";
        }
    }

    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        Remember.IsChecked = false;
        if (Remember.IsChecked == true) return;
        if (Folders.SelectedItem == null) clear();
        else Folders.SelectedItem = null;
        Status.Text = "已忘记清单。保留原有本机副本。";
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (closed) return;
        ResetEditor();
        clear();
        Track.IsEnabled = false;
        Track.IsChecked = false;
        ReadButton.IsEnabled = false;
        ReadButton.Content = "读取待办";
        if (busy || Folders.SelectedItem is not OutlookTaskFolder folder) return;
        if (Folders.Items.Cast<OutlookTaskFolder>().Count(f => f.DisplayName == folder.DisplayName) > 1)
        {
            Status.Text = "有多个账户和清单显示为同一名称，请先在 Outlook 中区分后再刷新。";
            return;
        }
        ReadButton.IsEnabled = true;
        Track.IsEnabled = true;
        Status.Text = "点击「读取待办」后，桌面将显示所选清单。内容只保留在本次运行的内存中。";
    }

    private async void Read(object sender, RoutedEventArgs e)
    {
        if (Folders.SelectedItem is OutlookTaskFolder folder && ReadButton.IsEnabled)
            await QueryAsync(folder);
    }

    private async Task<OutlookState?> QueryAsync(OutlookTaskFolder? folder)
    {
        if (closed || busy || editing) return null;
        ResetEditor(folder == null);
        busy = true;
        RefreshButton.IsEnabled = Folders.IsEnabled = ReadButton.IsEnabled = Track.IsEnabled = Reconnect.IsEnabled = false;
        try
        {
            if (folder == null)
            {
                // A previous window's snapshot is not proof of the current account.
                if (Folders.SelectedItem == null) clear();
                Folders.ItemsSource = null;
                Status.Text = "正在查找经典 Outlook 的任务清单…";
                var catalog = await reader.DiscoverAsync(lifetime.Token);
                if (closed) return null;
                Status.Text = catalog.Message;
                Folders.ItemsSource = catalog.Folders;
                Folders.SelectedIndex = -1;
                if (catalog.State != OutlookState.FoldersFound) return catalog.State;
                if (Remember.IsChecked != true || saved == null) return catalog.State;
                try { remembered = saved.LoadOutlook(); }
                catch (Exception error) when (App.IsStorageError(error))
                {
                    remembered = null;
                    Status.Text = "无法读取自动连接设置，请重新选择或忘记清单。";
                    return null;
                }
                if (remembered == null) return catalog.State;
                var matches = catalog.Folders.Where(f => f.Identity == remembered.Identity).ToArray();
                if (matches is not [var selected] || catalog.Folders.Count(f => f.DisplayName == selected.DisplayName) != 1)
                {
                    Status.Text = "无法唯一核对原账户和清单，请在 Outlook 中确认后重新选择。";
                    return OutlookState.FolderChanged;
                }
                Folders.SelectedItem = folder = selected;
                Track.IsChecked = remembered.Track;
            }

            Status.Text = "正在读取所选清单…";
            bool track = Track.IsChecked == true;
            var result = await (track ? reader.ReadForSyncAsync(folder, lifetime.Token) :
                reader.ReadAsync(folder, lifetime.Token));
            if (closed) return null;
            Status.Text = result.Message;
            if (result.State is OutlookState.TasksFound or OutlookState.Empty)
            {
                onRead(folder, result, track);
                if (track)
                {
                    verified = reader;
                    Editor.Visibility = Watch.Visibility = Visibility.Visible;
                    Status.Text = $"已加密保存 {result.Tasks.Count} 项普通待办。可在编辑窗口逐条确认更改。";
                }
                SaveSelection(folder, track);
                ReadButton.Content = "重新读取";
            }
            else if (result.State == OutlookState.FolderChanged)
            {
                Folders.ItemsSource = null;
                Status.Text = "原清单已变化，请刷新清单后重新选择。";
            }
            else clear();
            return result.State;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (ChangeRejected)
        {
            clear();
            Status.Text = "未能完整核对在线清单，已停止保存。可以取消勾选后只读查看。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            clear();
            Status.Text = "无法更新本机副本，请检查磁盘空间和权限。";
        }
        finally
        {
            busy = false;
            if (!closed)
            {
                if (verified == null) ResetEditor();
                RefreshButton.IsEnabled = Folders.IsEnabled = Reconnect.IsEnabled = true;
                Track.IsEnabled = ReadButton.IsEnabled = Folders.SelectedItem != null;
            }
        }
        return null;
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        retry.Stop();
        poll.Stop();
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
