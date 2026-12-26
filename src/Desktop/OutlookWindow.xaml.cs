using System;
using System.Collections.Generic;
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
    private OutlookTaskReader? activated;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool busy;
    private bool editing;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(1) };
    private OutlookTaskReader? verified;
    internal event Action<OutlookTaskReader, OutlookTaskFolder, EditorRequest>? EditorRequested;

    public OutlookWindow(OutlookTaskReader reader, Action<OutlookTaskFolder, OutlookSnapshot, bool> onRead, Action clear)
    {
        this.reader = reader;
        this.onRead = onRead;
        this.clear = clear;
        InitializeComponent();
        Track.Checked += (_, _) => Status.Text = "下一次完整在线读取将加密保存所选清单。不会自动开启写入。";
        Track.Unchecked += (_, _) =>
        {
            ResetEditor();
            Status.Text = "后续读取仅保留在内存中。原有本机副本不会被删除。";
        };
        Activation.Checked += (_, _) => ResetEditor();
        Activation.Unchecked += (_, _) => ResetEditor();
        Watch.Checked += (_, _) => poll.Start();
        Watch.Unchecked += (_, _) => poll.Stop();
        poll.Tick += (_, _) => Poll();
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

    private async void Discover(object sender, RoutedEventArgs e)
    {
        Loaded -= Discover;
        await QueryAsync(null);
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

    private async Task QueryAsync(OutlookTaskFolder? folder)
    {
        if (closed || busy) return;
        ResetEditor(folder == null);
        busy = true;
        bool track = folder != null && Track.IsChecked == true;
        RefreshButton.IsEnabled = Folders.IsEnabled = ReadButton.IsEnabled = Track.IsEnabled = Activation.IsEnabled = false;
        if (folder == null) Folders.ItemsSource = null;
        Status.Text = folder == null ? "正在查找经典 Outlook 的任务清单…" : "正在读取所选清单…";
        try
        {
            var current = Activation.IsChecked == true ? activated ??= new OutlookTaskReader(true) : reader;
            var result = await (folder == null ? current.DiscoverAsync(lifetime.Token) :
                track ? current.ReadForSyncAsync(folder, lifetime.Token) : current.ReadAsync(folder, lifetime.Token));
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
                onRead(folder, result, track);
                if (track)
                {
                    verified = current;
                    Editor.Visibility = Watch.Visibility = Visibility.Visible;
                    Status.Text = $"已加密保存 {result.Tasks.Count} 项普通待办。可在编辑窗口逐条确认更改。";
                }
                ReadButton.Content = "重新读取";
            }
            else if (result.State == OutlookState.FolderChanged)
            {
                Folders.ItemsSource = null;
                Status.Text = "原清单已变化，请刷新清单后重新选择。";
            }
            else if (folder != null) clear();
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
                RefreshButton.IsEnabled = Folders.IsEnabled = Activation.IsEnabled = true;
                Track.IsEnabled = ReadButton.IsEnabled = Folders.SelectedItem != null;
            }
        }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        poll.Stop();
        lifetime.Cancel();
        activated?.Dispose();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
