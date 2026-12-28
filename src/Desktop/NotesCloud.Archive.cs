using System.Threading.Tasks;
using System.Windows.Controls;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private readonly NotesArchive? archive;
    private string? draftKey;
    // Old archives may have a read-only note or a placeholder for a phone table.
    // Recheck once per version without reopening it on every click.
    private readonly HashSet<(string Owner, string Id, string? Revision)> inspected = [];
    private bool hasCatalog, archiveFailed;
    private bool Bound => cloudId != null && cloudAccount?.Saved?.Account == cloudId &&
        cloudManager is { Active: true } && cloudManager.Accounts.Contains(cloudAccount);
    private bool CanBrowse => CloudConnected || archive != null && Bound;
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

    private NotesArchive.Snapshot? Snapshot() => cloudId == null ? null : ReadPreview(cloudId);

    private NotesArchive.Snapshot? ReadPreview(string owner)
    {
        try { return (archive ?? cloudSync?.Archive)?.Preview(owner); }
        catch (Exception ex) when (App.IsStorageError(ex))
        {
            archiveFailed = true;
            CloudSyncLabel.Text = "无法读取存档，原文件已保留";
            return null;
        }
    }

    private void RememberCloudNote(CloudNote note)
    {
        if (cloudId == null || cloudSync == null) return;
        try
        {
            inspected.Add((cloudId, note.Id, note.Revision));
            var data = cloudSync.Archive.Load(cloudId);
            note = note with { Pinned = data.Rows.FirstOrDefault(r => r.Id == note.Id)?.Pinned == true };
            cloudSync.Archive.Store(cloudId, data.Folders,
                data.Rows.Where(r => r.Id != note.Id).Prepend(NotesArchive.Row(note)).ToList(), note);
            if (Snapshot() is { } preview) cloudRows = preview.Rows.ToList();
        }
        catch (Exception ex) when (App.IsStorageError(ex)) { archiveFailed = true; UpdateCloudSyncLabel(); }
    }

    private bool SaveDraft()
    {
        if (archive == null || cloudId == null || !CloudDirty) return false;
        try
        {
            draftKey ??= Guid.NewGuid().ToString("N");
            archive.SaveDraft(cloudId, new(draftKey, cloudNote, cloudCreating, CloudTitle.Text,
                CloudBody.Text, cloudUncertain, DateTimeOffset.Now, CloudBody.Capture()));
            DrawCloudSources();
            if (cloudUncertain) CloudStatus.Text = CloudError("uncertain");
            return true;
        }
        catch (Exception e) when (App.IsStorageError(e))
        {
            CloudStatus.Text = "草稿未保存。请检查存档或磁盘空间，先拷贝当前文字。";
            return false;
        }
    }

    internal async Task OpenDraftAsync(NotesArchive.Draft draft)
    {
        if (CloudBusy || !ReleaseCloudInput() || Snapshot()?.Drafts.Contains(draft) != true) return;
        CancelCloudRefresh();
        PresentCloudNote(draft.Original, draft.Folder);
        cloudLoading = true;
        draftKey = draft.Key;
        CloudTitle.Text = draft.Title;
        CloudBody.Load(draft.Body, draft.Paper);
        cloudLoading = false;
        openingDraft = true;
        cloudUncertain = draft.Uncertain;
        cloudConflict = draft.Original != null && !NotesArchive.SameVersion(draft.Original,
            cloudRows.Find(n => n.Id == draft.Original.Id)) ||
            draft.Folder != null && !cloudFolders.Any(f => f.Id == draft.Folder && !f.Trash);
        CloudStatus.Text = cloudUncertain ? CloudError("uncertain") : cloudConflict ? CloudError("conflict") :
            "本机草稿 · 继续编辑即可同步";
        CloudControls();

        if (cloudUncertain || cloudConflict || draft.Original is not { } original ||
            draft.Paper is not { } paper || !paper.Objects.Any(o => o.TablePreview) ||
            Snapshot() is not { } snapshot || snapshot.Outbox.Any(c => c.Id == original.Id)) return;
        // Resolve only the placeholder. The draft may already have different
        // paragraphs, a resized second table or new, still-local attachments.
        var known = snapshot.Opened.FirstOrDefault(n => NotesArchive.SameVersion(original, n));
        if (known?.Paper == null || known.Paper.Objects.Any(o => o.TablePreview))
        {
            if (CloudConnected && cloudHandle == null)
            {
                await SyncSelectionAsync(null);
                if (!openingDraft || draftKey != draft.Key || cloudConflict || cloudUncertain) return;
            }
            var result = await OpenCloudAsync(original.Id);
            if (!openingDraft || draftKey != draft.Key || result?.Selected is not { } selected) return;
            CloudStatus.Text = "本机草稿 · 继续编辑即可同步";
            if (!NotesArchive.SameVersion(original, selected))
            {
                cloudConflict = true;
                CloudStatus.Text = CloudError("conflict");
                CloudControls();
                return;
            }
            RememberCloudNote(selected);
            known = selected;
        }
        if (known.Paper is { } verified)
        {
            cloudNote = original with { Paper = original.Paper?.ResolveTables(verified) };
            CloudBody.Rebase(paper, paper.ResolveTables(verified));
        }
    }

    private void ShowArchive(ReminderAccount account, string identity)
    {
        cloudAccount = account;
        cloudId = identity;
        expandedAccounts.Add(identity);
        cloudHandle = cloudSync?.Handle(identity);
        if (Snapshot() is { } saved)
        {
            cloudFolders = saved.Folders;
            cloudRows = saved.Rows.ToList();
            hasCatalog = saved.Checked.HasValue;
            lastCloudSync = saved.Checked;
        }
        ClearCloudSelection();
        DrawCloudSources();
        DrawCloudRows();

    }

    internal async Task DefaultAccountAsync(string? id = null, bool create = false)
    {
        if (archive == null || closed || CloudBusy || cloudManager is not { Active: true } manager) return;
        var account = manager.DefaultNotesAccount;
        if (account?.Saved == null)
        {
            if (!Bound) ClearCloudSelection("请先连接 iCloud，或在侧栏选择账户");
            return;
        }
        if (account != cloudAccount || !Bound) await BrowseCloudAsync(account, preferArchive: true);
        else if (!hasCatalog && (create || id != null) && firstBrowse is { IsCompleted: false } pending)
            await pending;
        if (closed || !Bound || account != cloudAccount) return;
        if (create) PickCloudFolder(true);
        else if (id != null) await SelectCloudNoteAsync(id);
    }

    private async Task CreateCloudFolderAsync()
    {
        if (cloudManager == null || cloudAccount == null || !CloudAvailable || !ReleaseCloudInput()) return;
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
        if (cloudSync == null || identity == null) return;
        try
        {
            var change = cloudSync.Archive.Enqueue(identity, "createFolder", null, null, prompt.Value, "", null);
            LoadPreview();
            ShowCloudFolder(change.Id);
            await cloudSync.DrainAsync(account, identity);
        }
        catch (Exception ex) when (App.IsStorageError(ex)) { StorageFailure(); }
    }
}
