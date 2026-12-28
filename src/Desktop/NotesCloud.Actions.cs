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
        CancelOpen();
        cloudAccount = null;
        cloudId = cloudHandle = cloudFolder = null;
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
                result = store.Import(CloudTitle.Text, CloudBody.Capture().Readable())))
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
        // Only the plain text of an explicitly requested copy leaves this notebook.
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
        CloudStatus.Text = "仅拷贝文字，图片和格式仍在本机。";
    }

    private bool ReleaseCloudInput()
    {
        if (!StageInput(leaving: true)) return false;
        CancelOpen();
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

    internal async Task BrowseCloudAsync(ReminderAccount account, bool preferArchive = false)
    {
        if (cloudSync == null || (archive == null ? cloudManager?.CanReadNotes != true || !account.Live : cloudManager?.Active != true) ||
            account.Saved?.Account is not { } identity || !ReleaseCloudInput() || !EnterCloud()) return;
        ResetCloud();
        ShowArchive(account, identity);
        if (!CloudConnected) return;
        if (!preferArchive || !hasCatalog || cloudHandle == null ||
            DateTimeOffset.Now - lastCloudSync >= TimeSpan.FromMinutes(3))
            await RefreshCloudAsync();
    }

    internal async Task SelectCloudNoteAsync(string id)
    {
        if (!CanBrowse || !ReleaseCloudInput()) { DrawCloudRows(); return; }
        if (cloudRows.FirstOrDefault(n => n.Id == id) is not { } item) return;
        CancelCloudRefresh();
        if (item.Locked) { ClearCloudSelection("已锁定 · 请在原设备查看"); return; }
        var local = Snapshot();
        bool staged = local?.Outbox.Any(c => c.Id == id) == true;
        if (local?.Opened.FirstOrDefault(n => n.Id == id && (staged || NotesArchive.SameVersion(n, item))) is { } cached)
        {
            PresentCloudNote(cached);
            bool complete = cached.Editable && cached.Paper is { } paper && !paper.Objects.Any(o => o.TablePreview);
            if (staged || !CloudConnected || complete ||
                cloudId != null && inspected.Contains((cloudId, id, cached.Revision))) return;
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
            if (cloudNote?.Id != id) ClearCloudSelection("这条备忘录尚未存档，请联网后打开。");
            return;
        }
        if (cloudNote?.Id != id) ClearCloudSelection(item.Title);
        var result = await OpenCloudAsync(id);
        if (result?.Selected is { } note)
        {
            RememberCloudNote(note);
            PresentCloudNote(Snapshot()?.Opened.FirstOrDefault(n => n.Id == id) ?? note);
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

    private void CancelOpen()
    {
        var pending = cloudRequest;
        cloudRequest = null;
        pending?.Cancel();
    }

    private async Task<CloudNotesResult?> OpenCloudAsync(string id)
    {
        if (!CloudConnected || cloudManager == null || cloudAccount == null || cloudId == null || cloudHandle == null)
            return null;
        CancelOpen();
        using var stop = new CancellationTokenSource();
        cloudRequest = stop;
        CloudControls();
        try
        {
            var result = await cloudManager.NotesAsync(cloudAccount, cloudId, new("open", cloudHandle, id, Structured: true), stop.Token);
            if (closed || stop.IsCancellationRequested || !CloudConnected || !CloudVisible) return null;
            cloudHandle = result.Handle;
            CloudStatus.Text = "";
            return result;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!closed && CloudVisible && !stop.IsCancellationRequested)
                CloudEmptyText.Text = CloudError(e is ReminderException ex ? ex.Code : "network");
        }
        finally
        {
            if (cloudRequest == stop)
            {
                cloudRequest = null;
                if (!closed) CloudControls();
                if (syncAfterApproval) _ = Dispatcher.BeginInvoke(ResumeCloudSync);
            }
        }
        return null;
    }
}
