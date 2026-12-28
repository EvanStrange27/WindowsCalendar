using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow : Window
{
    private readonly NotesStore store;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(580) };
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private string? folder, tag, smart;
    private LocalNote? current;
    private bool pending, dirty, applying, opening, grouping, switching, gallery, closed;
    private double sidebarWidth = 280, listWidth = 340;
    private bool editorOnly, foldersShown = true, searchingNotes;
    private bool? lastCloudMatch;
    private bool CloudVisible => CloudContent.Visibility == Visibility.Visible;
    private bool HasPage => current != null || pending;
    private bool Writable => store.Available && !CloudVisible && HasPage && current?.Deleted == null;
    private string Query => Search.Text.Trim();

    partial void ConfigureCloud(StackPanel sources);
    partial void BeforeLeaveCloud(ref bool cancel);
    partial void FlushCloud(ref bool cancel);

    internal NotesWindow(NotesStore store, NotesArchive? archive = null)
    {
        this.archive = archive;
        this.store = store;
        InitializeComponent();
        MacFrame.Prepare(this, 58);
        saveTimer.Tick += (_, _) => SaveLocal();
        Editor.TextChanged += (_, _) => MarkChanged();
        Editor.CheckChanged += MarkChanged;
        void MarkChanged()
        {
            if (opening || !Writable) return;
            dirty = true;
            saveTimer.Stop();
            saveTimer.Start();
        }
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
            {
                e.Handled = true;
                item.IsSelected = true;
            }
        };
        Rows.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; SetGallery(false); Editor.Focus(); }
            else if (e.Key == Key.Delete) { e.Handled = true; DeleteCurrent(); }
        };
        Compose.Click += (_, _) => OpenNote(null, true);
        CreateHere.Click += (_, _) => { if (!store.Available) Recover(); else OpenNote(null, true); };
        Sidebar.Click += (_, _) => SetSidebar(!foldersShown);
        FocusPage.Click += (_, _) => FocusEditor(!editorOnly);
        CloudFocus.Click += (_, _) => FocusEditor(!editorOnly);
        LocalSection.Click += (_, _) => ToggleGroup(FolderRows, LocalArrow);
        TagsSection.Click += (_, _) => ToggleGroup(TagRows, TagsArrow);
        FolderDivider.DragCompleted += (_, _) => RememberWidths();
        Divider.DragCompleted += (_, _) => RememberWidths();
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
        Find.Click += (_, _) => ShowSearch(!searchingNotes);
        PageFind.TextChanged += (_, _) => FindOnPage(false);
        PageFindNext.Click += (_, _) => FindOnPage(true);
        Search.TextChanged += (_, _) =>
        {
            if (switching || CloudVisible || !SaveLocal(updateList: false)) return;
            if (Search.Text.Length > 0) searchingNotes = true;
            SelectFirst();
        };
        Tools.SizeChanged += (_, _) => FitTools();
        Paper.SizeChanged += (_, _) => FitPanes();
        PreviewKeyDown += Shortcut;
        SetupMenus();
        ConfigureCloud(Sources);
        SetGallery(false);
        if (archive == null) RefreshData();
        else ConfigureAccountOnly();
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
        ClearPageFind();
        ListTools.Visibility = BrowsePane.Visibility = Tools.Visibility = EditorPane.Visibility = Visibility.Collapsed;
        CloudContent.Visibility = Visibility.Visible;
        FitPanes();
        DrawFolders();
        return true;
    }

    internal bool LeaveCloud()
    {
        if (archive != null) return false;
        if (!CloudVisible) return true;
        bool cancel = false;
        BeforeLeaveCloud(ref cancel);
        if (cancel) return false;
        CloudContent.Visibility = Visibility.Collapsed;
        Tools.Visibility = Visibility.Visible;
        SetGallery(gallery && !editorOnly);
        FitPanes();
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
            tag = smart = null;
            ShowPage(null, create: true);
        }
        else if (id != null && store.Find(id) is { } selected)
        {
            folder = selected.Deleted != null ? NotesStore.Trash : selected.FolderId;
            ClearQuery();
            tag = smart = null;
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
            ClearPageFind();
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
        Timestamp.Text = current?.Modified.LocalDateTime.ToString("yyyy年M月d日 HH:mm", Chinese) ?? "";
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
        if (closed || applying || opening || archive != null) return;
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
        if (editorOnly) FocusEditor(false);
        foldersShown = show;
        FitPanes();
    }

    private static void ToggleGroup(FrameworkElement content, TextBlock arrow)
    {
        bool opened = content.Visibility != Visibility.Visible;
        content.Visibility = opened ? Visibility.Visible : Visibility.Collapsed;
        arrow.Text = opened ? "\uE70D" : "\uE76C";
    }

    private static string AllNotesLabel(string name, double width) => width switch
    {
        > 0 and < 81 => "全部",
        >= 81 and < 134 => "全部备忘录",
        _ => name
    };

    private static TextBlock FolderName(string name, bool all)
    {
        var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = name };
        if (all) label.SizeChanged += (_, _) => label.Text = AllNotesLabel(name, label.ActualWidth);
        return label;
    }

    private void FocusEditor(bool on)
    {
        if (on && gallery && !CloudVisible) SetGallery(false);
        editorOnly = on;
        if (!on) ClearPageFind();
        FocusPage.ToolTip = CloudFocus.ToolTip = on ? "退出专注模式  F11" : "专注模式  F11";
        FocusShape.Data = CloudFocusShape.Data = System.Windows.Media.Geometry.Parse(on
            ? "M1,1 L8,8 M1,8 H8 V1 M14,21 V14 H21 M14,14 L21,21"
            : "M1,8 V1 H8 M1,1 L8,8 M14,14 L21,21 M14,21 H21 V14");
        FitPanes();
        FitTools();
        if (!on) return;
        if (CloudVisible) CloudBody.Focus();
        else Editor.Focus();
    }

    private double PaneScale => Math.Clamp((Paper.ActualWidth > 0 ? Paper.ActualWidth : Width) / 1180, .64, 1);

    private void RememberWidths()
    {
        if (foldersShown)
        {
            sidebarWidth = LeftPane.ActualWidth / PaneScale;
            listWidth = ListPane.ActualWidth / PaneScale;
        }
        else listWidth = ListPane.ActualWidth;
        AddFolder.Visibility = LeftPane.ActualWidth >= 196 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FitPanes()
    {
        // Keep the tablet proportions until a narrower desktop would clip
        // the editor. Both the cloud and local views use these same tracks.
        bool show = foldersShown && !editorOnly;
        double available = Math.Max(MinWidth, Paper.ActualWidth > 0 ? Paper.ActualWidth : Width) - 324;
        LeftPane.MinWidth = show ? 178 : 0;
        ListPane.MinWidth = editorOnly ? 0 : show ? 210 : 325;
        double left = !show ? 0 : Math.Clamp(Math.Round(sidebarWidth * PaneScale), LeftPane.MinWidth,
            Math.Min(LeftPane.MaxWidth, available - ListPane.MinWidth));
        double list = editorOnly ? 0 : Math.Clamp(Math.Round(listWidth * (show ? PaneScale : 1)), ListPane.MinWidth,
            Math.Min(ListPane.MaxWidth, available - left));
        LeftPane.Width = new(left);
        ListPane.Width = new(list);
        LeftDivider.Width = new(show ? 1 : 0);
        EditorRule.Width = new(editorOnly ? 0 : 1);
        FolderPane.Visibility = FolderDivider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(SideTools, show ? 0 : 2);
        SideTools.HorizontalAlignment = show ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        SideTools.Margin = show ? new(0, 0, 12, 0) : new(86, 0, 0, 0);
        SideTools.Visibility = editorOnly ? Visibility.Collapsed : Visibility.Visible;
        AddFolder.Visibility = left >= 196 ? Visibility.Visible : Visibility.Collapsed;
        CloudListTools.Margin = ListTools.Margin = new(show ? 18 : 136, 0, 12, 0);
        Tools.Margin = CloudTools.Margin = editorOnly ? new(88, 0, 226, 0) : new(10, 0, 10, 0);
        PageFindTools.Visibility = editorOnly ? Visibility.Visible : Visibility.Collapsed;
        Divider.Visibility = editorOnly || !CloudVisible && gallery ? Visibility.Collapsed : Visibility.Visible;
        ListTools.Visibility = BrowsePane.Visibility = editorOnly || CloudVisible ? Visibility.Collapsed : Visibility.Visible;
        CloudListTools.Visibility = CloudBrowse.Visibility = editorOnly ? Visibility.Collapsed : Visibility.Visible;
        double inset = Math.Clamp((available + 324 - left - list) * .065, 21, 88);
        Editor.Padding = new(inset, 6, inset - 4, 24);
        CloudDraft.Margin = new(inset, 0, inset - 4, 4);
        FitCloudTools();
    }

    private void SetGallery(bool value)
    {
        if (value && !SaveLocal()) return;
        if (value && editorOnly) FocusEditor(false);
        gallery = value;
        ShowList.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        ShowGallery.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(BrowsePane, gallery ? 3 : 1);
        EditorPane.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        Divider.Visibility = gallery || editorOnly ? Visibility.Collapsed : Visibility.Visible;
        Rows.ItemTemplate = (DataTemplate)FindResource(gallery ? "NoteTile" : "NoteRow");
        Rows.ItemsPanel = (ItemsPanelTemplate)FindResource(gallery ? "NoteGalleryPanel" : "NoteListPanel");
        FitTools();
    }

    private void FitTools()
    {
        var room = Tools.ActualWidth;
        bool wide = room >= 800;
        bool searching = !editorOnly && searchingNotes && !wide;
        Search.Visibility = !editorOnly && (wide || searching) ? Visibility.Visible : Visibility.Collapsed;
        Find.Visibility = editorOnly || wide ? Visibility.Collapsed : Visibility.Visible;
        if (wide) room -= 170;
        FormatTools.Visibility = gallery || searching || room < 308 ? Visibility.Collapsed : Visibility.Visible;
        Highlight.Visibility = room >= 526 ? Visibility.Visible : Visibility.Collapsed;
        Attach.Visibility = room >= 417 ? Visibility.Visible : Visibility.Collapsed;
        Tables.Visibility = room >= 360 ? Visibility.Visible : Visibility.Collapsed;
        MoveTo.Visibility = !searching && room >= 582 ? Visibility.Visible : Visibility.Collapsed;
        Pin.Visibility = !searching && room >= 380 ? Visibility.Visible : Visibility.Collapsed;
        Trash.Visibility = !searching && room >= 477 ? Visibility.Visible : Visibility.Collapsed;
        Search.Width = wide ? 210 : Math.Clamp(room - 210, 82, 260);
    }

    private void ClearQuery()
    {
        switching = true;
        Search.Text = "";
        searchingNotes = false;
        switching = false;
        FitTools();
    }

    private void ShowSearch(bool show)
    {
        if (!SaveLocal()) return;
        if (show && editorOnly) FocusEditor(false);
        if (!show)
        {
            ClearQuery();
            RefreshData();
            return;
        }
        searchingNotes = true;
        FitTools();
        Search.Focus();
        Search.SelectAll();
    }

    private void ClearPageFind()
    {
        lastCloudMatch = null;
        PageFind.Clear();
        PageFind.IsUndoEnabled = false;
        PageFind.IsUndoEnabled = true;
    }

    private void FindOnPage(bool next)
    {
        var query = PageFind.Text;
        bool found = query.Length > 0 && (CloudVisible
            ? CloudHasNote && FindInCloudText(query, next)
            : HasPage && Editor.SelectMatch(query, next));
        PageFindNext.Visibility = found ? Visibility.Visible : Visibility.Collapsed;
        PageNoMatch.Visibility = !found && query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool FindInCloudText(string query, bool next)
    {
        bool Match(bool title, int start)
        {
            string text = title ? CloudTitle.Text : CloudBody.Text;
            int index = text.IndexOf(query, Math.Min(start, text.Length), StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            lastCloudMatch = title;
            if (title)
            {
                CloudBody.Select(0, 0);
                CloudTitle.Select(index, query.Length);
                int line = CloudTitle.GetLineIndexFromCharacterIndex(index);
                if (line >= 0) CloudTitle.ScrollToLine(line);
            }
            else
            {
                CloudTitle.Select(0, 0);
                CloudBody.Select(index, query.Length);
                CloudBody.ScrollToCaret();
            }
            return true;
        }
        bool first = !next || lastCloudMatch != false;
        int offset = first ? CloudTitle.SelectionStart + CloudTitle.SelectionLength :
            CloudBody.SelectionStart + CloudBody.SelectionLength;
        return Match(first, next ? offset : 0) || Match(!first, 0) || next && Match(first, 0);
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.F ||
            editorOnly && modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            if (!editorOnly) FocusEditor(true);
            PageFind.Focus();
            PageFind.SelectAll();
            e.Handled = true;
            return;
        }
        if (editorOnly && PageFind.Text.Length > 0 &&
            (modifiers == ModifierKeys.Control && e.Key == Key.G ||
                modifiers == ModifierKeys.None && (e.Key == Key.Escape || e.Key == Key.Enter && PageFind.IsKeyboardFocused)))
        {
            if (e.Key == Key.Escape) ClearPageFind();
            else FindOnPage(true);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && (e.Key == Key.F11 ||
            e.Key == Key.Escape && editorOnly))
        {
            FocusEditor(!editorOnly);
            e.Handled = true;
            return;
        }
        if (CloudVisible) return;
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
        if (smart != null && Query.Length == 0) return rows.Where(n => SmartMatch(n, smart)).ToArray();
        return tag == null || Query.Length > 0 ? rows : rows.Where(n =>
            n.Tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase)).ToArray();
    }

    internal bool LocalBusy => dirty || pending || applying || opening;

    internal static bool SmartMatch(LocalNote note, string group) => note.Deleted == null && group switch
    {
        "置顶" => note.Pinned,
        "核对清单" => note.Body.Blocks.Any(b => b.Line is { } line && (line.Text.StartsWith("○ ") || line.Text.StartsWith("◉ "))),
        "附件" => note.Body.Blocks.Any(b => b.Table != null || b.Line?.Runs.Any(r => r.Photo != null || r.File != null) == true),
        _ => false
    };

    private void SelectFirst()
    {
        if (!LeaveCloud() || !SaveLocal(updateList: false)) return;
        ShowPage(Selection().FirstOrDefault());
        DrawFolders();
        DrawList(true);
    }

    private sealed record NoteRow(string Id, string Title, string Preview, string Sample, string Time, string Group,
        string Folder, Visibility ShowFolder);

    private (string? Account, string? Folder, string Query, bool Alphabetical) cloudListScope;
    private (string? Folder, string? Tag, string? Smart, string Query) localListScope;

    // Setting ItemsSource on a grouped ListBox discards its containers, focus and scroll position.
    // An open, a menu close or a sync receipt often changes only the selection.
    private static void BindRows(ListBox list, List<NoteRow> rows, string? selected, bool sameView)
    {
        static ScrollViewer? Scroller(DependencyObject node)
        {
            if (node is ScrollViewer scroller) return scroller;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Scroller(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
            return null;
        }
        static bool Patch(ObservableCollection<NoteRow> old, List<NoteRow> next)
        {
            int first = 0, common = Math.Min(old.Count, next.Count);
            while (first < common && old[first] == next[first]) first++;
            if (first == old.Count && first == next.Count) return true;
            // Keep other groups (and their measured heights) alive for a small change.
            int tail = 0;
            while (tail < common - first && old[^(tail + 1)] == next[^(tail + 1)]) tail++;
            int remove = old.Count - first - tail, add = next.Count - first - tail;
            if (remove > 1 || add > 1) return false;
            if (add == 0) old.RemoveAt(first);
            else if (remove == 1 && old[first].Group == next[first].Group) old[first] = next[first];
            else if (remove == 0 && old.Any(row => row.Group == next[first].Group)) old.Insert(first, next[first]);
            else return false;
            return true;
        }
        if (!sameView || list.ItemsSource is not ListCollectionView { SourceCollection: ObservableCollection<NoteRow> previous } ||
            !Patch(previous, rows))
        {
            var scroll = sameView ? Scroller(list) : null;
            double top = scroll?.VerticalOffset ?? 0;
            var view = new ListCollectionView(new ObservableCollection<NoteRow>(rows));
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NoteRow.Group)));
            list.ItemsSource = view;
            if (top > 0) scroll!.ScrollToVerticalOffset(top);
        }
        if ((list.SelectedItem as NoteRow)?.Id != selected) list.SelectedValue = selected;
    }

    private static string GroupFor(LocalNote item)
    {
        if (item.Pinned && item.Deleted == null) return "置顶";
        return GroupFor(item.Deleted ?? item.Modified);
    }

    private static string GroupFor(DateTimeOffset? modified)
    {
        if (!modified.HasValue) return "较早";
        var day = modified.Value.LocalDateTime;
        return (DateTime.Today - day.Date).Days switch
        {
            <= 0 => "今天", 1 => "昨天", < 7 => "过去 7 天", < 30 => "过去 30 天",
            _ => day.ToString(day.Year == DateTime.Today.Year ? "MMMM" : "yyyy年M月", Chinese)
        };
    }

    private static string ListDate(DateTime time) => time.ToString((DateTime.Today - time.Date).Days switch
    {
        0 => "tt h:mm", > 0 and < 7 => "dddd", _ => "M/d/yy"
    }, Chinese);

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
            string preview = n.Preview;
            return new NoteRow(n.Id, n.Title, preview.Length == 0 ? "无附加文本" : preview,
                n.Sample, ListDate(time), GroupFor(n),
                names.GetValueOrDefault(n.FolderId, ""), folder == null || Query.Length > 0 ?
                    Visibility.Visible : Visibility.Collapsed);
        }).ToList();
        var scope = (folder, tag, smart, Query);
        grouping = true;
        try { BindRows(Rows, rows, current?.Id, scope == localListScope); }
        finally { grouping = false; }
        localListScope = scope;
        if (reveal && Rows.SelectedItem != null) Rows.ScrollIntoView(Rows.SelectedItem);
        NoResults.Text = Query.Length == 0 ? "没有备忘录" : "找不到结果";
        NoResults.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListTitle.Text = Query.Length > 0 ? "搜索结果" : tag != null ? "#" + tag :
            folder == NotesStore.Trash ? "最近删除" : folder == null ? smart ?? "所有本机备忘录" :
            names.GetValueOrDefault(folder, "备忘录");
        ListCount.Text = $"{rows.Count} 个备忘录";
    }
}
