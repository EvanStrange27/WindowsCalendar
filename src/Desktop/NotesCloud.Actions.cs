using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private void ResetCloud()
    {
        StopCloudSync();
        cloudMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        cloudMenu = null;
        cloudRequest?.Cancel();
        cloudAccount = null;
        cloudId = cloudHandle = cloudFolder = null;
        accountCollapsed = false;
        hasCatalog = archiveFailed = cloudUncertain = false;
        cloudRows.Clear();
        cloudFolders = [];
        ShowCloudSearch(false);
        ClearCloudSelection();
        CloudFind.IsUndoEnabled = false;
        CloudFind.IsUndoEnabled = true;
        DrawCloudRows();
        Sources.Children.Clear();
    }

    private LocalNote? ImportCurrent()
    {
        LocalNote? result = null;
        if (!store.Available || !CloudHasNote || !Protect(() =>
                result = store.Import(CloudTitle.Text, CloudBody.Text.ReplaceLineEndings("\n"))))
        {
            CloudStatus.Text = "未能保存到本机。当前输入仍留在这里，请先拷贝文字。";
            return null;
        }
        DrawFolders();
        return result;
    }

    private void CopyCloudNote()
    {
        if (!CloudCopy.IsEnabled || ImportCurrent() is not { } note) return;
        ClearCloudSelection();
        OpenNote(note.Id, false);
    }

    private void AddCloudCopyChoices(AppMenu menu)
    {
        if (cloudManager is not { CanReadNotes: true } manager) return;
        var choices = manager.DisplayOrder().Where(p => p.Account.Live).ToArray();
        if (choices.Length == 0) return;
        var copy = menu.Add("拷贝纯文本到 iCloud", "\uE753");
        foreach (var (account, number, _) in choices)
        {
            var identity = account.Saved!.Account;
            var option = new MenuItem { Header = $"账户 {number} · {account.Name}…" };
            option.Click += async (_, _) =>
            {
                if (account.Saved?.Account == identity) await CopyLocalToCloudAsync(account);
            };
            copy.Items.Add(option);
        }
    }

    internal async Task CopyLocalToCloudAsync(ReminderAccount account)
    {
        if (closed || CloudVisible || !Writable || !SaveLocal() || current is not { } source ||
            !account.Live || account.Saved?.Account is not { } identity) return;
        if (source.Text.Length > 250000 || string.IsNullOrWhiteSpace(source.Text))
        {
            Error("请先检查备忘录的文字。拷贝内容不能为空，最多 25 万个字符。");
            return;
        }
        // Only the directory is requested. Nothing leaves the local editor
        // until the user reviews and confirms a new private text note.
        await BrowseCloudAsync(account);
        if (!closed && CloudVisible && cloudAccount == account && cloudId == identity && CloudAvailable)
            PickCloudFolder(true, source);
    }

    private void FillCloudCopy(LocalNote source)
    {
        string text = source.Text.ReplaceLineEndings("\n");
        int firstBreak = text.IndexOf('\n');
        string title = (firstBreak < 0 ? text : text[..firstBreak]).Trim();
        bool useHeading = title.Length is > 0 and <= 512 && !title.Any(char.IsControl);
        CloudTitle.Text = useHeading ? title : "";
        CloudBody.Text = !useHeading ? text : firstBreak < 0 ? "" : text[(firstBreak + 1)..];
        CloudStatus.Text = "仅拷贝文字，图片和格式仍在本机。请核对文件夹和内容后保存。";
    }

    private bool ReleaseCloudInput()
    {
        if (cloudWriting) return false;
        if (!CloudDirty) return true;
        if (draftKey != null && Snapshot()?.Drafts.Any(d => d.Key == draftKey && d.Title == CloudTitle.Text &&
            d.Body == CloudBody.Text.ReplaceLineEndings("\n") && d.Uncertain == cloudUncertain) == true)
        {
            ClearCloudSelection();
            return true;
        }
        CancelCloudRefresh();
        MessageBoxResult answer;
        confirmingCloud = true;
        try
        {
            answer = MessageBox.Show(this, "当前文字尚未保存到 iCloud。要保留加密草稿吗？\n" +
                "选择“否”将放弃这些修改。", "备忘录", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        }
        finally { confirmingCloud = false; if (syncAfterApproval) _ = Dispatcher.BeginInvoke(ResumeCloudSync); }
        if (answer == MessageBoxResult.Cancel || answer == MessageBoxResult.Yes && (archive != null ? !SaveDraft() : ImportCurrent() == null)) return false;
        ClearCloudSelection();
        return true;
    }

    partial void BeforeLeaveCloud(ref bool cancel)
    {
        cancel = !ReleaseCloudInput();
        if (cancel) return;
        ResetCloud();
        DrawCloudSources();
    }

    partial void FlushCloud(ref bool cancel) => cancel = !ReleaseCloudInput();

    internal async Task BrowseCloudAsync(ReminderAccount account)
    {
        if (CloudBusy || (archive == null ? cloudManager?.CanReadNotes != true || !account.Live : cloudManager?.Active != true) ||
            account.Saved?.Account is not { } identity || !ReleaseCloudInput() || !EnterCloud()) return;
        ResetCloud();
        if (archive != null)
        {
            ShowArchive(account, identity);
            if (CloudConnected) await RefreshCloudAsync();
            else { CloudEmptyText.Text = hasCatalog ? "选择已存档的备忘录" : "等待联网同步"; UpdateCloudSyncLabel(); }
            return;
        }
        cloudAccount = account;
        cloudId = identity;
        DrawCloudSources();
        CloudSyncLabel.Text = "正在读取…";
        ClearCloudSelection("正在读取备忘录列表…");
        var result = await RequestCloudAsync(new("browse"));
        if (result == null)
        {
            if (CloudVisible && CloudConnected)
            {
                CloudSyncLabel.Text = "未能同步";
                CloudEmptyText.Text = "未能读取备忘录";
            }
            return;
        }
        hasCatalog = true;
        cloudFolders = result.Folders;
        cloudRows = result.Rows.ToList();
        CompleteCloudSync();
        ClearCloudSelection(cloudRows.Count == 0 ? "没有备忘录" : "选择一条备忘录");
        DrawCloudSources();
        DrawCloudRows();
    }

    internal async Task SelectCloudNoteAsync(string id)
    {
        if (CloudBusy || !CanBrowse || !ReleaseCloudInput()) { DrawCloudRows(); return; }
        if (cloudRows.FirstOrDefault(n => n.Id == id) is not { } item) return;
        CancelCloudRefresh();
        if (item.Locked) { ClearCloudSelection("已锁定 · 请在原设备查看"); return; }
        if (Snapshot()?.Opened.FirstOrDefault(n => NotesArchive.SameVersion(n, item)) is { } cached)
        {
            PresentCloudNote(cached);
            if (CloudConnected) _ = RefreshCloudAsync();
            return;
        }
        if (CloudConnected && cloudHandle == null && archive != null)
        {
            var account = cloudAccount;
            var folder = cloudFolder;
            await RefreshCloudAsync();
            if (closed || CloudBusy || CloudDirty || account != cloudAccount || folder != cloudFolder ||
                cloudRefresh != null || !CanBrowse || cloudRows.Find(n => n.Id == id) is not { Locked: false }) return;
        }
        if (!CloudConnected || cloudHandle == null)
        {
            ClearCloudSelection("这条备忘录尚未存档，请联网后打开。");
            return;
        }
        ClearCloudSelection("正在读取备忘录…");
        var result = await RequestCloudAsync(new("open", cloudHandle, id));
        if (result?.Selected is { } note)
        {
            RememberCloudNote(note);
            PresentCloudNote(note);
        }
        else if (CloudVisible && CloudConnected)
        {
            CloudEmptyText.Text = "未能打开备忘录";
            DrawCloudRows();
        }
    }

    private IEnumerable<CloudFolder> CloudDestinations(bool create) =>
        cloudFolders.Where(f => !f.Trash && (archive == null || f.IsPrivate) && (create || f.Id != (cloudCreating ?? cloudNote?.Folder)))
            .OrderByDescending(f => f.IsDefault).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase);

    private void PickCloudFolder(bool create, LocalNote? copy = null)
    {
        if (!(create ? CloudNew.IsEnabled : CloudMove.IsEnabled)) return;
        var choices = CloudDestinations(create).ToArray();
        var preferred = choices.FirstOrDefault(f => f.Id == cloudFolder) ??
            choices.FirstOrDefault(f => f.IsDefault) ?? (choices.Length == 1 ? choices[0] : null);
        if (create && preferred != null) { NewCloudNote(preferred.Id, copy); return; }
        if (choices.Length == 0) { CloudStatus.Text = "没有可用文件夹。请先在 Apple 设备中检查备忘录。"; return; }
        var menu = new AppMenu { PlacementTarget = create ? CloudNew : CloudMove, Placement = PlacementMode.Bottom };
        var owner = cloudAccount;
        var identity = cloudId;
        var directory = cloudFolders.ToDictionary(f => f.Id);
        cloudMenu = menu;
        menu.Closed += (_, _) => { if (syncAfterApproval) _ = Dispatcher.BeginInvoke(ResumeCloudSync); };
        foreach (var target in choices)
        {
            string name = NotesCloudText.FolderPath(target, directory);
            menu.Add(name, "\uE8B7", async () =>
            {
                if (!CanBrowse || cloudAccount != owner || cloudId != identity || cloudMenu != menu) return;
                if (create) NewCloudNote(target.Id, copy);
                else if (cloudCreating != null)
                {
                    cloudCreating = cloudFolder = target.Id;
                    UpdateCloudStamp();
                    DrawCloudRows();
                    DrawCloudSources();
                    CloudControls();
                }
                else await TransferCloudNoteAsync(target);
            });
        }
        menu.IsOpen = true;
    }

    internal void NewCloudNote(string id, LocalNote? copy = null)
    {
        if (!CloudNew.IsEnabled || !CloudDestinations(true).Any(f => f.Id == id) || !ReleaseCloudInput()) return;
        CancelCloudRefresh();
        cloudFolder = id;
        ShowCloudSearch(false);
        PresentCloudNote(null, id);
        if (copy != null) FillCloudCopy(copy);
        DrawCloudSources();
    }

    internal async Task WriteCloudAsync(string action, string? destination = null)
    {
        if (Offline)
        {
            if (action is "create" or "update" && CanDraft) SaveDraft();
            return;
        }
        if (!CloudAvailable) return;
        CancelCloudRefresh();
        var item = cloudNote;
        string? title = null, body = null;
        string verb;
        if (action is "create" or "update")
        {
            if (!CloudSave.IsEnabled || (action == "create") != (cloudCreating != null)) return;
            title = CloudTitle.Text.Trim();
            body = CloudBody.Text.ReplaceLineEndings("\n");
            if (NotesCloudText.Problem(title, body) is { } error)
            { CloudStatus.Text = error; return; }
            destination = cloudCreating;
            verb = action == "create" ? "新建" : "更新";
        }
        else if (action == "trash" && CloudTrash.IsEnabled) verb = "移至最近删除";
        else if (action is "move" or "restore" && CloudMove.IsEnabled && (action == "restore") == item?.Trash)
            verb = action == "restore" ? "恢复" : "移动";
        else return;
        if (action is "create" or "restore" or "move" &&
            !cloudFolders.Any(f => f.Id == destination && !f.Trash && f.Id != item?.Folder)) return;
        var target = cloudFolders.FirstOrDefault(f => f.Id == (destination ?? item?.Folder));
        var path = target == null ? "备忘录" : NotesCloudText.FolderPath(target, cloudFolders.ToDictionary(f => f.Id));
        int number = cloudManager!.DisplayOrder().First(p => p.Account == cloudAccount).Number;
        string name = title ?? item!.Title;
        string message = $"iCloud · 账户 {number} · {cloudAccount!.Name}  /  {path}\n\n" +
            $"{verb}「{name}」？\n此操作会同步到使用该账户的其他设备。";
        var query = new NotesQuery(action, cloudHandle, item?.Id, item?.Version, destination, title,
            body == null ? null : NotesCloudText.ForWrite(body));
        bool confirmed;
        confirmingCloud = true;
        try
        {
            confirmed = ConfirmCloud?.Invoke(message) ?? (MessageBox.Show(this, message, "确认备忘录修改",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK);
        }
        finally { confirmingCloud = false; if (syncAfterApproval) _ = Dispatcher.BeginInvoke(ResumeCloudSync); }
        if (!confirmed || !CloudAvailable || query.Handle != cloudHandle || item != cloudNote ||
            title != null && (CloudTitle.Text.Trim() != title || CloudBody.Text.ReplaceLineEndings("\n") != body)) return;
        var result = await RequestCloudAsync(query);
        if (result?.Selected is not { } saved) return;
        RememberCloudNote(saved, written: true);
        if (action is "move" or "restore" or "create") cloudFolder = saved.Folder;
        if (action == "trash") { ClearCloudSelection(); DrawCloudRows(); }
        else PresentCloudNote(saved);
        DrawCloudSources();
        CloudStatus.Text = action == "trash" ? "已移至最近删除。" : "已保存到 iCloud 并核对。";
    }

    private async Task<CloudNotesResult?> RequestCloudAsync(NotesQuery query)
    {
        if (CloudBusy || !CloudConnected || cloudManager == null || cloudAccount == null || cloudId == null) return null;
        CancelCloudRefresh();
        using var stop = new CancellationTokenSource();
        cloudRequest = stop;
        cloudWriting = query.Mutation;
        CloudControls();
        CloudStatus.Text = query.Mutation ? "正在保存并核对…" : "正在读取…";
        try
        {
            if (query.Action == "trash" && CloudUndo != null &&
                !await CloudUndo("移至最近删除 · " + cloudNote?.Title, stop.Token))
            { CloudStatus.Text = "已撤销。"; return null; }
            var result = await cloudManager.NotesAsync(cloudAccount, cloudId, query, stop.Token);
            if (closed || stop.IsCancellationRequested || !CloudConnected || !CloudVisible) return null;
            cloudHandle = result.Handle;
            CloudStatus.Text = "";
            return result;
        }
        catch (OperationCanceledException)
        {
            if (CloudVisible && !stop.IsCancellationRequested) CloudStatus.Text = "读取或等待已取消。";
        }
        catch (Exception e)
        {
            if (!CloudVisible || stop.IsCancellationRequested) return null;
            string code = e is ReminderException ex ? ex.Code : query.Mutation ? "uncertain" : "network";
            if (code == "uncertain") cloudUncertain = true;
            if (archive != null && code is "network" or "cloud" or "rate") cloudSyncError = CloudError(code);
            if (code == "conflict" && query.Mutation) cloudConflict = true;
            CloudStatus.Text = CloudError(code);
        }
        finally
        {
            cloudRequest = null;
            cloudWriting = false;
            if (!closed)
            {
                CloudControls();
                if (!CanBrowse && !CloudDirty && CloudVisible) { if (archive != null) ResetCloud(); else LeaveCloud(); }
                if (syncAfterApproval) _ = Dispatcher.BeginInvoke(ResumeCloudSync);
            }
        }
        return null;
    }
}
