using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private ReminderManager? cloudManager;
    private ReminderAccount? cloudAccount;
    private Action? connectCloud;
    private Task? firstBrowse;
    private string? cloudId, cloudHandle, cloudFolder, cloudCreating;
    private readonly HashSet<string> expandedAccounts = [];
    private NotesSync? cloudSync;
    private string? previewId;
    private bool openingDraft;
    private bool alphabetical;
    private CloudNote? cloudNote;
    private CloudFolder[] cloudFolders = [];
    private List<CloudNote> cloudRows = [];
    private CancellationTokenSource? cloudRequest;
    private bool cloudDrawing, cloudLoading, cloudUncertain, cloudConflict;
    private AppMenu? cloudMenu;
    internal bool CloudActive => CloudVisible;
    internal Func<string, CancellationToken, Task<bool>>? CloudUndo { get; init; }
    internal bool CanSubmit => (CloudAvailable || CanDraft) && CloudDirty;
    private bool CloudConnected => cloudManager?.CanReadNotes == true && cloudAccount?.Live == true &&
        cloudManager.Accounts.Contains(cloudAccount) && cloudId != null && cloudAccount.Saved?.Account == cloudId &&
        cloudAccount.Batch?.Account == cloudId;
    private bool CloudHasNote => cloudNote != null || cloudCreating != null;
    private bool CloudDirty => CloudHasNote && !CloudBody.IsReadOnly &&
        (CloudTitle.Text != (cloudNote?.Title ?? "") || !CloudBody.Matches(cloudNote));
    private bool CloudBusy => cloudRequest != null;
    private bool CloudAvailable => CanBrowse && hasCatalog && !CloudBusy && !cloudUncertain && !cloudConflict;

    partial void ConfigureCloud(StackPanel sources)
    {
        ConfigureCloudSync();
        ConfigureCloudGestures();
        CloudListTitle.SizeChanged += (_, _) => CloudCaption();
        CloudSearch.Click += (_, _) => ShowCloudSearch(CloudFind.Visibility != Visibility.Visible);
        CloudFind.TextChanged += (_, _) => { if (!cloudDrawing) DrawCloudRows(); };
        CloudList.SelectionChanged += async (_, _) =>
        {
            if (cloudDrawing || !CloudVisible || CloudList.SelectedItem is not NoteRow item ||
                item.Id == cloudNote?.Id) return;
            await SelectCloudNoteAsync(item.Id);
        };
        CloudTitle.TextChanged += (_, _) => CloudEdited();
        CloudBody.Edited += CloudEdited;
        CloudBody.Problem += text => CloudStatus.Text = text;
        CloudBody.SaveRequested += async item => await SaveAttachmentAsync(item);
        ConfigureTextInput();
        ConfigureCloudTools();
        CloudReconcile.Click += async (_, _) => await ReconcileCloudAsync();
        CloudNew.Click += (_, _) => PickCloudFolder(true);
        CloudCopy.Click += (_, _) => CopyCloudNote();
        CloudMove.Click += (_, _) => PickCloudFolder(false);
        CloudTrash.Click += async (_, _) => await WriteCloudAsync("trash");
        PreviewKeyDown += async (_, e) =>
        {
            if (!CloudVisible) return;
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N)
            {
                e.Handled = true;
                if (AddFolder.IsEnabled) await CreateCloudFolderAsync();
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (e.Key == Key.Escape && CloudFind.Visibility == Visibility.Visible)
                { e.Handled = true; ShowCloudSearch(false); }
                else if (e.Key == Key.F5) { e.Handled = true; await RefreshCloudAsync(); }
                else if (e.Key == Key.Enter && CloudFind.IsKeyboardFocused && CloudList.Items.Count > 0)
                {
                    e.Handled = true;
                    CloudList.SelectedIndex = 0;
                    if (CloudList.SelectedItem != null) CloudList.ScrollIntoView(CloudList.SelectedItem);
                    CloudList.Focus();
                }
                else if (e.Key == Key.Delete && CloudList.IsKeyboardFocusWithin && CloudTrash.IsEnabled)
                { e.Handled = true; await WriteCloudAsync("trash"); }
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key == Key.S && CanSubmit) { e.Handled = true; await WriteCloudAsync(cloudCreating != null ? "create" : "update"); }
            if (e.Key == Key.N && CloudNew.IsEnabled) { e.Handled = true; PickCloudFolder(true); }
            if (e.Key == Key.F) { e.Handled = true; ShowCloudSearch(true); }
            if (e.Key == Key.D0) { e.Handled = true; SetSidebar(LeftPane.Width.Value == 0); }
            if (e.Key == Key.R) { e.Handled = true; await RefreshCloudAsync(); }
        };
        Closed += (_, _) =>
        {
            UnbindSync();
            ResetCloud();
        };
    }

    private void ShowCloudSearch(bool show)
    {
        if (show && editorOnly) FocusEditor(false);
        CloudFind.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { CloudFind.Focus(); CloudFind.SelectAll(); }
        else CloudFind.Clear();
    }

    internal void SetCloud(ReminderManager? manager, Action? connect = null)
    {
        if (cloudManager != manager)
        {
            if (archive != null && cloudId != null && CloudDirty && !StageInput(start: false)) return;
            StopCloudSync();
            UnbindSync();
            cloudManager = manager;
            if (manager != null)
            {
                cloudSync = manager.Notes ?? new NotesSync(manager, archive ?? new NotesArchive(null), new())
                    { Undo = CloudUndo };
                cloudSync.Refreshed += CatalogArrived;
                cloudSync.Completed += CloudCompleted;
                if (manager.Notes == null) manager.NoteConfirmed += NoteConfirmed;
            }
        }
        connectCloud = connect;
        if (CloudVisible && !CanBrowse && cloudAccount != null)
        {
            if (archive == null && !CloudDirty) LeaveCloud();
            else if (archive != null)
            {
                ResetCloud();
                ClearCloudSelection("连接已暂停或账户已断开");
            }
            else
            {
                cloudHandle = null;
                cloudRows.Clear();
                cloudFolders = [];
                CloudFind.Clear();
                ClearPageFind();
                DrawCloudRows();
            }
        }
        DrawCloudSources();
        if (!CloudVisible) Rows.ContextMenu = NotesMenu();
        else CloudControls();
        if (archive != null && !closed && !CloudBusy && !CloudDirty)
        {
            if (cloudAccount == null) firstBrowse = DefaultAccountAsync();
            else if (CloudConnected && cloudHandle == null && cloudRefresh == null && cloudSyncError == null)
                _ = RefreshCloudAsync();
        }
    }

    private void UnbindSync()
    {
        if (cloudManager != null) cloudManager.NoteConfirmed -= NoteConfirmed;
        if (cloudSync == null) return;
        cloudSync.Refreshed -= CatalogArrived;
        cloudSync.Completed -= CloudCompleted;
        cloudSync = null;
    }

    private void DrawCloudSources()
    {
        Sources.Children.Clear();
        if (cloudManager is not { Active: true } manager)
        {
            if (archive != null && !CloudDirty && !CloudBusy) CloudEmptyText.Text = "请先在设置中恢复账户连接";
            return;
        }
        Button Add(string title, string glyph, bool selected = false, int level = 0, int? count = null, bool all = false)
        {
            var row = new DockPanel { Margin = new(Math.Min(level, 4) * 10, 0, 0, 0) };
            var icon = AppMenu.Symbol(glyph, 17);
            icon.Margin = new(1, 0, 10, 0);
            icon.SetResourceReference(TextBlock.ForegroundProperty, "NotesIcon");
            row.Children.Add(icon);
            if (count.HasValue)
            {
                var total = new TextBlock { Text = count.Value.ToString(), FontSize = 13,
                    Margin = new(5, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
                total.SetResourceReference(TextBlock.ForegroundProperty, "MacMuted");
                DockPanel.SetDock(total, Dock.Right);
                row.Children.Add(total);
            }
            row.Children.Add(FolderName(title, all));
            var button = new Button { Style = (Style)FindResource("Folder"), Content = row, ToolTip = title };
            if (selected) button.SetResourceReference(BackgroundProperty, "NotesFolderSelection");
            AutomationProperties.SetName(button, title);
            Sources.Children.Add(button);
            return button;
        }

        foreach (var pair in manager.DisplayOrder().Where(p => archive != null ? p.Account.Saved != null : p.Account.Live && manager.CanReadNotes))
        {
            var account = pair.Account;
            bool active = CloudVisible && cloudAccount == account && CanBrowse;
            string name = $"iCloud · 账户 {pair.Number}";
            var header = new DockPanel();
            var identity = account.Saved!.Account;
            bool expanded = expandedAccounts.Contains(identity);
            var arrow = AppMenu.Symbol(expanded ? "\uE70D" : "\uE76C", 13);
            DockPanel.SetDock(arrow, Dock.Right);
            header.Children.Add(arrow);
            header.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
            var entry = new Button { Style = (Style)FindResource("Section"), Content = header };
            AutomationProperties.SetName(entry, name);
            Sources.Children.Add(entry);
            entry.ToolTip = $"{account.Name} · 应用常驻时每 3 分钟自动刷新目录，只读取打开的正文。";
            entry.Click += async (_, _) =>
            {
                if (account.Saved?.Account != identity) return;
                if (expanded) { expandedAccounts.Remove(identity); DrawCloudSources(); }
                else { expandedAccounts.Add(identity); await BrowseCloudAsync(account); }
            };
            if (!expanded) continue;
            var cache = ReadPreview(identity);
            var folders = active ? cloudFolders : cache?.Folders ?? [];
            var rows = active ? cloudRows : cache?.Rows.ToList() ?? [];
            async Task SelectFolderAsync(string? folder, bool create = false)
            {
                if (account.Saved?.Account != identity) return;
                if (cloudId != identity) await BrowseCloudAsync(account, preferArchive: true);
                if (cloudId != identity || folder != null && !cloudFolders.Any(f => f.Id == folder)) return;
                if (create) NewCloudNote(folder!);
                else ShowCloudFolder(folder);
            }
            foreach (var d in cache?.Drafts ?? [])
            {
                var draft = Add("草稿 · " + d.Title, "\uE70F", active && d.Key == draftKey);
                draft.Click += async (_, _) =>
                {
                    if (account.Saved?.Account != identity) return;
                    if (cloudId != identity) await BrowseCloudAsync(account, preferArchive: true);
                    if (cloudId == identity) await OpenDraftAsync(d);
                };
                var menu = new AppMenu();
                menu.Add("丢弃草稿", "\uE74D", () =>
                {
                    if (account != cloudAccount || !Bound || cloudId == null || CloudBusy ||
                        MessageBox.Show(this, "丢弃这份未上传的草稿？", "备忘录", MessageBoxButton.OKCancel,
                            MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                    if (!Protect(() => archive!.Discard(cloudId, d.Key))) return;
                    if (draftKey == d.Key) ClearCloudSelection();
                    DrawCloudSources();
                }, destructive: true);
                draft.ContextMenu = menu;
            }
            if (!(active ? hasCatalog : cache?.Checked != null))
            {
                var placeholder = Add("iCloud 全部备忘录", "\uE8B7", active);
                placeholder.Click += async (_, _) => await BrowseCloudAsync(account);
                continue;
            }
            var all = Add("iCloud 全部备忘录", "\uE8B7", active && cloudFolder == null, count: rows.Count(n => !n.Trash), all: true);
            all.Click += async (_, _) => await SelectFolderAsync(null);
            var seen = new HashSet<string>();
            var counts = rows.Where(n => n.Folder != null).GroupBy(n => n.Folder!).ToDictionary(g => g.Key, g => g.Count());
            var nodes = folders.Where(f => !f.Trash).OrderByDescending(f => f.IsDefault)
                .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToLookup(f => f.Parent);
            void AddFolderRow(CloudFolder f, int depth)
            {
                if (!seen.Add(f.Id)) return;
                var child = Add(f.Trash ? "最近删除" : f.Name, f.Trash ? "\uE74D" : "\uE8B7", active && cloudFolder == f.Id,
                    depth, counts.GetValueOrDefault(f.Id));
                child.Click += async (_, _) => await SelectFolderAsync(f.Id);
                if (active) CloudFolderDrop(child, f);
                if (!f.Trash)
                {
                    var menu = new AppMenu();
                    menu.Add("在此新建备忘录", "\uE70F", async () => await SelectFolderAsync(f.Id, true));
                    child.ContextMenu = menu;
                }
                if (depth < 8) foreach (var nested in nodes[f.Id]) AddFolderRow(nested, depth + 1);
            }
            foreach (var f in nodes[null]) AddFolderRow(f, 0);
            foreach (var f in folders.OrderBy(f => f.Trash)) AddFolderRow(f, 0);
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
        IEnumerable<CloudNote> visible = cloudRows;
        var selectedId = cloudNote?.Id ?? previewId;
        if (!cloudLoading && CloudDirty && !cloudConflict && !cloudUncertain && selectedId != null)
        {
            string sample = CloudBody.Capture().Readable();
            var preview = new CloudNote(selectedId, cloudCreating ?? cloudNote?.Folder, CloudTitle.Text,
                sample[..Math.Min(300, sample.Length)], DateTimeOffset.Now, false, false,
                Pinned: cloudRows.Find(n => n.Id == selectedId)?.Pinned == true);
            visible = visible.Where(n => n.Id != selectedId).Prepend(preview);
        }
        var rows = visible.Where(n => cloudFolder == null ? !n.Trash : n.Folder == cloudFolder)
            .Where(n => n.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                n.Snippet.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(n => n.Pinned && !n.Trash)
            .ThenBy(n => alphabetical ? n.Title : "", StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(n => n.Modified)
            .Select(n =>
            {
                var date = n.Modified?.LocalDateTime;
                string time = date is { } modified ? ListDate(modified) : "";
                return new NoteRow(n.Id, n.Locked ? "已锁定" : n.Title.Length == 0 ? "无标题" : n.Title,
                    n.Locked ? "在原设备解锁" : n.Snippet.Length == 0 ? "无附加文本" : n.Snippet.ReplaceLineEndings(" "),
                    "", time, n.Pinned && !n.Trash ? "置顶" : GroupFor(n.Modified),
                    n.Folder is { } id ? names.GetValueOrDefault(id, "") : "",
                    cloudFolder == null ? Visibility.Visible : Visibility.Collapsed);
            }).ToList();
        cloudDrawing = true;
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NoteRow.Group)));
        CloudList.ItemsSource = view;
        CloudList.SelectedValue = selectedId;
        cloudDrawing = false;
        CloudNoRows.Visibility = rows.Count == 0 && !CloudBusy ? Visibility.Visible : Visibility.Collapsed;
        CloudNoRows.Text = query.Length == 0 ? "没有备忘录" : "没有搜索结果";
        CloudCaption();
        UpdateCloudSyncLabel();
    }

    private void CloudCaption()
    {
        var folder = cloudFolders.FirstOrDefault(f => f.Id == cloudFolder);
        double width = CloudListTitle.ActualWidth;
        CloudListTitle.Text = CloudFind.Text.Trim().Length != 0 ? "搜索结果" : folder?.Trash == true ? "最近删除" :
            folder?.Name ?? AllNotesLabel("iCloud 全部备忘录", width);
        CloudListTitle.ToolTip = folder?.Name ?? "iCloud 全部备忘录";
        int count = CloudList.Items.Count;
        CloudCount.Text = !hasCatalog ? "" : width is > 0 and < 100 ? $"共 {count} 条" : $"{count} 个备忘录";
    }

    private void ShowCloudFolder(string? id)
    {
        if (cloudFolder == id && CloudFind.Text.Length == 0 && !cloudConflict && !cloudUncertain) return;
        if (!CanBrowse || !ReleaseCloudInput()) return;
        CancelCloudRefresh();
        cloudFolder = id;
        ClearCloudSelection();
        ShowCloudSearch(false);
        DrawCloudRows();
        DrawCloudSources();
    }

    private void ClearCloudSelection(string empty = "选择一条备忘录")
    {
        editTimer.Stop();
        composing = false;
        previewId = draftKey = null;
        openingDraft = cloudUncertain = cloudConflict = false;
        cloudCreating = null;
        cloudNote = null;
        ClearPageFind();
        CloudTitle.Clear();
        CloudBody.Load("", null);
        foreach (var field in new System.Windows.Controls.Primitives.TextBoxBase[] { CloudTitle, CloudBody })
        {
            field.IsUndoEnabled = false;
            field.IsUndoEnabled = true;
        }
        CloudStamp.Text = CloudStatus.Text = "";
        CloudEmptyText.Text = empty;
        CloudControls();
    }

    private void CloudEdited()
    {
        if (cloudLoading || !CloudVisible || !CloudHasNote) return;
        // An older cached copy may be getting its rich representation in the
        // background. It must never displace a keystroke on the local copy.
        if (CloudBusy && CloudDirty) CancelOpen();
        openingDraft = false;
        editTimer.Stop();
        if (CloudDirty && !composing) editTimer.Start();
        if (!cloudUncertain && !cloudConflict) CloudStatus.Text = "";
        DrawCloudRows();
        CloudControls();
    }

    private void CloudControls()
    {
        var selected = cloudNote;
        bool ready = CloudAvailable, writable = ready && (selected is { CanRelocate: true } ||
            selected is { Editable: true, Version: null } && Snapshot()?.Outbox.Any(c =>
                c.Id == selected.Id && c.Action == "create") == true);
        if (archive != null) AddFolder.IsEnabled = ready;
        CloudNew.IsEnabled = (ready || CanDraft) && CloudDestinations(true).Any();
        CloudCopy.IsEnabled = store.Available && !CloudBusy && CloudHasNote &&
            (!string.IsNullOrWhiteSpace(CloudTitle.Text) || !string.IsNullOrWhiteSpace(CloudBody.Text));
        CloudMove.IsEnabled = (writable || ready && cloudCreating != null) &&
            CloudDestinations(false).Any();
        CloudMove.ToolTip = selected?.Trash == true ? "恢复到文件夹" : "移至文件夹";
        CloudMoveShape.Data = System.Windows.Media.Geometry.Parse(selected?.Trash == true ?
            "M8,3 L2,8 L8,13 M2,8 H11 Q18,8 18,16" :
            "M1.5,7.5 H18.5 M1.5,5 Q1.5,3 3.5,3 H8 L10.5,5 H16.5 Q18.5,5 18.5,7 V15 Q18.5,17 16.5,17 H3.5 Q1.5,17 1.5,15 Z");
        AutomationProperties.SetName(CloudMove, CloudMove.ToolTip.ToString()!);
        CloudTrash.IsEnabled = writable && selected!.Trash == false;
        CloudDraft.Visibility = CloudHasNote ? Visibility.Visible : Visibility.Collapsed;
        CloudEmpty.Visibility = CloudHasNote ? Visibility.Collapsed : Visibility.Visible;
        CloudDraft.IsEnabled = !CloudBusy || selected is { Editable: true };
        CloudInsert.IsEnabled = CloudHasNote && !CloudBody.IsReadOnly;
        CloudShare.IsEnabled = CloudHasNote;
        CloudList.IsEnabled = CanBrowse;
        CloudReload.IsEnabled = CanBrowse;
        CloudReconcile.Visibility = (cloudConflict || cloudUncertain) && CloudDirty && CloudConnected &&
            (store.Available || archive != null) ? Visibility.Visible : Visibility.Collapsed;
        CloudReconcile.IsEnabled = !CloudBusy && cloudRefresh == null;
        CloudNoRows.Visibility = CloudList.Items.Count == 0 && !CloudBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PresentCloudNote(CloudNote? note, string? createIn = null)
    {
        if (note == null || note.Id != cloudNote?.Id) ClearPageFind();
        editTimer.Stop();
        previewId = createIn == null ? null : Guid.NewGuid().ToString("N");
        draftKey = null;
        openingDraft = cloudUncertain = false;
        cloudLoading = true;
        composing = false;
        cloudConflict = false;
        cloudNote = note;
        cloudCreating = createIn;
        CloudTitle.Text = note?.Title ?? "";
        CloudBody.Load(note?.Body ?? "", note?.Paper);
        // WPF text undo must never reveal the previous account or previous selection.
        foreach (var field in new System.Windows.Controls.Primitives.TextBoxBase[] { CloudTitle, CloudBody })
        {
            field.IsUndoEnabled = false;
            field.IsUndoEnabled = true;
            field.IsReadOnly = note != null && (!note.Editable || note.Trash || note.InlineEdit && field == CloudTitle);
        }
        CloudTitle.Select(0, 0);
        CloudBody.Select(0, 0);
        CloudBody.ScrollToHome();
        UpdateCloudStamp();
        CloudStatus.Text = note is { Trash: true } ? "最近删除 · 恢复到文件夹后可继续编辑。" :
            note is { Editable: false } ? note.Issue switch
            {
                "history" => "无法核实这篇备忘录的编辑历史，当前只读。",
                "objectRange" => "附件位置与原文不一致，当前只读。",
                "size" => "这篇备忘录超出当前可编辑长度。",
                "shared" => "共享备忘录的编辑权限未核实。",
                "external" => "正文单独存储在 iCloud，当前只能查看。",
                "metadata" => "无法核实原件的属性或文件夹权限，当前只读。",
                _ => "此版本仅可查看。联网打开后会重新检查编辑权限。"
            } :
            "";
        cloudLoading = false;
        CloudControls();
        DrawCloudRows();
        if (note == null) CloudTitle.Focus();
    }

    private void UpdateCloudStamp()
    {
        var folder = cloudFolders.FirstOrDefault(f => f.Id == (cloudCreating ?? cloudNote?.Folder));
        string name = folder?.Trash == true ? "最近删除" : folder?.Name ?? "iCloud";
        var confirmed = cloudNote?.SyncedAt;
        CloudStamp.Text = confirmed?.LocalDateTime.ToString("yyyy年M月d日 HH:mm", Chinese) ?? "";
        CloudStamp.Visibility = confirmed.HasValue ? Visibility.Visible : Visibility.Collapsed;
        string? modified = cloudNote?.Modified?.LocalDateTime.ToString("yyyy年M月d日 HH:mm", Chinese);
        CloudStamp.ToolTip = CloudTitle.ToolTip = name + (confirmed.HasValue ? " · 最近同步 " + CloudStamp.Text : "") +
            (modified == null ? "" : " · 修改于 " + modified);
    }
}
