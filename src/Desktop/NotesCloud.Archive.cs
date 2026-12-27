using System.Threading.Tasks;
using System.Windows.Controls;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private readonly NotesArchive? archive;
    private string? draftKey;
    private bool hasCatalog, archiveFailed;
    private bool Bound => cloudId != null && cloudAccount?.Saved?.Account == cloudId &&
        cloudManager is { Active: true } && cloudManager.Accounts.Contains(cloudAccount);
    private bool CanBrowse => CloudConnected || archive != null && Bound;
    private bool Offline => archive != null && (!CloudConnected || cloudHandle == null || cloudSyncError != null);
    private bool CanDraft => archive != null && Bound && hasCatalog && !CloudBusy && !cloudUncertain && !cloudConflict;

    private void ConfigureAccountOnly()
    {
        if (archive == null) return;
        SmartFolders.Visibility = LocalSection.Visibility = FolderRows.Visibility = TagsBlock.Visibility = Visibility.Collapsed;
        CloudCopy.Visibility = Visibility.Collapsed;
        FolderPane.ContextMenu = null;
        EnterCloud();
        ClearCloudSelection("请连接 iCloud 账户");
    }

    private NotesArchive.Snapshot? Snapshot()
    {
        if (archive == null || cloudId == null || !Bound) return null;
        try { return archive.Load(cloudId); }
        catch (Exception ex) when (App.IsStorageError(ex))
        {
            archiveFailed = true;
            CloudSyncLabel.Text = "无法读取存档，原文件已保留";
            return null;
        }
    }

    private void SaveSnapshot(CloudNote? opened = null, bool complete = false, bool written = false)
    {
        if (archive == null || cloudId == null || !Bound || !hasCatalog) return;
        try
        {
            archive.Store(cloudId, cloudFolders, cloudRows, opened, written ? draftKey : null, complete);
            archiveFailed = false;
        }
        catch (Exception e) when (App.IsStorageError(e))
        {
            archiveFailed = true;
            UpdateCloudSyncLabel();
        }
    }

    private bool SaveDraft()
    {
        if (archive == null || cloudId == null || !Bound || !CloudDirty) return false;
        try
        {
            draftKey ??= Guid.NewGuid().ToString("N");
            archive.SaveDraft(cloudId, new(draftKey, cloudNote, cloudCreating, CloudTitle.Text,
                CloudBody.Text.ReplaceLineEndings("\n"), cloudUncertain, DateTimeOffset.Now));
            DrawCloudSources();
            CloudStatus.Text = cloudUncertain ? "草稿已加密保存，请先核对云端结果。" : "草稿已加密保存。联网后请核对并确认上传。";
            return true;
        }
        catch (Exception e) when (App.IsStorageError(e))
        {
            CloudStatus.Text = "草稿未保存。请检查存档或磁盘空间，先拷贝当前文字。";
            return false;
        }
    }

    internal void OpenDraft(NotesArchive.Draft draft)
    {
        if (CloudBusy || !ReleaseCloudInput() || Snapshot()?.Drafts.Contains(draft) != true) return;
        CancelCloudRefresh();
        PresentCloudNote(draft.Original, draft.Folder);
        draftKey = draft.Key;
        CloudTitle.Text = draft.Title;
        CloudBody.Text = draft.Body;
        cloudUncertain = draft.Uncertain;
        cloudConflict = draft.Original != null && !NotesArchive.SameVersion(draft.Original,
            cloudRows.Find(n => n.Id == draft.Original.Id)) ||
            draft.Folder != null && !cloudFolders.Any(f => f.Id == draft.Folder && !f.Trash);
        CloudStatus.Text = cloudUncertain ? CloudError("uncertain") : cloudConflict ? CloudError("conflict") :
            Offline ? "离线草稿，尚未上传。" : "草稿尚未上传，请核对后保存。";
        CloudControls();
    }

    private void ShowArchive(ReminderAccount account, string identity)
    {
        cloudAccount = account;
        cloudId = identity;
        if (Snapshot() is { } saved)
        {
            cloudFolders = saved.Folders;
            cloudRows = saved.Rows.ToList();
            hasCatalog = saved.Checked.HasValue;
            lastCloudSync = saved.Checked;
        }
        ClearCloudSelection(hasCatalog ? "选择一条备忘录" : "正在连接 iCloud…");
        DrawCloudSources();
        DrawCloudRows();
        cloudTimer.Start();
    }

    internal async Task DefaultAccountAsync(string? id = null, bool create = false)
    {
        if (archive == null || closed || CloudBusy || cloudManager is not { Active: true } manager) return;
        var account = manager.DisplayOrder().FirstOrDefault(a => a.Number == 1).Account;
        if (account?.Saved == null)
        {
            if (!Bound) ClearCloudSelection("请连接 iCloud 账户 1，或在侧栏选择账户");
            return;
        }
        if (account != cloudAccount || !Bound) await BrowseCloudAsync(account);
        else if (!hasCatalog && (create || id != null) && firstBrowse is { IsCompleted: false } pending)
            await pending;
        if (closed || !Bound || account != cloudAccount) return;
        if (create) PickCloudFolder(true);
        else if (id != null) await SelectCloudNoteAsync(id);
    }

    private async Task CreateCloudFolderAsync()
    {
        if (cloudManager == null || cloudAccount == null || !CloudAvailable || Offline || !ReleaseCloudInput()) return;
        CancelCloudRefresh();
        var account = cloudAccount;
        var identity = cloudId;
        var number = cloudManager.DisplayOrder().First(p => p.Account == account).Number;
        var prompt = new NamePrompt("新建文件夹", $"将同步至 iCloud · 账户 {number} 的顶层目录。", "")
            { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        confirmingCloud = true;
        try { if (prompt.ShowDialog() != true) return; }
        finally { confirmingCloud = false; }
        if (cloudAccount != account || cloudId != identity || !CloudAvailable || prompt.Value.Length == 0) return;
        if (cloudFolders.Any(f => f.Parent == null && f.Name.Equals(prompt.Value, StringComparison.OrdinalIgnoreCase)))
        { CloudStatus.Text = "已有同名文件夹。"; return; }
        var result = await RequestCloudAsync(new("createFolder", cloudHandle, Title: prompt.Value));
        if (result?.CreatedFolder == null) return;
        cloudFolders = result.Folders;
        cloudRows = result.Rows.ToList();
        hasCatalog = true;
        CompleteCloudSync();
        ShowCloudFolder(result.CreatedFolder);
        CloudStatus.Text = "文件夹已创建并核对。";
    }
}
