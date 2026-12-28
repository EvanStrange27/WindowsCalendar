using System.IO;
using System.Text;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private void ConfigureCloudTools()
    {
        CloudTools.SizeChanged += (_, _) => FitCloudTools();
        CloudReload.Click += (_, _) =>
        {
            var menu = new AppMenu();
            menu.Add("按修改日期排序", "\uE823", () => { alphabetical = false; DrawCloudRows(); }).IsChecked = !alphabetical;
            menu.Add("按标题排序", "\uE8AB", () => { alphabetical = true; DrawCloudRows(); }).IsChecked = alphabetical;
            menu.Divide();
            menu.Add("搜索备忘录", "\uE721", () => ShowCloudSearch(true));
            menu.Add("刷新备忘录", "\uE72C", async () => await RefreshCloudAsync());
            ShowToolsMenu(CloudReload, menu);
        };
        CloudCheck.Click += (_, _) => CloudBody.ParagraphFormat(103, true);
        CloudFormat.Click += (_, _) => ShowToolsMenu(CloudFormat, FormatMenu());
        CloudTable.Click += (_, _) => CloudBody.InsertTable();
        CloudInsertLink.Click += (_, _) =>
        {
            var menu = new AppMenu();
            AddAttachments(menu);
            menu.Add("添加或编辑链接…", "\uE71B", CloudBody.EditLink).InputGestureText = "Ctrl+K";
            menu.Add("粘贴网页链接", "\uE71B", PasteLink);
            menu.Add("插入文本文件…", "\uE8A5", InsertFile);
            menu.Add("插入当前时间", "\uE823", () => InsertBody(DateTime.Now.ToString("yyyy年M月d日 HH:mm")));
            ShowToolsMenu(CloudInsertLink, menu);
        };
        CloudShare.Click += (_, _) =>
        {
            var menu = new AppMenu();
            menu.Add("拷贝全文", "\uE8C8", CopyText);
            menu.Add("导出为文本…", "\uE74E", ExportText);
            ShowToolsMenu(CloudShare, menu);
        };
        CloudMore.Click += (_, _) =>
        {
            var menu = new AppMenu();
            if (CloudHasNote)
            {
                menu.Add("在备忘录中查找", "\uE721", () => { FocusEditor(true); PageFind.Focus(); PageFind.SelectAll(); });
                if (CloudShare.Visibility != Visibility.Visible) menu.Add("拷贝全文", "\uE8C8", CopyText);
                if (!CloudBody.IsReadOnly)
                {
                    if (CloudFormat.Visibility != Visibility.Visible) AddFormats(menu);
                    if (CloudTable.Visibility != Visibility.Visible) menu.Add("插入表格", "\uE80A", () => CloudBody.InsertTable());
                    if (CloudInsertLink.Visibility != Visibility.Visible)
                    {
                        AddAttachments(menu);
                        menu.Add("添加或编辑链接…", "\uE71B", CloudBody.EditLink).InputGestureText = "Ctrl+K";
                        menu.Add("粘贴网页链接", "\uE71B", PasteLink);
                    }
                }
                if (CloudMove.IsEnabled) AddMoves(menu);
                if (CloudTrash.IsEnabled)
                {
                    menu.Divide();
                    menu.Add("移至最近删除", "\uE74D", async () => await WriteCloudAsync("trash"), destructive: true);
                }
            }
            else menu.Add("新建备忘录", "\uE70F", () => PickCloudFolder(true), CloudNew.IsEnabled);
            ShowToolsMenu(CloudMore, menu);
        };
    }

    private void FitCloudTools()
    {
        if (CloudTools == null || CloudTools.ActualWidth <= 0) return;
        double w = CloudTools.ActualWidth;
        Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        bool wide = w >= 608;
        CloudSearch.Visibility = When(!editorOnly && w >= 365);
        CloudMove.Visibility = CloudTrash.Visibility = When(wide);
        CloudCopy.Visibility = When(archive == null && wide);
        CloudShare.Visibility = When(w >= 316);
        CloudTable.Visibility = When(w >= 354);
        CloudInsertLink.Visibility = When(w >= 410);
        CloudFormat.Visibility = When(w >= 464);
        CloudTitle.FontSize = editorOnly || CloudDraft.ActualWidth > 460 ? 28 : 25;
    }

    private void ShowToolsMenu(Button button, AppMenu menu)
    {
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        cloudMenu = menu;
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (cloudMenu == menu) cloudMenu = null;
            ResumeCloudSync();
        });
        menu.IsOpen = true;
    }

    private void AddMoves(AppMenu menu)
    {
        var move = menu.Add(cloudNote?.Trash == true ? "恢复到文件夹" : "移至文件夹", "\uE8DE");
        var directory = cloudFolders.ToDictionary(f => f.Id);
        var account = cloudId;
        var original = cloudNote?.Id;
        foreach (var folder in CloudDestinations(false))
        {
            var option = new MenuItem { Header = NotesCloudText.FolderPath(folder, directory), Icon = AppMenu.Symbol("\uE8B7") };
            option.Click += async (_, _) =>
            {
                if (account != cloudId || original != cloudNote?.Id) return;
                if (cloudCreating != null) { cloudCreating = cloudFolder = folder.Id; UpdateCloudStamp(); DrawCloudSources(); DrawCloudRows(); }
                else await TransferCloudNoteAsync(folder);
            };
            move.Items.Add(option);
        }
    }

    private AppMenu FormatMenu()
    {
        var menu = new AppMenu();
        AddFormats(menu);
        return menu;
    }

    private void AddFormats(AppMenu menu)
    {
        menu.Add("标题", "\uE8D2", () => CloudBody.ParagraphFormat(0));
        menu.Add("小标题", "\uE8D2", () => CloudBody.ParagraphFormat(1));
        menu.Add("正文", "\uE8D2", () => CloudBody.ParagraphFormat(3));
        menu.Add("等宽", "\uE943", () => CloudBody.ParagraphFormat(4));
        menu.Divide();
        menu.Add("粗体   Ctrl+B", "\uE8DD", () => CloudBody.Format(1));
        menu.Add("斜体   Ctrl+I", "\uE8DB", () => CloudBody.Format(2));
        menu.Add("下划线   Ctrl+U", "\uE8DC", () => CloudBody.Format(4));
        menu.Add("删除线", "\uEDE0", () => CloudBody.Format(8));
        menu.Divide();
        menu.Add("核对清单", "\uE73A", () => CloudBody.ParagraphFormat(103, true));
        menu.Add("项目符号列表", "\uE8FD", () => CloudBody.ParagraphFormat(100, true));
        menu.Add("短划线列表", "\uE738", () => CloudBody.ParagraphFormat(101, true));
        menu.Add("编号列表", "\uE8FD", () => CloudBody.ParagraphFormat(102, true));
        menu.Add("插入三列表格", "\uE80A", () => CloudBody.InsertTable(3));
    }

    private void AddAttachments(AppMenu menu)
    {
        menu.Add("插入图片…", "\uEB9F", () => PickAttachment(true));
        menu.Add("附加文件…", "\uE723", () => PickAttachment(false));
        menu.Divide();
    }

    private void PickAttachment(bool image)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = image ? "插入图片" : "附加文件", Multiselect = true, CheckFileExists = true, AddToRecent = false,
            Filter = image ? "图片|*.jpg;*.jpeg;*.png;*.gif" : "所有文件|*.*"
        };
        var owner = cloudId;
        var target = cloudNote?.Id ?? previewId;
        if (picker.ShowDialog(this) != true || owner != cloudId || target != (cloudNote?.Id ?? previewId) ||
            !CloudVisible || !CanBrowse || !CloudHasNote || CloudBody.IsReadOnly) return;
        CloudBody.AddFiles(picker.FileNames);
    }

    private async System.Threading.Tasks.Task SaveAttachmentAsync(CloudPiece item)
    {
        var target = cloudNote;
        var owner = cloudId;
        var name = Path.GetFileName(item.Name ?? "附件");
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = "附件另存为", FileName = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
            Filter = "所有文件|*.*", AddToRecent = false, OverwritePrompt = true
        };
        bool Here() => !closed && CloudVisible && CanBrowse && owner == cloudId && target?.Id == cloudNote?.Id;
        try
        {
            if (picker.ShowDialog(this) != true || !Here()) return;
            var data = item.Data;
            if (data == null)
            {
                if (owner == null || target?.Version == null || !CloudConnected || cloudManager == null ||
                    cloudAccount == null || cloudHandle == null || item.Version == null)
                {
                    CloudStatus.Text = "请联网后再下载附件原件。";
                    return;
                }
                var result = await cloudManager.NotesAsync(cloudAccount, owner,
                    new("asset", cloudHandle, target.Id, target.Version, Structured: true,
                        Piece: item.Key, PieceVersion: item.Version), default);
                data = result.Asset;
            }
            if (data != null && Here()) await File.WriteAllBytesAsync(picker.FileName, data);
        }
        catch (Exception ex) when (App.IsStorageError(ex) || ex is ReminderException or OperationCanceledException or ArgumentException)
        {
            if (Here()) CloudStatus.Text = ex is ReminderException { Code: "limit" } ? "暂不支持下载超过 20 MiB 的附件。" :
                "附件未保存。请确认网络、文件位置和备忘录版本。";
        }
    }

    private void InsertBody(string text)
    {
        if (!CloudHasNote || CloudBody.IsReadOnly) return;
        int start = CloudBody.SelectionStart;
        int kept = CloudBody.Text.Length - CloudBody.SelectionLength;
        if (text.ReplaceLineEndings("\n").Length + kept > CloudBody.MaxLength)
        {
            CloudStatus.Text = "文字过长，未插入。请分段粘贴。";
            return;
        }
        CloudBody.Focus();
        CloudBody.SelectedText = text;
        CloudBody.CaretIndex = start + CloudBody.Text.Length - kept;
    }

    private void PasteLink()
    {
        try
        {
            var text = Clipboard.GetText().Trim();
            if (CloudEditor.WebAddress(text) != null) CloudBody.InsertLink(text);
            else CloudStatus.Text = "请先拷贝网页链接。";
        }
        catch (System.Runtime.InteropServices.ExternalException) { CloudStatus.Text = "剪贴板正忙。"; }
    }

    private string FullText => CloudTitle.Text + (CloudBody.Text.Length > 0 ? "\r\n" + CloudBody.Capture().Readable().ReplaceLineEndings("\r\n") : "");

    private void CopyText()
    {
        try { Clipboard.SetText(FullText); }
        catch (System.Runtime.InteropServices.ExternalException) { CloudStatus.Text = "剪贴板正忙。"; }
    }

    private void InsertFile()
    {
        var pick = new Microsoft.Win32.OpenFileDialog { Title = "插入文本内容", Filter = "文本文件|*.txt;*.md" };
        if (pick.ShowDialog(this) != true || !CloudVisible || !CanBrowse || !CloudHasNote) return;
        try
        {
            using var stream = File.OpenRead(pick.FileName);
            if (stream.Length > 65536) { CloudStatus.Text = "文件超过 64 KiB。"; return; }
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            var text = reader.ReadToEnd();
            if (text.Contains('\0')) { CloudStatus.Text = "请选择纯文本文件。"; return; }
            InsertBody(text);
        }
        catch (Exception ex) when (App.IsStorageError(ex) || ex is DecoderFallbackException)
        { CloudStatus.Text = "未能读取文本，请检查文件权限和编码。"; }
    }

    private void ExportText()
    {
        var pick = new Microsoft.Win32.SaveFileDialog { Title = "导出文本", Filter = "文本文件|*.txt", DefaultExt = ".txt" };
        if (pick.ShowDialog(this) != true || !CloudVisible || !CanBrowse || !CloudHasNote) return;
        try { File.WriteAllText(pick.FileName, FullText, Encoding.UTF8); }
        catch (Exception ex) when (App.IsStorageError(ex)) { CloudStatus.Text = "导出未完成，请检查磁盘和目录权限。"; }
    }
}
