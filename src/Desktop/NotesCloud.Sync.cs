using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private readonly DispatcherTimer cloudTimer = new() { Interval = TimeSpan.FromMinutes(3) };
    private CancellationTokenSource? cloudRefresh;
    private DateTimeOffset? lastCloudSync;
    private string? cloudSyncError;
    private bool confirmingCloud, syncAfterApproval;

    private void NoteConfirmed(ReminderAccount account, string owner)
    {
        if (closed || !CloudVisible || !CloudConnected || cloudAccount != account ||
            cloudId != owner || cloudHandle == null || cloudUncertain) return;
        syncAfterApproval = true;
        ResumeCloudSync();
    }

    private void ResumeCloudSync()
    {
        if (!syncAfterApproval || closed || CloudBusy || confirmingCloud || cloudMenu?.IsOpen == true || cloudDragged != null ||
            WindowState == WindowState.Minimized) return;
        syncAfterApproval = false;
        CancelCloudRefresh();
        _ = RefreshCloudAsync();
    }

    private void ConfigureCloudSync()
    {
        cloudTimer.Tick += async (_, _) => await PollCloudAsync();
        Activated += async (_, _) =>
        {
            if (syncAfterApproval) { ResumeCloudSync(); return; }
            if (lastCloudSync is { } last && DateTimeOffset.Now - last >= cloudTimer.Interval)
                await PollCloudAsync();
        };
    }

    private async Task PollCloudAsync()
    {
        // The Reminders refresh uses the same interval and the same account
        // gate. Queue behind it so two timers firing together cannot starve Notes.
        if (!IsVisible || WindowState == WindowState.Minimized || !cloudTimer.IsEnabled || cloudUncertain) return;
        await RefreshCloudAsync();
    }

    private void CancelCloudRefresh()
    {
        if (cloudRefresh is not { } pendingRead) return;
        cloudRefresh = null;
        pendingRead.Cancel();
        CloudControls();
        UpdateCloudSyncLabel();
    }

    private void StopCloudSync()
    {
        cloudTimer.Stop();
        syncAfterApproval = false;
        CancelCloudRefresh();
        lastCloudSync = null;
        cloudSyncError = null;
        CloudSyncLabel.Text = "";
        CloudSyncLabel.ToolTip = null;
    }

    private void CompleteCloudSync()
    {
        lastCloudSync = DateTimeOffset.Now;
        hasCatalog = true;
        SaveSnapshot(complete: true);
        if (cloudSyncError != null && CloudStatus.Text == cloudSyncError) CloudStatus.Text = "";
        cloudSyncError = null;
        cloudTimer.Stop();
        cloudTimer.Start();
        UpdateCloudSyncLabel();
    }

    private void UpdateCloudSyncLabel()
    {
        if (archiveFailed) CloudSyncLabel.Text = "存档失败，请检查磁盘";
        else if (cloudRefresh != null) CloudSyncLabel.Text = "正在同步…";
        else if (archive != null && hasCatalog && Offline) CloudSyncLabel.Text = $"离线存档 · {lastCloudSync:M/d HH:mm}";
        else if (cloudSyncError != null) CloudSyncLabel.Text = "同步失败，点按刷新重试";
        else if (lastCloudSync is { } stamp)
            CloudSyncLabel.Text = $"{CloudList.Items.Count} 条  ·  目录 {stamp:HH:mm} 已同步";
        CloudSyncLabel.ToolTip = cloudSyncError ?? (lastCloudSync != null ?
            "窗口打开时每 3 分钟同步列表和选中的备忘录。编辑后请按 Ctrl+S 确认保存。" : null);
    }

    private static string CloudError(string code) => code switch
    {
        "notesUnavailable" => "此账户尚未开启新版 iCloud 备忘录，请在 Apple 设备上检查或升级备忘录。",
        "identity" or "expired" or "consent" => "会话不可用，请在设置中核对 iCloud 提醒事项的登录状态。",
        "complex" or "readonly" => "无法完整保留原格式。请缩小改动范围，或在原设备编辑。",
        "lockedNote" => "已锁定，请在原设备查看。",
        "uncertain" => "保存结果待核对。请刷新列表并检查原件，勿重复提交。",
        "conflict" => "iCloud 中的原件已变化。当前编辑尚未上传。",
        "limit" or "pagination" => "当前无法完整读取此账户的列表。",
        "input" => "请检查标题、正文长度和目标文件夹。",
        _ => "iCloud 备忘录暂时无法访问。请核对登录、网页访问权限和网络。"
    };

    private void RememberCloudNote(CloudNote note, bool written = false)
    {
        var row = note with { Body = null, Version = null, Editable = false, Movable = false, InlineEdit = false };
        int index = cloudRows.FindIndex(n => n.Id == note.Id);
        if (index >= 0) cloudRows[index] = row;
        else cloudRows.Add(row);
        SaveSnapshot(note, written: written);
    }

    private static bool MatchesCloudRow(CloudNote note, CloudNote? row) =>
        row is { Locked: false } && note.Folder == row.Folder && note.Trash == row.Trash &&
        note.IsPrivate == row.IsPrivate &&
        ((note.Revision ?? note.Version) is { } revision && row.Revision != null
            ? revision == row.Revision
            : note.Modified != null && row.Modified == note.Modified && row.Title == note.Title && row.Snippet == note.Snippet);

    internal async Task ReconcileCloudAsync()
    {
        if (!CloudConnected || CloudBusy || cloudRefresh != null || !CloudDirty || !(cloudConflict || cloudUncertain) ||
            (archive == null ? ImportCurrent() == null : !SaveDraft())) return;
        var id = cloudNote?.Id;
        ClearCloudSelection("副本已保存在本机，正在读取 iCloud…");
        await SyncSelectionAsync(id);
    }

    // The editor stays live during both reads. Navigation and explicit saves
    // cancel this request. Recheck for typing *after* the last await as well.
    internal async Task RefreshCloudAsync()
    {
        if (!CloudConnected && archive != null && Bound && cloudManager != null && cloudAccount != null && !cloudAccount.Busy)
        {
            try { await cloudManager.RefreshAsync(cloudAccount); }
            catch (Exception e) when (e is OperationCanceledException or ReminderException)
            { if (!closed && Bound) CloudStatus.Text = "暂时无法连接，已保留上次存档。"; }
        }
        await SyncSelectionAsync(null);
    }

    private async Task SyncSelectionAsync(string? reopen)
    {
        if (closed || !CloudVisible || !CloudConnected || CloudBusy || cloudRefresh != null ||
            confirmingCloud || cloudMenu?.IsOpen == true || cloudDragged != null || cloudManager is not { } manager ||
            cloudAccount is not { } account || cloudId is not { } identity) return;
        if (archive == null && cloudHandle == null && !CloudDirty && reopen == null)
        {
            await BrowseCloudAsync(account);
            return;
        }
        var selected = cloudNote;
        var id = reopen ?? selected?.Id;
        using var stop = new CancellationTokenSource();
        cloudRefresh = stop;
        CloudControls();
        UpdateCloudSyncLabel();
        bool Live() => cloudRefresh == stop && !stop.IsCancellationRequested && !closed && CloudVisible &&
            CloudConnected && cloudManager == manager && cloudAccount == account && cloudId == identity;
        try
        {
            var catalog = await manager.NotesAsync(account, identity, new("browse"), stop.Token);
            if (!Live()) return;
            var row = id == null ? null : catalog.Rows.FirstOrDefault(n => n.Id == id);
            bool changed = id != null && (selected == null || !MatchesCloudRow(selected, row) ||
                cloudConflict || cloudUncertain);
            var foldersChanged = !catalog.Folders.SequenceEqual(cloudFolders);
            bool redraw = foldersChanged || !catalog.Rows.SequenceEqual(cloudRows);
            cloudHandle = catalog.Handle;
            cloudFolders = catalog.Folders;
            cloudRows = catalog.Rows.ToList();
            hasCatalog = true;
            if (cloudFolder != null && cloudFolders.All(f => f.Id != cloudFolder)) cloudFolder = null;
            if (redraw || archive != null) { DrawCloudRows(); DrawCloudSources(); }
            // Evict deleted, locked or changed records even if the second read fails.
            if (archive != null && redraw) SaveSnapshot();
            if (CloudHasNote) UpdateCloudStamp();

            CloudNote? newer = null;
            if (changed && !CloudDirty && row is { Locked: false })
            {
                var opened = await manager.NotesAsync(account, identity, new("open", catalog.Handle, id), stop.Token);
                if (!Live()) return;
                cloudHandle = opened.Handle;
                newer = opened.Selected;
            }
            bool missingTarget = cloudCreating != null && !cloudFolders.Any(f => f.Id == cloudCreating && !f.Trash);
            if (missingTarget && !CloudDirty)
                ClearCloudSelection("原文件夹已不可用。请重新选择文件夹。");
            else if (CloudDirty || cloudCreating != null)
            {
                if (cloudUncertain) CloudStatus.Text = CloudError("uncertain");
                else if (changed || missingTarget)
                {
                    cloudConflict = true;
                    CloudStatus.Text = cloudCreating == null ? CloudError("conflict") :
                        "目标文件夹已不可用。请先保留本机副本。";
                }
            }
            else
            {
                cloudUncertain = false;
                if (newer != null)
                {
                    // Follow an explicit selection if another device moved it.
                    if (cloudFolder != null || newer.Trash) cloudFolder = newer.Folder;
                    int titleStart = CloudTitle.SelectionStart, titleLength = CloudTitle.SelectionLength;
                    int start = CloudBody.SelectionStart, length = CloudBody.SelectionLength;
                    double offset = CloudBody.VerticalOffset;
                    RememberCloudNote(newer);
                    PresentCloudNote(newer);
                    if (selected != null)
                    {
                        titleStart = Math.Min(titleStart, CloudTitle.Text.Length);
                        CloudTitle.Select(titleStart, Math.Min(titleLength, CloudTitle.Text.Length - titleStart));
                        int index = Math.Min(start, CloudBody.Text.Length);
                        CloudBody.Select(index, Math.Min(length, CloudBody.Text.Length - index));
                        CloudBody.ScrollToVerticalOffset(offset);
                        if (PageFind.Text.Length > 0) FindOnPage(false);
                    }
                    DrawCloudSources();
                }
                else if (changed)
                {
                    ClearCloudSelection("这条备忘录已被移除或锁定。");
                    DrawCloudRows();
                }
                else if (id == null && !CloudHasNote)
                    CloudEmptyText.Text = cloudRows.Count == 0 ? "没有备忘录" : "选择一条备忘录";
            }
            CompleteCloudSync();
        }
        catch (Exception e)
        {
            if (!Live()) return;
            string code = e is ReminderException error ? error.Code : "network";
            if (code == "lockedNote" && !CloudDirty) ClearCloudSelection("已锁定，请在原设备查看。");
            if (selected != null && !MatchesCloudRow(selected, cloudRows.Find(n => n.Id == id)))
                cloudConflict = true;
            cloudSyncError = CloudError(code);
            if (!cloudUncertain) CloudStatus.Text = cloudConflict && CloudDirty ? CloudError("conflict") : cloudSyncError;
            if (reopen != null) CloudEmptyText.Text = "副本已保存在本机。请稍后重新打开原件。";
            else if (!CloudHasNote && !hasCatalog) CloudEmptyText.Text = cloudSyncError;
        }
        finally
        {
            if (cloudRefresh == stop)
            {
                cloudRefresh = null;
                UpdateCloudSyncLabel();
                CloudControls();
            }
        }
    }
}
