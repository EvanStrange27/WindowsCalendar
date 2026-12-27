using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private ReminderManager? cloudManager;
    private ReminderAccount? cloudAccount;
    private Action? connectCloud;
    private string? cloudId, cloudHandle, cloudFolder, cloudCreating;
    private CloudNote? cloudNote;
    private CloudFolder[] cloudFolders = [];
    private List<CloudNote> cloudRows = [];
    private CancellationTokenSource? cloudRequest;
    private bool cloudDrawing, cloudLoading, cloudUncertain, cloudWriting;
    private AppMenu? cloudMenu;
    internal bool CloudActive => CloudVisible;
    internal Func<string, CancellationToken, Task<bool>>? CloudUndo { get; init; }
    internal Func<string, bool>? ConfirmCloud { get; set; }
    private bool CloudConnected => cloudManager?.CanReadNotes == true && cloudAccount?.Live == true &&
        cloudId != null && cloudAccount.Saved?.Account == cloudId;
    private bool CloudHasNote => cloudNote != null || cloudCreating != null;
    private bool CloudDirty => CloudHasNote && !CloudTitle.IsReadOnly &&
        (CloudTitle.Text != (cloudNote?.Title ?? "") || CloudBody.Text.ReplaceLineEndings("\n") != (cloudNote?.Body ?? ""));
    private bool CloudBusy => cloudRequest != null;
    private bool CloudAvailable => CloudConnected && cloudHandle != null && !CloudBusy && !cloudUncertain;

    partial void ConfigureCloud(StackPanel sources)
    {
        CloudFind.TextChanged += (_, _) => { if (!cloudDrawing) DrawCloudRows(); };
        CloudList.SelectionChanged += async (_, _) =>
        {
            if (cloudDrawing || !CloudVisible || CloudList.SelectedItem is not NoteRow item ||
                item.Id == cloudNote?.Id) return;
            await SelectCloudNoteAsync(item.Id);
        };
        CloudTitle.TextChanged += (_, _) => CloudEdited();
        CloudBody.TextChanged += (_, _) => CloudEdited();
        CloudTitle.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CloudBody.Focus(); e.Handled = true; }
        };
        CloudReload.Click += async (_, _) =>
        {
            if (cloudAccount is { } account) await BrowseCloudAsync(account, true);
        };
        CloudNew.Click += (_, _) => PickCloudFolder(true);
        CloudCopy.Click += (_, _) => CopyCloudNote();
        CloudSave.Click += async (_, _) => await WriteCloudAsync(cloudCreating != null ? "create" : "update");
        CloudMove.Click += (_, _) => PickCloudFolder(false);
        CloudTrash.Click += async (_, _) => await WriteCloudAsync("trash");
        PreviewKeyDown += async (_, e) =>
        {
            if (!CloudVisible || Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.S && CloudSave.IsEnabled) { e.Handled = true; await WriteCloudAsync(cloudCreating != null ? "create" : "update"); }
            if (e.Key == Key.N && CloudNew.IsEnabled) { e.Handled = true; PickCloudFolder(true); }
            if (e.Key == Key.F) { e.Handled = true; CloudFind.Focus(); CloudFind.SelectAll(); }
        };
        Closed += (_, _) => ResetCloud();
    }

    internal void SetCloud(ReminderManager? manager, Action? connect = null)
    {
        cloudManager = manager;
        connectCloud = connect;
        if (CloudVisible && !CloudConnected)
        {
            cloudMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
            cloudRequest?.Cancel();
            if (!CloudBusy && !CloudDirty) LeaveCloud();
            else
            {
                cloudHandle = null;
                cloudRows.Clear();
                cloudFolders = [];
                DrawCloudRows();
                CloudStatus.Text = "连接已暂停。可拷贝当前文字到本机，重新读取后再编辑原件。";
                CloudControls();
            }
        }
        DrawCloudSources();
    }

    private void DrawCloudSources()
    {
        Sources.Children.Clear();
        if (cloudManager is not { Active: true } manager) return;
        Button Add(string title, string glyph, bool selected = false, int level = 0)
        {
            var row = new DockPanel { Margin = new(Math.Min(level, 4) * 10, 0, 0, 0) };
            var icon = AppMenu.Symbol(glyph, 15);
            icon.Margin = new(1, 0, 7, 0);
            icon.SetResourceReference(TextBlock.ForegroundProperty, "NotesGold");
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis });
            var button = new Button { Style = (Style)FindResource("Folder"), Content = row, ToolTip = title };
            if (selected) button.SetResourceReference(BackgroundProperty, "NotesSelected");
            AutomationProperties.SetName(button, title);
            Sources.Children.Add(button);
            return button;
        }

        foreach (var pair in manager.DisplayOrder().Where(p => p.Account.Live && manager.CanReadNotes))
        {
            var account = pair.Account;
            bool active = CloudVisible && cloudAccount == account && CloudConnected;
            string name = $"iCloud · 账户 {pair.Number}";
            var entry = Add(name, "\uE753", active && cloudFolder == null);
            entry.ToolTip = $"{account.Name} · 点按读取此账户的备忘录列表。选中一条后才读取正文。";
            entry.Click += async (_, _) =>
            {
                if (active && cloudHandle != null) ShowCloudFolder(null);
                else await BrowseCloudAsync(account);
            };
            if (!active) continue;
            var seen = new HashSet<string>();
            var nodes = cloudFolders.Where(f => !f.Trash).ToLookup(f => f.Parent);
            void AddFolderRow(CloudFolder f, int depth)
            {
                if (!seen.Add(f.Id)) return;
                var child = Add(f.Trash ? "最近删除" : f.Name, f.Trash ? "\uE74D" : "\uE8B7", cloudFolder == f.Id, depth);
                child.Click += (_, _) => ShowCloudFolder(f.Id);
                if (depth < 8) foreach (var nested in nodes[f.Id]) AddFolderRow(nested, depth + 1);
            }
            foreach (var f in nodes[null]) AddFolderRow(f, 1);
            foreach (var f in cloudFolders.OrderBy(f => f.Trash)) AddFolderRow(f, 1);
        }
        if (Sources.Children.Count == 0 && connectCloud != null)
        {
            var connect = Add("连接 iCloud…", "\uE753");
            connect.ToolTip = "备忘录使用 iCloud 提醒事项的登录会话，登录后可单独读取。";
            connect.Click += (_, _) => connectCloud?.Invoke();
        }
    }

    private void DrawCloudRows()
    {
        var names = cloudFolders.ToDictionary(f => f.Id, f => f.Name);
        var query = CloudFind.Text.Trim();
        var rows = cloudRows.Where(n => cloudFolder == null ? !n.Trash : n.Folder == cloudFolder)
            .Where(n => n.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                n.Snippet.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(n => n.Modified)
            .Select(n =>
            {
                var date = n.Modified?.LocalDateTime;
                string time = date?.ToString(date?.Date == DateTime.Today ? "HH:mm" : "M月d日", Chinese) ?? "";
                return new NoteRow(n.Id, n.Locked ? "已锁定" : n.Title.Length == 0 ? "无标题" : n.Title,
                    n.Locked ? "在原设备解锁" : n.Snippet.Length == 0 ? "无附加文本" : n.Snippet, "", time, "",
                    n.Folder is { } id ? names.GetValueOrDefault(id, "") : "",
                    cloudFolder == null ? Visibility.Visible : Visibility.Collapsed);
            }).ToList();
        cloudDrawing = true;
        CloudList.ItemsSource = rows;
        CloudList.SelectedValue = cloudNote?.Id;
        cloudDrawing = false;
        CloudNoRows.Visibility = rows.Count == 0 && !CloudBusy ? Visibility.Visible : Visibility.Collapsed;
        CloudNoRows.Text = query.Length == 0 ? "没有备忘录" : "没有搜索结果";
    }

    private void ShowCloudFolder(string? id)
    {
        if (CloudBusy || !CloudConnected || !ReleaseCloudInput()) return;
        cloudFolder = id;
        ClearCloudSelection();
        CloudFind.Clear();
        DrawCloudRows();
        DrawCloudSources();
    }

    private void ClearCloudSelection(string empty = "选择一条备忘录")
    {
        cloudCreating = null;
        cloudNote = null;
        CloudTitle.Clear();
        CloudBody.Clear();
        CloudStamp.Text = CloudStatus.Text = "";
        CloudEmptyText.Text = empty;
        CloudControls();
    }

    private void CloudEdited()
    {
        if (cloudLoading || !CloudVisible || !CloudHasNote) return;
        if (!cloudUncertain && CloudConnected && !CloudBusy)
            CloudStatus.Text = CloudDirty ? "尚未保存到 iCloud" : "";
        CloudControls();
    }

    private void CloudControls()
    {
        var selected = cloudNote;
        bool ready = CloudAvailable, writable = ready && selected is { Editable: true } && !CloudDirty;
        CloudNew.IsEnabled = ready && cloudFolders.Any(f => !f.Trash);
        CloudCopy.IsEnabled = store.Available && !CloudBusy && CloudHasNote &&
            (!string.IsNullOrWhiteSpace(CloudTitle.Text) || !string.IsNullOrWhiteSpace(CloudBody.Text));
        CloudSave.IsEnabled = ready && CloudDirty && !string.IsNullOrWhiteSpace(CloudTitle.Text);
        CloudMove.IsEnabled = writable && cloudFolders.Any(f => !f.Trash && f.Id != selected!.Folder);
        CloudMove.ToolTip = selected?.Trash == true ? "恢复到文件夹" : "移至文件夹";
        CloudMove.Content = selected?.Trash == true ? "\uE7A7" : "\uE8DE";
        AutomationProperties.SetName(CloudMove, CloudMove.ToolTip.ToString()!);
        CloudTrash.IsEnabled = writable && selected!.Trash == false;
        CloudDraft.Visibility = CloudHasNote ? Visibility.Visible : Visibility.Collapsed;
        CloudEmpty.Visibility = CloudHasNote ? Visibility.Collapsed : Visibility.Visible;
        CloudDraft.IsEnabled = !CloudBusy;
        CloudList.IsEnabled = !CloudBusy;
        CloudReload.IsEnabled = !CloudBusy && CloudConnected;
        CloudNoRows.Visibility = CloudList.Items.Count == 0 && !CloudBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PresentCloudNote(CloudNote? note, string? createIn = null)
    {
        cloudLoading = true;
        cloudNote = note;
        cloudCreating = createIn;
        CloudTitle.Text = note?.Title ?? "";
        CloudBody.Text = note?.Body ?? "";
        // WPF text undo must never reveal the previous account or previous selection.
        foreach (var field in new[] { CloudTitle, CloudBody })
        {
            field.IsUndoEnabled = false;
            field.IsUndoEnabled = true;
            field.IsReadOnly = note != null && (!note.Editable || note.Trash);
            field.Select(0, 0);
        }
        CloudBody.ScrollToHome();
        string folder = cloudFolders.FirstOrDefault(f => f.Id == (createIn ?? note?.Folder))?.Name ?? "iCloud";
        CloudStamp.Text = folder + "   " + (note?.Modified?.LocalDateTime.ToString("yyyy年M月d日 HH:mm", Chinese) ?? "新建备忘录");
        CloudStatus.Text = note is { Trash: true } ? "最近删除 · 恢复到文件夹后可继续编辑。" :
            note is { Editable: false } ? "只读文字预览。格式、共享内容与附件请在原设备中管理。" :
            note == null ? "输入标题和正文，按 Ctrl+S 保存到 iCloud。" : "";
        cloudLoading = false;
        CloudControls();
        DrawCloudRows();
        if (note == null) CloudTitle.Focus();
    }
}
