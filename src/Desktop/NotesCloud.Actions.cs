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
        cloudMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
        cloudMenu = null;
        cloudRequest?.Cancel();
        cloudAccount = null;
        cloudId = cloudHandle = cloudFolder = null;
        cloudUncertain = false;
        cloudRows.Clear();
        cloudFolders = [];
        CloudFind.Clear();
        ClearCloudSelection();
        foreach (var field in new[] { CloudTitle, CloudBody, CloudFind })
        {
            field.IsUndoEnabled = false;
            field.IsUndoEnabled = true;
        }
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

    private bool ReleaseCloudInput()
    {
        if (cloudWriting) return false;
        if (!CloudDirty) return true;
        var answer = MessageBox.Show(this, "当前文字尚未保存到 iCloud。要把它作为新备忘录保存在本机吗？\n" +
            "选择“否”将放弃这些修改。", "备忘录", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Cancel || answer == MessageBoxResult.Yes && ImportCurrent() == null) return false;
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

    internal async Task BrowseCloudAsync(ReminderAccount account, bool keepFolder = false)
    {
        if (CloudBusy || cloudManager?.CanReadNotes != true || !account.Live ||
            account.Saved?.Account is not { } identity || !ReleaseCloudInput() || !EnterCloud()) return;
        var prior = keepFolder && account == cloudAccount ? cloudFolder : null;
        ResetCloud();
        cloudAccount = account;
        cloudId = identity;
        DrawCloudSources();
        ClearCloudSelection("正在读取备忘录列表…");
        var result = await RequestCloudAsync(new("browse"));
        if (result == null)
        {
            if (CloudVisible && CloudConnected) CloudEmptyText.Text = "未能读取备忘录";
            return;
        }
        cloudFolders = result.Folders;
        cloudFolder = cloudFolders.Any(f => f.Id == prior) ? prior : null;
        cloudRows = result.Rows.ToList();
        ClearCloudSelection(cloudRows.Count == 0 ? "没有备忘录" : "选择一条备忘录");
        DrawCloudSources();
        DrawCloudRows();
    }

    internal async Task SelectCloudNoteAsync(string id)
    {
        if (CloudBusy || !CloudConnected || !ReleaseCloudInput()) { DrawCloudRows(); return; }
        if (cloudRows.FirstOrDefault(n => n.Id == id) is not { } item) return;
        if (item.Locked) { ClearCloudSelection("已锁定 · 请在原设备查看"); return; }
        if (cloudHandle == null) return;
        ClearCloudSelection("正在读取备忘录…");
        var result = await RequestCloudAsync(new("open", cloudHandle, id));
        if (result?.Selected is { } note) PresentCloudNote(note);
        else if (CloudVisible && CloudConnected)
        {
            CloudEmptyText.Text = "未能打开备忘录";
            DrawCloudRows();
        }
    }

    private void PickCloudFolder(bool create)
    {
        if (!CloudAvailable || !create && !CloudMove.IsEnabled) return;
        if (create && cloudFolders.Any(f => f.Id == cloudFolder && !f.Trash))
        { NewCloudNote(cloudFolder!); return; }
        var choices = cloudFolders.Where(f => !f.Trash && (create || f.Id != cloudNote?.Folder)).ToArray();
        if (create && choices.Length == 1) { NewCloudNote(choices[0].Id); return; }
        var menu = new AppMenu { PlacementTarget = create ? CloudNew : CloudMove, Placement = PlacementMode.Bottom };
        cloudMenu = menu;
        foreach (var target in choices)
        {
            string name = target.Name;
            if (target.Parent is { } id && cloudFolders.FirstOrDefault(f => f.Id == id) is { } parent)
                name = parent.Name + "  /  " + name;
            menu.Add(name, "\uE8B7", async () =>
            {
                if (create) NewCloudNote(target.Id);
                else await WriteCloudAsync(cloudNote?.Trash == true ? "restore" : "move", target.Id);
            });
        }
        menu.IsOpen = true;
    }

    internal void NewCloudNote(string id)
    {
        if (!CloudAvailable || !cloudFolders.Any(f => !f.Trash && f.Id == id) || !ReleaseCloudInput()) return;
        cloudFolder = id;
        CloudFind.Clear();
        PresentCloudNote(null, id);
        DrawCloudSources();
    }

    internal async Task WriteCloudAsync(string action, string? destination = null)
    {
        if (!CloudAvailable) return;
        var item = cloudNote;
        string? title = null, body = null;
        string verb;
        if (action is "create" or "update")
        {
            if (!CloudSave.IsEnabled || (action == "create") != (cloudCreating != null)) return;
            title = CloudTitle.Text.Trim();
            body = CloudBody.Text.ReplaceLineEndings("\n");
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
        int number = cloudManager!.DisplayOrder().First(p => p.Account == cloudAccount).Number;
        string name = title ?? item!.Title;
        string message = $"iCloud · 账户 {number} · {cloudAccount!.Name}  /  {target?.Name}\n\n" +
            $"{verb}「{name}」？\n此操作会同步到使用该账户的其他设备。";
        var query = new NotesQuery(action, cloudHandle, item?.Id, item?.Version, destination, title, body);
        if (!(ConfirmCloud?.Invoke(message) ?? (MessageBox.Show(this, message, "确认备忘录修改",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK)) ||
            !CloudAvailable || query.Handle != cloudHandle || item != cloudNote) return;
        var result = await RequestCloudAsync(query);
        if (result?.Selected is not { } saved) return;
        cloudRows.RemoveAll(r => r.Id == saved.Id);
        cloudRows.Add(saved with { Body = null, Version = null, Editable = false });
        if (action is "move" or "restore" or "create") cloudFolder = saved.Folder;
        if (action == "trash") { ClearCloudSelection(); DrawCloudRows(); }
        else PresentCloudNote(saved);
        DrawCloudSources();
        CloudStatus.Text = action == "trash" ? "已移至最近删除。" : "已保存到 iCloud 并核对。";
    }

    private async Task<CloudNotesResult?> RequestCloudAsync(NotesQuery query)
    {
        if (CloudBusy || !CloudConnected || cloudManager == null || cloudAccount == null || cloudId == null) return null;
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
        catch (OperationCanceledException) { CloudStatus.Text = "读取或等待已取消。"; }
        catch (Exception e)
        {
            string code = e is ReminderException ex ? ex.Code : query.Mutation ? "uncertain" : "network";
            if (code == "uncertain" || code == "conflict" && query.Mutation) cloudUncertain = true;
            CloudStatus.Text = code switch
            {
                "identity" or "expired" or "consent" => "会话不可用，请在设置中核对 iCloud 提醒事项的登录状态。",
                "complex" or "readonly" => "此内容无法完整处理。请在原设备查看或编辑。",
                "lockedNote" => "已锁定，请在原设备查看。",
                "uncertain" => "保存结果待核对。请刷新列表并检查原件，勿重复提交。",
                "conflict" => "原件已变化。请先拷贝当前文字到本机，再重新读取。",
                "limit" or "pagination" => "当前无法完整读取此账户的列表。",
                "input" => "请检查标题、正文长度和目标文件夹。",
                _ => "iCloud 备忘录暂时无法访问。请核对登录、网页访问权限和网络。"
            };
        }
        finally
        {
            cloudRequest = null;
            cloudWriting = false;
            if (!closed)
            {
                CloudControls();
                if (!CloudConnected && !CloudDirty && CloudVisible) LeaveCloud();
            }
        }
        return null;
    }
}
