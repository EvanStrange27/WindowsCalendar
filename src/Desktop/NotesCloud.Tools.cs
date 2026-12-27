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
        CloudCheck.Click += (_, _) => ListParagraph("☐ ");
        CloudFormat.Click += (_, _) => ShowToolsMenu(CloudFormat, FormatMenu());
        CloudTable.Click += (_, _) =>
        {
            var menu = new AppMenu();
            menu.Add("两列文本表格", "\uE80A", () => InsertTable(2));
            menu.Add("三列文本表格", "\uE80A", () => InsertTable(3));
            ShowToolsMenu(CloudTable, menu);
        };
        CloudInsertLink.Click += (_, _) =>
        {
            var menu = new AppMenu();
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
                    if (CloudTable.Visibility != Visibility.Visible) menu.Add("插入文本表格", "\uE80A", () => InsertTable(2));
                    if (CloudInsertLink.Visibility != Visibility.Visible) menu.Add("粘贴网页链接", "\uE71B", PasteLink);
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
        CloudBody.PreviewKeyDown += (_, e) =>
        {
            if (composing || e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || CloudBody.IsReadOnly ||
                CloudBody.SelectionLength != 0) return;
            int at = CloudBody.CaretIndex;
            string previous = CloudBody.Text[..at];
            string line = previous[(previous.LastIndexOf('\n') + 1)..];
            var marker = Marker(line, out int number);
            if (marker.Length == 0) return;
            e.Handled = true;
            if (line == marker) { CloudBody.Select(at - marker.Length, marker.Length); InsertBody(""); }
            else InsertBody("\r\n" + (number > 0 ? $"{number + 1}. " : marker == "☑ " ? "☐ " : marker));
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
        menu.Add("核对清单", "\uE73A", () => ListParagraph("☐ "));
        menu.Add("项目符号列表", "\uE8FD", () => ListParagraph("• "));
        menu.Add("短划线列表", "\uE738", () => ListParagraph("– "));
        menu.Add("编号列表", "\uE8FD", () => ListParagraph("1. "));
        menu.Add("移除列表标记", "\uE8E6", () => ListParagraph(""));
    }

    private static string Marker(string line, out int number)
    {
        number = 0;
        foreach (var prefix in new[] { "☐ ", "☑ ", "• ", "– " })
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return prefix;
        int dot = line.IndexOf(". ", StringComparison.Ordinal);
        if (dot is > 0 and < 8 && line[..dot].All(char.IsAsciiDigit) &&
            int.TryParse(line[..dot], out int value) && value > 0)
        {
            number = value;
            return line[..(dot + 2)];
        }
        return "";
    }

    private void ListParagraph(string marker)
    {
        if (!CloudHasNote || CloudBody.IsReadOnly) return;
        var text = CloudBody.Text;
        int start = CloudBody.SelectionStart, stop = start + CloudBody.SelectionLength;
        int lineStart = text[..start].LastIndexOf('\n') + 1;
        if (stop > start && text[stop - 1] == '\n') stop--;
        int end = text.IndexOf('\n', stop);
        if (end < 0) end = text.Length;
        if (end > lineStart && text[end - 1] == '\r') end--;
        var lines = text[lineStart..end].ReplaceLineEndings("\n").Split('\n');
        int offset = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string old = Marker(lines[i], out _);
            string next = marker switch
            {
                "☐ " when old == "☐ " => "☑ ",
                "1. " => $"{i + 1}. ",
                _ => marker
            };
            if (i == 0) offset = next.Length - old.Length;
            lines[i] = next + lines[i][old.Length..];
        }
        bool single = CloudBody.SelectionLength == 0;
        CloudBody.Select(lineStart, end - lineStart);
        InsertBody(string.Join("\r\n", lines));
        if (single)
            CloudBody.Select(Math.Clamp(start + offset, lineStart, CloudBody.Text.Length), 0);
    }

    private void InsertTable(int columns)
    {
        var header = columns == 2 ? "项目\t内容" : "项目\t内容\t备注";
        var start = CloudBody.SelectionStart;
        bool newline = start > 0 && CloudBody.Text[start - 1] != '\n';
        InsertBody((newline ? "\r\n" : "") + header + "\r\n" + new string('\t', columns - 1));
        CloudBody.CaretIndex = Math.Max(0, CloudBody.CaretIndex - columns + 1);
    }

    private void InsertBody(string text)
    {
        if (!CloudHasNote || CloudBody.IsReadOnly) return;
        int start = CloudBody.SelectionStart;
        int kept = CloudBody.Text.Length - CloudBody.SelectionLength;
        if (text.ReplaceLineEndings("\r\n").Length + kept > CloudBody.MaxLength)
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
            if (text.Length <= 4096 && !text.Any(char.IsControl) && Uri.TryCreate(text, UriKind.Absolute, out var url) &&
                url.Scheme is "https" or "http" && url.UserInfo.Length == 0) InsertBody(text);
            else CloudStatus.Text = "请先拷贝网页链接。";
        }
        catch (System.Runtime.InteropServices.ExternalException) { CloudStatus.Text = "剪贴板正忙。"; }
    }

    private string FullText => CloudTitle.Text + (CloudBody.Text.Length > 0 ? "\r\n" + CloudBody.Text : "");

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
