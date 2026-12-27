using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow : Window
{
    private readonly NotesStore store;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(580) };
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private string? folder, tag;
    private LocalNote? current;
    private bool pending, dirty, applying, opening, grouping, switching, gallery, closed;
    private double sidebarWidth = 218;
    private bool CloudVisible => CloudContent.Visibility == Visibility.Visible;
    private bool HasPage => current != null || pending;
    private bool Writable => store.Available && !CloudVisible && HasPage && current?.Deleted == null;
    private string Query => Search.Text.Trim();

    partial void ConfigureCloud(StackPanel sources);
    partial void BeforeLeaveCloud(ref bool cancel);
    partial void FlushCloud(ref bool cancel);

    internal NotesWindow(NotesStore store)
    {
        this.store = store;
        InitializeComponent();
        MacFrame.Prepare(this, 52);
        saveTimer.Tick += (_, _) => SaveLocal();
        Editor.TextChanged += (_, _) =>
        {
            if (opening || !Writable) return;
            dirty = true;
            saveTimer.Stop();
            saveTimer.Start();
        };
        Rows.SelectionChanged += (_, _) =>
        {
            if (grouping || Rows.SelectedItem is not NoteRow item || item.Id == current?.Id) return;
            var savedInput = dirty;
            if (!SaveLocal(updateList: false)) { SelectRow(); return; }
            ShowPage(store.Find(item.Id));
            // Keep the clicked row alive for a second click, arrow keys and drags.
            if (savedInput) { DrawList(true); DrawFolders(); }
        };
        Rows.MouseDoubleClick += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(Rows, e.OriginalSource as DependencyObject) is not ListBoxItem) return;
            e.Handled = true;
            SetGallery(false);
            Editor.Focus();
        };
        Rows.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(Rows, e.OriginalSource as DependencyObject) is ListBoxItem item)
                item.IsSelected = true;
        };
        Rows.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; SetGallery(false); Editor.Focus(); }
            else if (e.Key == Key.Delete) { e.Handled = true; DeleteCurrent(); }
        };
        Compose.Click += (_, _) => OpenNote(null, true);
        CreateHere.Click += (_, _) => { if (!store.Available) Recover(); else OpenNote(null, true); };
        Sidebar.Click += (_, _) => SetSidebar(LeftPane.Width.Value == 0);
        ShowList.Click += (_, _) => SetGallery(false);
        ShowGallery.Click += (_, _) => SetGallery(true);
        Trash.Click += (_, _) => DeleteCurrent();
        Restore.Click += (_, _) => ChangeCurrent(store.TrashOrRestore, reveal: true);
        Pin.Click += (_, _) => ChangeCurrent(store.Pin);
        AddFolder.Click += (_, _) => FolderPrompt();
        HideError.Click += (_, _) => ErrorBanner.Visibility = Visibility.Collapsed;
        RetrySave.Click += (_, _) => SaveLocal();
        CopyDraft.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(new System.Windows.Documents.TextRange(
                    Editor.Document.ContentStart, Editor.Document.ContentEnd).Text);
                Error("正文已拷贝为纯文本。图片和格式仍在当前草稿中。");
            }
            catch (System.Runtime.InteropServices.ExternalException) { Error("剪贴板正忙。草稿仍在窗口中，请稍后重试。"); }
        };
        Discard.Click += (_, _) =>
        {
            if (!dirty || MessageBox.Show(this, "确定要放弃所有未保存的更改吗？此操作无法撤销。", "备忘录",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var id = current?.Id;
            current = null;
            ErrorBanner.Visibility = Visibility.Collapsed;
            ShowPage(store.Find(id) ?? Selection().FirstOrDefault());
            DrawList(true);
        };
        Find.Click += (_, _) => ShowSearch(Search.Visibility != Visibility.Visible);
        Search.TextChanged += (_, _) =>
        {
            if (switching || CloudVisible || !SaveLocal(updateList: false)) return;
            SelectFirst();
        };
        Tools.SizeChanged += (_, _) => FitTools();
        PreviewKeyDown += Shortcut;
        SetupMenus();
        ConfigureCloud(Sources);
        SetGallery(false);
        RefreshData();
        store.Changed += RefreshData;
        Closing += (_, e) => { if (!Flush()) e.Cancel = true; };
        Closed += (_, _) =>
        {
            closed = true;
            saveTimer.Stop();
            store.Changed -= RefreshData;
        };
    }

    internal bool EnterCloud()
    {
        if (CloudVisible) return true;
        if (!SaveLocal()) return false;
        SetSidebar(true);
        Sidebar.Visibility = ListTools.Visibility = BrowsePane.Visibility =
            Divider.Visibility = Tools.Visibility = EditorPane.Visibility = Visibility.Collapsed;
        CloudContent.Visibility = Visibility.Visible;
        DrawFolders();
        return true;
    }

    internal bool LeaveCloud()
    {
        if (!CloudVisible) return true;
        bool cancel = false;
        BeforeLeaveCloud(ref cancel);
        if (cancel) return false;
        CloudContent.Visibility = Visibility.Collapsed;
        Sidebar.Visibility = ListTools.Visibility = BrowsePane.Visibility = Tools.Visibility = Visibility.Visible;
        SetGallery(gallery);
        DrawFolders();
        return true;
    }

    internal bool Flush()
    {
        if (!CloudVisible) return SaveLocal();
        bool cancel = false;
        FlushCloud(ref cancel);
        return !cancel;
    }

    private void Error(string message)
    {
        ErrorText.Text = message;
        SaveActions.Visibility = dirty && !CloudVisible ? Visibility.Visible : Visibility.Collapsed;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private bool Protect(Action change)
    {
        try
        {
            applying = true;
            change();
            ErrorBanner.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (ArgumentException) { Error("名称无效或已经存在，请换一个名称。"); }
        catch (Exception e) when (NotesStore.IsFileError(e) || e is InvalidOperationException)
        {
            Error("未能保存本机备忘录。请检查磁盘空间和权限。当前编辑仍在窗口中，可先复制文字。");
        }
        finally { applying = false; }
        return false;
    }

    private bool SaveLocal(bool updateList = true)
    {
        saveTimer.Stop();
        if (!dirty) return true;
        if (!Writable) return false;
        bool ok = Protect(() =>
        {
            var body = Editor.ReadBody();
            if (pending && string.IsNullOrWhiteSpace(body.Text) && body.Blocks.All(b => b.Table == null)) return;
            current = current == null ? store.Create(body, folder is NotesStore.Trash ? null : folder) : store.Update(current, body);
            pending = false;
        });
        if (!ok) return false;
        dirty = false;
        if (updateList) { DrawList(); DrawFolders(); }
        RefreshControls();
        return true;
    }

    internal void OpenNote(string? id, bool create)
    {
        if (closed || !LeaveCloud() || !SaveLocal(updateList: false)) return;
        if (!store.Available) { RefreshData(); return; }
        if (create)
        {
            if (folder == NotesStore.Trash) folder = NotesStore.Inbox;
            ClearQuery();
            tag = null;
            ShowPage(null, create: true);
        }
        else if (id != null && store.Find(id) is { } selected)
        {
            folder = selected.Deleted != null ? NotesStore.Trash : selected.FolderId;
            ClearQuery();
            tag = null;
            ShowPage(selected);
        }
        else if (current == null && !pending) SelectFirst();
        SetGallery(false);
        DrawFolders();
        DrawList(true);
        if (HasPage) Editor.Focus();
    }

    private void ShowPage(LocalNote? note, bool create = false)
    {
        if (!create && !pending && note != null && note == current)
        {
            if (Query.Length > 0) Editor.SelectMatch(Query);
            return;
        }
        opening = true;
        try
        {
            saveTimer.Stop();
            current = note;
            pending = create;
            dirty = false;
            Editor.LoadBody(note?.Body ?? NotesBody.Plain(""));
            if (note != null && Query.Length > 0) Editor.SelectMatch(Query);
            RefreshControls();
        }
        finally { opening = false; }
    }

    private void RefreshControls()
    {
        Draft.Visibility = HasPage ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = HasPage ? Visibility.Collapsed : Visibility.Visible;
        EmptyLabel.Text = store.Available ? (Query.Length > 0 ? "没有匹配的备忘录" : "未选择备忘录") :
            "无法读取本机备忘录\n原文件已保留";
        CreateHere.Content = store.Available ? "新建备忘录" : "恢复上次保存的副本";
        CreateHere.Visibility = store.Available || store.CanRecover ? Visibility.Visible : Visibility.Collapsed;
        AddFolder.IsEnabled = Compose.IsEnabled = store.Available;
        Editor.IsReadOnly = !Writable;
        TrashInfo.Visibility = current?.Deleted == null ? Visibility.Collapsed : Visibility.Visible;
        Trash.IsEnabled = current != null || pending;
        Trash.ToolTip = current?.Deleted == null ? "删除备忘录" : "彻底删除";
        FormatTools.IsEnabled = Writable;
        Pin.IsEnabled = Writable && current != null;
        MoveTo.IsEnabled = Writable && current != null;
        Pin.ToolTip = current?.Pinned == true ? "取消置顶" : "置顶备忘录";
        Pin.SetResourceReference(Control.ForegroundProperty, current?.Pinned == true ? "NotesGold" : "MacMuted");
        More.IsEnabled = current != null;
        Timestamp.Text = (current?.Modified ?? DateTimeOffset.Now).LocalDateTime.ToString("yyyy年M月d日 HH:mm", Chinese);
        Rows.ContextMenu = NotesMenu();
        FitTools();
    }

    private void Recover()
    {
        if (!store.CanRecover || MessageBox.Show(this, "恢复本机上一次保存的备忘录？受损文件会另行保留。", "备忘录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Protect(store.Recover)) RefreshData();
    }

    internal void RefreshData()
    {
        if (closed || applying || opening) return;
        if (!dirty && !pending && !CloudVisible)
        {
            var rows = Selection();
            ShowPage(rows.FirstOrDefault(n => n.Id == current?.Id) ?? rows.FirstOrDefault());
        }
        DrawFolders();
        DrawList();
        if (!CloudVisible) RefreshControls();
    }

    private void SetSidebar(bool show)
    {
        if (CloudVisible) return;
        if (!show && LeftPane.ActualWidth >= 150) sidebarWidth = LeftPane.ActualWidth;
        LeftPane.MinWidth = show ? 150 : 0;
        LeftPane.Width = new GridLength(show ? sidebarWidth : 0);
        LeftDivider.Width = new GridLength(show ? 1 : 0);
        FolderPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ListTools.Margin = new(show ? 8 : 130, 0, 8, 0);
        ListPane.MinWidth = show ? 163 : 263;
        if (!show && ListPane.Width.Value < 263) ListPane.Width = new(270);
        if (show && ListPane.Width.Value == 270) ListPane.Width = new(200);
    }

    private void SetGallery(bool value)
    {
        if (value && !SaveLocal()) return;
        gallery = value;
        ShowList.SetResourceReference(Control.BackgroundProperty, value ? "MacSearchFill" : "MacMain");
        ShowGallery.SetResourceReference(Control.BackgroundProperty, value ? "MacMain" : "MacSearchFill");
        Grid.SetColumnSpan(BrowsePane, gallery ? 3 : 1);
        Divider.Visibility = EditorPane.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        Rows.ItemTemplate = (DataTemplate)FindResource(gallery ? "NoteTile" : "NoteRow");
        Rows.ItemsPanel = (ItemsPanelTemplate)FindResource(gallery ? "NoteGalleryPanel" : "NoteListPanel");
        FitTools();
    }

    private void FitTools()
    {
        var room = Tools.ActualWidth;
        bool searching = Search.Visibility == Visibility.Visible;
        FormatTools.Visibility = gallery || searching || room is > 0 and < 315 ? Visibility.Collapsed : Visibility.Visible;
        Highlight.Visibility = room is > 0 and < 385 ? Visibility.Collapsed : Visibility.Visible;
        Attach.Visibility = room is > 0 and < 430 ? Visibility.Collapsed : Visibility.Visible;
        MoveTo.Visibility = room is > 0 and < 360 ? Visibility.Collapsed : Visibility.Visible;
        Pin.Visibility = searching && room < 350 ? Visibility.Collapsed : Visibility.Visible;
        Search.Width = Math.Clamp(room - 172, 100, 180);
    }

    private void ClearQuery()
    {
        switching = true;
        Search.Text = "";
        Search.Visibility = Visibility.Collapsed;
        switching = false;
        FitTools();
    }

    private void ShowSearch(bool show)
    {
        if (!SaveLocal()) return;
        if (!show)
        {
            ClearQuery();
            RefreshData();
            return;
        }
        Search.Visibility = Visibility.Visible;
        FitTools();
        Search.Focus();
        Search.SelectAll();
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (CloudVisible) return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.N: OpenNote(null, true); break;
                case Key.F: ShowSearch(true); break;
                case Key.G when Query.Length != 0: Editor.SelectMatch(Query, next: true); break;
                case Key.S: SaveLocal(); break;
                case Key.D1: SetGallery(false); break;
                case Key.D2: SetGallery(true); break;
                case Key.D0: SetSidebar(LeftPane.Width.Value == 0); break;
                default: return;
            }
        }
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N) FolderPrompt();
        else if (modifiers == ModifierKeys.None && e.Key == Key.Escape && Search.Visibility == Visibility.Visible) ShowSearch(false);
        else if (modifiers == ModifierKeys.None && Search.IsKeyboardFocusWithin && e.Key == Key.Enter)
        {
            SetGallery(false);
            Editor.Focus();
        }
        else return;
        e.Handled = true;
    }

    private IReadOnlyList<LocalNote> Selection()
    {
        var rows = store.Visible(Query.Length > 0 && folder != NotesStore.Trash ? null : folder, Query);
        return tag == null || Query.Length > 0 ? rows : rows.Where(n =>
            n.Tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase)).ToArray();
    }

    private void SelectFirst()
    {
        if (!LeaveCloud() || !SaveLocal(updateList: false)) return;
        ShowPage(Selection().FirstOrDefault());
        DrawFolders();
        DrawList(true);
    }

    private sealed record NoteRow(string Id, string Title, string Preview, string Sample, string Time, string Group,
        string Folder, Visibility ShowFolder);

    private static string GroupFor(LocalNote item)
    {
        if (item.Pinned && item.Deleted == null) return "已置顶";
        var day = (item.Deleted ?? item.Modified).LocalDateTime;
        return (DateTime.Today - day.Date).Days switch
        {
            <= 0 => "今天", 1 => "昨天", < 7 => "过去 7 天", < 30 => "过去 30 天",
            _ => day.ToString(day.Year == DateTime.Today.Year ? "M月" : "yyyy年M月", Chinese)
        };
    }

    private void SelectRow()
    {
        grouping = true;
        Rows.SelectedValue = current?.Id;
        grouping = false;
    }

    private void DrawList(bool reveal = false)
    {
        var names = store.Folders.ToDictionary(f => f.Id, f => f.Name);
        var rows = Selection().Select(n =>
        {
            var time = (n.Deleted ?? n.Modified).LocalDateTime;
            var date = time.Date == DateTime.Today ? "HH:mm" : time.Year == DateTime.Today.Year ? "M月d日" : "yyyy/M/d";
            string preview = n.Preview;
            return new NoteRow(n.Id, n.Title, preview.Length == 0 ? "无附加文本" : preview,
                n.Sample, time.ToString(date, Chinese), GroupFor(n),
                names.GetValueOrDefault(n.FolderId, ""), folder == null || Query.Length > 0 ?
                    Visibility.Visible : Visibility.Collapsed);
        }).ToList();
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NoteRow.Group)));
        grouping = true;
        Rows.ItemsSource = view;
        SelectRow();
        if (reveal && Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        NoResults.Text = Query.Length == 0 ? "没有备忘录" : "找不到结果";
        NoResults.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
