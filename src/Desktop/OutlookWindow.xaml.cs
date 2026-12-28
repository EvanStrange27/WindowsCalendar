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
    private readonly Action<OutlookBatch, bool> onRead;
    private readonly Action clear;
    private readonly OutlookTaskReader reader;
    private readonly SavedConnections? saved;
    private SavedOutlook? remembered;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    private bool busy;
    private bool editing;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMinutes(1) };
    internal TimeSpan PollInterval { get => poll.Interval; set => poll.Interval = value; }
    private bool pollWithStorage;
    private readonly DispatcherTimer retry = new();
    private readonly TimeSpan startupInterval;
    private int startupRetries;
    private OutlookSelection? selection;
    private OutlookSelection? verified;
    internal (OutlookTaskReader Reader, OutlookSelection Lists)? Applied =>
        !closed && Track.IsChecked == true && verified != null ? (reader, verified) : null;
    private bool updatingDefault;
    private bool selectingAll;
    internal event Action<OutlookTaskReader, OutlookSelection, EditorRequest>? EditorRequested;
    internal event Action<string?>? RestoreHint;
    internal event Action? TrackingEnded;

    public OutlookWindow(OutlookTaskReader reader, Action<OutlookBatch, bool> onRead,
        Action clear, SavedConnections? saved = null, TimeSpan? retryInterval = null)
    {
        this.reader = reader;
        this.onRead = onRead;
        this.clear = clear;
        this.saved = saved;
        InitializeComponent();
        SelectAllFolders.SelectionRequested += SelectFolders;
        SelectAllFolders.UpdateSelection(0, 0);
        if (saved == null) Reconnect.Visibility = Visibility.Collapsed;
        else if (saved.HasOutlook) Forget.Visibility = Visibility.Visible;
        Remember.Checked += (_, _) => Status.Text = "下次读取成功后将记住所选清单。";
        Remember.Unchecked += (_, _) => ForgetSelection();
        Track.Checked += (_, _) => Status.Text = "点击读取按钮，完整在线读取后将加密保存所选清单。桌面快捷操作将可直接写回。";
        Track.Unchecked += (_, _) =>
        {
            pollWithStorage = false;
            ResetEditor(stopPolling: false);
            Status.Text = "后续读取仅保留在内存中。原有本机副本不会被删除。";
            if (!busy && Track.IsEnabled && remembered?.Track == true && selection?.SameLists(remembered) == true)
                SaveSelection(remembered with { Track = false });
        };
        Watch.Checked += (_, _) =>
        {
            if (!closed && Watch.Visibility == Visibility.Visible) poll.Start();
        };
        Watch.Unchecked += (_, _) => poll.Stop();
        poll.Tick += (_, _) => Poll();
        startupInterval = retryInterval ?? TimeSpan.FromSeconds(15);
        retry.Tick += async (_, _) =>
        {
            retry.Stop();
            if (!Folders.HasItems && (IsVisible || saved?.HasOutlook == true))
                await RestoreAsync();
        };
    }

    internal SyncWarnings? Warnings { get; set; }

    internal void Poll() => _ = RefreshSelectionAsync();

    internal async Task RefreshSelectionAsync(bool manual = false)
    {
        if (closed || busy || editing || !manual && !poll.IsEnabled || selection == null ||
            Watch.Visibility != Visibility.Visible || NewList.IsDropDownOpen) return;
        var result = await QueryAsync(selection, background: true);
        if (closed) return;
        if (result is OutlookState.TasksFound or OutlookState.Empty) Warnings?.Success("tasks:read");
        else Warnings?.Failed("tasks:read", "Outlook 待办");
        if (!closed && !IsVisible)
            RestoreHint?.Invoke(result is OutlookState.TasksFound or OutlookState.Empty
                ? null : "点此检查连接或重新选择清单");
    }

    internal async Task UseVerified(Func<OutlookTaskReader, OutlookSelection, CancellationToken, Task> action)
    {
        if (closed || busy || editing || verified == null || Track.IsChecked != true) throw new ChangeRejected("BUSY");
        editing = true;
        IsEnabled = false;
        try { await action(reader, verified, lifetime.Token); }
        finally
        {
            editing = false;
            if (!closed) IsEnabled = true;
        }
    }

    private void ResetEditor(bool stopPolling = true)
    {
        verified = null;
        Editor.Visibility = Visibility.Collapsed;
        if (!stopPolling) return;
        poll.Stop();
        Watch.Visibility = Visibility.Collapsed;
    }

    private void OpenEditor(object sender, RoutedEventArgs e) => TryOpenEditor(new());

    internal bool TryOpenEditor(EditorRequest request)
    {
        if (closed || busy || editing || verified == null || Track.IsChecked != true || EditorRequested == null)
            return false;
        editing = true;
        try { EditorRequested(reader, verified, request); return true; }
        catch (ChangeRejected)
        {
            ResetEditor(stopPolling: false);
            Status.Text = "来源需要重新核对，请再次读取所选清单。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            ResetEditor(stopPolling: false);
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
        if (!Folders.HasItems && (result == OutlookState.NotRunning ||
            starting && (startupRetries <= 3 || saved?.HasOutlook == true)))
        {
            if (result == OutlookState.NotRunning)
                Status.Text = "等待已登录的经典 Outlook。请从开始菜单打开经典版，加载后会自动连接。新版 Outlook 不支持本地任务接口。";
            retry.Interval = startupRetries > 3 ? PollInterval : startupInterval;
            retry.Start();
            if (!IsVisible) RestoreHint?.Invoke("等待经典 Outlook 就绪后自动连接");
        }
        else if (!IsVisible)
            RestoreHint?.Invoke(result is OutlookState.TasksFound or OutlookState.Empty
                ? null : "点此检查连接或重新选择清单");
        return result;
    }

    private void SaveSelection(SavedOutlook choice, bool restricting = false, bool strict = false)
    {
        if (saved == null || Remember.IsChecked != true) return;
        if (remembered != null && choice.Identity == remembered.Identity && choice.Track == remembered.Track &&
            choice.DefaultIdentity == remembered.DefaultIdentity && (choice.Additional == null) == (remembered.Additional == null) &&
            (choice.Additional ?? []).SequenceEqual(remembered.Additional ?? [])) return;
        try
        {
            saved.SaveOutlook(choice);
            remembered = choice;
            Forget.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            if (strict) throw;
            if (restricting || !choice.Track && remembered?.Track == true)
            {
                // A failed reduction must not silently restore the old scope.
                Remember.IsChecked = false;
                if (Remember.IsChecked == false) Status.Text = "无法更新清单设置，已关闭自动连接。";
                return;
            }
            Status.Text += "无法更新自动连接设置，请检查目录权限和磁盘空间。";
        }
    }

    private void RestrictSelection(IEnumerable<OutlookTaskFolder> removed)
    {
        if (remembered == null || Remember.IsChecked != true) return;
        var remaining = OutlookSelection.Restrict(remembered, removed, selection?.DefaultIdentity);
        if (remaining != null) SaveSelection(remaining, restricting: true);
        else ForgetSelection();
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
            Status.Text = Remember.IsChecked != true ? "已关闭自动连接。保留原有本机副本。" :
                selection == null ? "已清空选择，下次启动不会自动读取待办。" :
                "已移除上次记住的清单。点「读取待办」应用新选择。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Remember.IsChecked = true;
            Status.Text = "无法移除自动连接设置，重启后旧选择可能恢复。请检查目录权限后重试。";
        }
    }

    private void ForgetClick(object sender, RoutedEventArgs e)
    {
        Remember.IsChecked = false;
        if (Remember.IsChecked == true) return;
        if (Folders.SelectedItems.Count == 0) clear();
        else Folders.UnselectAll();
        Status.Text = "已忘记清单。保留原有本机副本。";
    }

    // A duplicate display name cannot pass OutlookSelection.Ambiguous. Do not add it in bulk.
    private OutlookTaskFolder[] SelectableFolders() => Folders.Items.Cast<OutlookTaskFolder>()
        .GroupBy(f => f.DisplayName).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();

    private void SyncFolderSelection()
    {
        var available = SelectableFolders();
        SelectAllFolders.UpdateSelection(Folders.SelectedItems.Cast<OutlookTaskFolder>().Intersect(available).Count(),
            available.Length);
    }

    private void SelectFolders(bool selected)
    {
        if (closed || busy || editing || !Folders.IsEnabled) return;
        var available = SelectableFolders();
        var previous = Folders.SelectedItems.Cast<OutlookTaskFolder>().ToArray();
        selectingAll = true;
        try
        {
            if (!selected) Folders.UnselectAll();
            else if (available.Length == Folders.Items.Count) Folders.SelectAll();
            else
            {
                Folders.UnselectAll();
                foreach (var folder in available) Folders.SelectedItems.Add(folder);
            }
        }
        finally { selectingAll = false; }
        ApplyFolderSelection(selected, selected ? previous.Except(available) : previous, bulk: true);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (closed || busy || selectingAll) return;
        ApplyFolderSelection(e.AddedItems.Count > 0, e.RemovedItems.Cast<OutlookTaskFolder>());
    }

    private void ApplyFolderSelection(bool added, IEnumerable<OutlookTaskFolder> removed, bool bulk = false)
    {
        SyncFolderSelection();
        ResetEditor();
        clear();
        Track.IsEnabled = false;
        if (added || Folders.SelectedItems.Count == 0) Track.IsChecked = false;
        ReadButton.IsEnabled = false;
        ReadButton.Content = "读取待办";
        var folders = Folders.SelectedItems.Cast<OutlookTaskFolder>().ToArray();
        var previous = selection;
        if (folders.Length == 0)
        {
            SetSelection(null);
            Status.Text = "请勾选要显示的个人任务清单。";
        }
        else if (OutlookSelection.Ambiguous(Folders.Items.Cast<OutlookTaskFolder>(), folders))
        {
            SetSelection(null);
            Status.Text = "有多个账户和清单显示为同一名称，请先在 Outlook 中区分后再刷新。";
        }
        else
        {
            string? target = null;
            if (!bulk && folders.Length == 1 && added) target = folders[0].Identity;
            else if (previous?.DefaultIdentity is { } prior && folders.Any(f => f.Identity == prior) &&
                (bulk || previous.Folders.Length > 1 || remembered != null && previous.SameLists(remembered)))
                target = prior;
            SetSelection(new(folders, target));
            Track.IsEnabled = ReadButton.IsEnabled = true;
            Status.Text = $"已勾选 {folders.Length} 个清单。点「读取待办」后，桌面将显示所选清单。";
        }
        RestrictSelection(removed);
    }

    private void SetSelection(OutlookSelection? value)
    {
        selection = value;
        updatingDefault = true;
        try
        {
            NewList.Items.Clear();
            NewTaskTarget.Visibility = Visibility.Collapsed;
            if (value == null) return;
            NewList.Items.Add("未指定");
            NewList.SelectedIndex = 0;
            foreach (var folder in value.Folders)
            {
                NewList.Items.Add(folder);
                if (folder.Identity == value.DefaultIdentity) NewList.SelectedItem = folder;
            }
            NewTaskTarget.Visibility = Visibility.Visible;
        }
        finally { updatingDefault = false; }
    }

    private void DefaultChanged(object sender, SelectionChangedEventArgs e)
    {
        if (closed || busy || updatingDefault || selection == null) return;
        selection = selection with { DefaultIdentity = (NewList.SelectedItem as OutlookTaskFolder)?.Identity };
        ResetEditor();
        clear();
        Status.Text = "点「读取待办」应用默认清单。已有待办仍默认写回原清单。";
        RestrictSelection([]);
    }

    private async void Read(object sender, RoutedEventArgs e)
    {
        if (selection != null && ReadButton.IsEnabled) await QueryAsync(selection);
    }

    private async Task<OutlookState?> QueryAsync(OutlookSelection? selected, bool background = false)
    {
        if (closed || busy || editing) return null;
        if (selected == null) ResetEditor();
        else if (!background) verified = null;
        busy = true;
        Editor.IsEnabled = RefreshButton.IsEnabled = Folders.IsEnabled = ReadButton.IsEnabled = Track.IsEnabled =
            Reconnect.IsEnabled = NewList.IsEnabled = false;
        try
        {
            if (selected == null)
            {
                // A previous window's snapshot is not proof of the current account.
                clear();
                SetSelection(null);
                Track.IsChecked = false;
                Folders.ItemsSource = null;
                Status.Text = "";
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
                if (remembered == null)
                {
                    // Stage all unambiguous personal task folders on first connection.
                    // The user still chooses when to read them. Never enroll via a poll.
                    var personal = SelectableFolders();
                    if (personal.Length == 0) return catalog.State;
                    foreach (var folder in personal) Folders.SelectedItems.Add(folder);
                    SetSelection(new(personal, personal.Length == 1 && catalog.Folders.Count == 1 ? personal[0].Identity : null));
                    Track.IsChecked = true;
                    Status.Text = $"已选中 {personal.Length} 个个人清单。点击「读取待办」后可编辑，助手权限另行设置。";
                    return catalog.State;
                }
                selected = OutlookSelection.Restore(catalog.Folders, remembered);
                if (selected == null)
                {
                    Status.Text = "无法唯一核对原账户和清单，请在 Outlook 中确认后重新选择。";
                    return OutlookState.FolderChanged;
                }
                foreach (var folder in selected.Folders) Folders.SelectedItems.Add(folder);
                SetSelection(selected);
                Track.IsChecked = remembered.Track;
            }

            // Only an explicit read or a matched saved selection can set a new
            // scope. An offline read may retry, but it cannot enable editing.
            if (!background)
            {
                pollWithStorage = Track.IsChecked == true;
                Watch.Visibility = Visibility.Visible;
                if (Watch.IsChecked == true) poll.Start();
            }
            bool track = pollWithStorage;
            var results = new OutlookSnapshot[selected.Folders.Length];
            for (int i = 0; i < selected.Folders.Length; i++)
            {
                var folder = selected.Folders[i];
                var result = await (track ? reader.ReadForSyncAsync(folder, lifetime.Token) :
                    reader.ReadAsync(folder, lifetime.Token));
                if (closed) return null;
                if (result.State is not (OutlookState.TasksFound or OutlookState.Empty))
                {
                    verified = null;
                    if (background && result.State is OutlookState.Busy or OutlookState.Unavailable or OutlookState.NotRunning)
                        TrackingEnded?.Invoke();
                    else clear();
                    Status.Text = result.Message;
                    if (result.State == OutlookState.FolderChanged)
                    {
                        ResetEditor();
                        SetSelection(null);
                        Folders.ItemsSource = null;
                        Track.IsChecked = false;
                        Status.Text = "原清单已变化，请刷新清单后重新选择。";
                    }
                    return result.State;
                }
                if (track && (result.IsOffline || result.IsPartial)) throw new ChangeRejected("SOURCE_UNAVAILABLE");
                results[i] = result;
            }

            // Publish only once, after every folder has been checked. Never turn a
            // failed second request into a smaller selection or a new default.
            onRead(new(selected, results), track);
            int count = results.Sum(r => r.Tasks.Count);
            Status.Text = $"已读取 {results.Length} 个清单，共 {count} 项普通待办。";
            if (track)
            {
                verified = selected;
                Status.Text += "已加密保存。桌面勾选和右键快捷操作直接写回。";
            }
            else if (results.Length == 1) Status.Text = results[0].Message;
            else
            {
                if (results.Any(r => r.IsOffline)) Status.Text += "离线清单仅显示缓存。";
                if (results.Any(r => r.IsPartial)) Status.Text += "部分内容未读取。";
            }
            SaveSelection(selected.Remember(track));
            ReadButton.Content = "重新读取";
            return count > 0 ? OutlookState.TasksFound : OutlookState.Empty;
        }
        catch (OperationCanceledException) when (closed) { }
        catch (ChangeRejected ex)
        {
            verified = null;
            if (background && ex.Code == "SOURCE_UNAVAILABLE") TrackingEnded?.Invoke();
            else clear();
            Status.Text = "未能完整核对在线清单，已停止保存。可以取消勾选后只读查看。";
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            verified = null;
            clear();
            Status.Text = "无法更新本机副本，请检查磁盘空间和权限。";
        }
        finally
        {
            busy = false;
            if (!closed)
            {
                Editor.Visibility = verified == null ? Visibility.Collapsed : Visibility.Visible;
                Editor.IsEnabled = RefreshButton.IsEnabled = Folders.IsEnabled = Reconnect.IsEnabled = NewList.IsEnabled = true;
                Track.IsEnabled = ReadButton.IsEnabled = selection != null;
                SyncFolderSelection();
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
