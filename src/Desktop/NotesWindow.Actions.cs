using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private const string NoteDragFormat = "WindowsCalendar.Notes";
    private string? draggedId;

    private void EnableFolderMoves()
    {
        Point start = default;
        string? source = null;
        Rows.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(Rows);
            source = ItemsControl.ContainerFromElement(Rows, e.OriginalSource as DependencyObject)
                is ListBoxItem { DataContext: NoteRow row } ? row.Id : null;
        };
        Rows.PreviewMouseLeftButtonUp += (_, _) => source = null;
        Rows.PreviewMouseMove += (_, e) =>
        {
            if (source == null || e.LeftButton != MouseButtonState.Pressed || source != current?.Id ||
                !Writable || draggedId != null) return;
            var delta = e.GetPosition(Rows) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            source = null;
            if (!SaveLocal()) return;
            // The transferable object contains neither a note identifier nor its text.
            // The source stays inside this window and is checked again at the drop.
            draggedId = current?.Id;
            try { DragDrop.DoDragDrop(Rows, new DataObject(NoteDragFormat, "1"), DragDropEffects.Move); }
            catch (System.Runtime.InteropServices.ExternalException) { Error("无法拖动这条备忘录，请使用“移到”。"); }
            finally { draggedId = null; }
        };
    }

    private void FolderDrop(Button target, string id)
    {
        target.AllowDrop = true;
        bool Accept(DragEventArgs e) => Writable && current != null && current.Id == draggedId &&
            current.FolderId != id && e.Data.GetDataPresent(NoteDragFormat, false);
        void Reset()
        {
            if (!CloudVisible && folder == id && tag == null && smart == null && Query.Length == 0)
                target.SetResourceReference(Control.BackgroundProperty, "NotesFolderSelection");
            else target.ClearValue(Control.BackgroundProperty);
        }
        target.DragOver += (_, e) =>
        {
            e.Effects = Accept(e) ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Move) target.SetResourceReference(Control.BackgroundProperty, "NotesSelected");
            e.Handled = true;
        };
        target.DragLeave += (_, _) => Reset();
        target.Drop += (_, e) =>
        {
            Reset();
            e.Handled = true;
            if (!Accept(e)) { e.Effects = DragDropEffects.None; return; }
            if (id == NotesStore.Trash) DeleteCurrent();
            else ChangeCurrent(n => store.Move(n, id), reveal: true);
            e.Effects = DragDropEffects.Move;
        };
    }

    private static void Present(Button owner, AppMenu menu)
    {
        menu.Placement = PlacementMode.Bottom;
        menu.PlacementTarget = owner;
        menu.IsOpen = true;
    }

    private void SetupMenus()
    {
        EnableFolderMoves();
        Checks.Click += (_, _) => Editor.Checklist();
        Attach.Click += (_, _) =>
        {
            var choices = new AppMenu();
            choices.Add("插入图片…", "\uEB9F", AddPhoto);
            choices.Add("附加文件…", "\uE723", AddFile);
            Present(Attach, choices);
        };
        Highlight.Click += (_, _) => Editor.Mark(NotesMarks.Highlight);
        Format.Click += (_, _) =>
        {
            var menu = new AppMenu();
            foreach (var (label, role) in new[] { ("标题", NotesStyle.Title), ("小标题", NotesStyle.Heading),
                ("副标题", NotesStyle.Subheading), ("正文", NotesStyle.Body), ("等宽", NotesStyle.Code), ("引用", NotesStyle.Quote) })
                menu.Add(label, null, () => Editor.Format(role));
            menu.Divide();
            menu.Add("粗体", "\uE8DD", () => Editor.Mark(NotesMarks.Bold));
            menu.Add("斜体", "\uE8DB", () => Editor.Mark(NotesMarks.Italic));
            menu.Add("下划线", "\uE8DC", () => Editor.Mark(NotesMarks.Underline));
            menu.Add("删除线", "\uEDE0", () => Editor.Mark(NotesMarks.Strike));
            menu.Add("高亮", "\uE7E6", () => Editor.Mark(NotesMarks.Highlight));
            menu.Divide();
            menu.Add("项目符号列表", "\uE8FD", Editor.Bullets);
            menu.Add("编号列表", "\uEA37", Editor.Numbers);
            menu.Add("核对清单", "\uE73A", Editor.Checklist);
            Present(Format, menu);
        };
        Tables.Click += (_, _) =>
        {
            if (!Editor.InTable) { Editor.TableAction("new"); return; }
            var menu = new AppMenu();
            menu.Add("在下方添加行", "\uE710", () => Editor.TableAction("row"));
            menu.Add("在右侧添加列", "\uE710", () => Editor.TableAction("column"));
            menu.Divide();
            menu.Add("删除行", "\uE74D", () => Editor.TableAction("removeRow"), destructive: true);
            menu.Add("删除列", "\uE74D", () => Editor.TableAction("removeColumn"), destructive: true);
            menu.Add("删除表格", "\uE74D", () => Editor.TableAction("remove"), destructive: true);
            Present(Tables, menu);
        };
        MoveTo.Click += (_, _) =>
        {
            if (!SaveLocal() || current == null) return;
            var menu = new AppMenu();
            MoveChoices(menu.Items);
            Present(MoveTo, menu);
        };
        More.Click += (_, _) =>
        {
            if (SaveLocal()) Present(More, NotesMenu());
        };
        var edit = new AppMenu();
        foreach (var (name, glyph, command) in new[]
            {
                ("剪切", "\uE8C6", ApplicationCommands.Cut), ("拷贝", "\uE8C8", ApplicationCommands.Copy),
                ("粘贴", "\uE77F", ApplicationCommands.Paste), ("全选", "\uE8B3", ApplicationCommands.SelectAll)
            })
        {
            var entry = edit.Add(name, glyph);
            entry.CommandTarget = Editor;
            entry.Command = command;
        }
        edit.Divide();
        edit.Add("插入本机照片", "\uE91B", AddPhoto);
        edit.Add("附加文件…", "\uE723", AddFile);
        edit.Add("核对清单", "\uE73A", Editor.Checklist);
        edit.Add("切换勾选状态", "\uE73E", () => Editor.ToggleCheck());
        Editor.ContextMenu = edit;
        FolderPane.ContextMenu = new AppMenu();
        ((AppMenu)FolderPane.ContextMenu).Add("新建文件夹", "\uE8F4", () => FolderPrompt());
    }

    private void AddFile()
    {
        if (!Writable || !SaveLocal()) return;
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "附加文件", AddToRecent = false, CheckFileExists = true };
        if (picker.ShowDialog(this) != true || !Writable) return;
        try
        {
            using var stream = System.IO.File.OpenRead(picker.FileName);
            if (stream.Length is <= 0 or > NotesFile.Limit) throw new System.IO.InvalidDataException();
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            Editor.AddFile(new(System.IO.Path.GetFileName(picker.FileName), bytes));
        }
        catch (Exception ex) when (App.IsStorageError(ex) || ex is ArgumentException)
        {
            Error("无法附加这个文件。请选择非空、不超过 8 MB 的文件。");
        }
    }

    private void AddPhoto()
    {
        if (!Writable || !SaveLocal()) return;
        try
        {
            if (NotesPhoto.Pick(this) is { } data && Writable) Editor.AddPhoto(data);
        }
        catch (Exception e) when (NotesPhoto.Invalid(e))
        {
            Error("无法插入这张照片。请选择不超过 8 MB 的 JPEG 或 PNG 图片。");
        }
    }

    private AppMenu NotesMenu()
    {
        var menu = new AppMenu();
        menu.Add("新建备忘录", "\uE70F", () => OpenNote(null, true), store.Available);
        if (current == null) return menu;
        if (current.Deleted == null)
        {
            menu.Add(current.Pinned ? "取消置顶" : "置顶备忘录", current.Pinned ? "\uE77A" : "\uE718",
                () => ChangeCurrent(store.Pin));
            var move = menu.Add("移到", "\uE8B7");
            MoveChoices(move.Items);
            menu.Add("制作副本", "\uE8C8", () =>
            {
                if (!SaveLocal() || current == null) return;
                LocalNote? copy = null;
                if (Protect(() => copy = store.Create(current.Body, current.FolderId))) OpenNote(copy!.Id, false);
            });
            AddCloudCopyChoices(menu);
        }
        else menu.Add("恢复", "\uE7A7", () => ChangeCurrent(store.TrashOrRestore, reveal: true));
        menu.Add("拷贝为纯文本", "\uE8C8", () =>
        {
            if (!SaveLocal() || current == null) return;
            try { Clipboard.SetText(current.Text); }
            catch (System.Runtime.InteropServices.ExternalException) { Error("剪贴板正忙，请稍后重试。"); }
        });
        menu.Divide();
        menu.Add(current.Deleted == null ? "删除备忘录" : "彻底删除", "\uE74D", DeleteCurrent, destructive: true);
        return menu;
    }

    private void MoveChoices(ItemCollection choices)
    {
        foreach (var f in store.Folders)
        {
            var item = new MenuItem { Header = f.Name, IsChecked = f.Id == current?.FolderId,
                IsEnabled = f.Id != current?.FolderId, Icon = AppMenu.Symbol("\uE8B7") };
            item.Click += (_, _) => ChangeCurrent(n => store.Move(n, f.Id), reveal: true);
            choices.Add(item);
        }
    }

    private void ChangeCurrent(Func<LocalNote, LocalNote> action, bool reveal = false)
    {
        if (!SaveLocal() || current == null) return;
        var previous = current;
        LocalNote? next = null;
        if (!Protect(() => next = action(previous))) return;
        if (reveal) { OpenNote(next!.Id, false); return; }
        if (next!.Deleted != null || smart != null && !SmartMatch(next, smart)) SelectFirst();
        else
        {
            current = next;
            RefreshControls();
            DrawFolders();
            DrawList(true);
        }
    }

    private void DeleteCurrent()
    {
        if (!SaveLocal()) return;
        if (current == null) { if (pending) SelectFirst(); return; }
        if (current.Deleted == null) { ChangeCurrent(store.TrashOrRestore); return; }
        if (MessageBox.Show(this, "从“最近删除”中彻底删除这条备忘录？此操作无法撤销。", "备忘录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Protect(() => store.Erase(current))) SelectFirst();
    }

    private void SelectFolder(string? id, string? selectedTag = null, string? smartGroup = null)
    {
        if (!LeaveCloud() || !SaveLocal(updateList: false)) return;
        ClearQuery();
        folder = id;
        tag = selectedTag;
        smart = smartGroup;
        SelectFirst();
    }

    private void FolderPrompt(NotesFolder? existing = null)
    {
        if (CloudVisible) { _ = CreateCloudFolderAsync(); return; }
        if (!LeaveCloud() || !SaveLocal() || !store.Available) return;
        var prompt = new NamePrompt(existing == null ? "新建文件夹" : "重命名文件夹", "离线演示", existing?.Name ?? "")
        {
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        if (prompt.ShowDialog() != true) return;
        NotesFolder? result = null;
        if (Protect(() => result = store.SetFolder(prompt.Value, existing?.Id))) SelectFolder(result!.Id);
    }

    private void RemoveFolder(NotesFolder f)
    {
        if (!LeaveCloud() || !SaveLocal()) return;
        if (MessageBox.Show(this, $"删除文件夹「{f.Name}」？其中的备忘录将移回“备忘录”文件夹。", "备忘录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (Protect(() => store.RemoveFolder(f.Id))) SelectFolder(NotesStore.Inbox);
    }

    private void DrawFolders()
    {
        if (archive != null) return;
        FolderRows.Children.Clear();
        SmartFolders.Children.Clear();
        var counts = store.Notes.Where(n => n.Deleted == null).GroupBy(n => n.FolderId).ToDictionary(g => g.Key, g => g.Count());
        void Add(string? id, string name, int count, string icon, NotesFolder? f = null, string? accent = null)
        {
            var row = new DockPanel();
            var glyph = AppMenu.Symbol(icon, accent == null ? 20 : 16);
            if (accent == null)
            {
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "NotesIcon");
                glyph.Margin = new(1, 0, 10, 0);
                row.Children.Add(glyph);
            }
            else
            {
                glyph.Foreground = Brushes.White;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                row.Children.Add(new Border { Width = 26, Height = 26, Margin = new(-2, 0, 9, 0),
                    CornerRadius = new CornerRadius(7), Background = Palette.Color(accent), Child = glyph });
            }
            var badge = new TextBlock { Text = count.ToString(), FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
                Margin = new(5, 0, 1, 0) };
            badge.SetResourceReference(TextBlock.ForegroundProperty, "MacMuted");
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);
            row.Children.Add(FolderName(name, id == null && accent == null));
            var button = new Button { Content = row, Style = (Style)FindResource("Folder"), Tag = id };
            AutomationProperties.SetName(button, name);
            if (!CloudVisible && folder == id && tag == null && Query.Length == 0 && smart == (accent == null ? null : name))
                button.SetResourceReference(Control.BackgroundProperty, "NotesFolderSelection");
            if (accent != null)
            {
                button.Click += (_, _) => SelectFolder(null, smartGroup: name);
                SmartFolders.Children.Add(button);
                return;
            }
            button.Click += (_, _) => SelectFolder(id);
            if (id != null) FolderDrop(button, id);
            var menu = new AppMenu();
            if (id != NotesStore.Trash)
                menu.Add("新建备忘录", "\uE70F", () => { SelectFolder(id); if (!CloudVisible) OpenNote(null, true); }, store.Available);
            menu.Add("新建文件夹", "\uE8F4", () => FolderPrompt(), store.Available);
            if (f != null && f.Id != NotesStore.Inbox)
            {
                menu.Add("重命名", "\uE8AC", () => FolderPrompt(f));
                menu.Divide();
                menu.Add("删除文件夹", "\uE74D", () => RemoveFolder(f), destructive: true);
            }
            button.ContextMenu = menu;
            FolderRows.Children.Add(button);
        }
        foreach (var (group, icon, color) in new[] { ("置顶", "\uE718", "#DBA931"), ("核对清单", "\uE73A", "#44B871"),
            ("附件", "\uE723", "#409DDC") })
        {
            int total = store.Notes.Count(n => SmartMatch(n, group));
            if (total > 0 || smart == group) Add(null, group, total, icon, accent: color);
        }
        Add(null, "所有本机备忘录", counts.Values.Sum(), "\uE8B7");
        foreach (var f in store.Folders) Add(f.Id, f.Name, counts.GetValueOrDefault(f.Id), "\uE8B7", f);
        Add(NotesStore.Trash, "最近删除", store.Notes.Count(n => n.Deleted != null), "\uE74D");
        TagRows.Children.Clear();
        foreach (var value in store.Notes.Where(n => n.Deleted == null).SelectMany(n => n.Tags)
                     .Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            var button = new Button { Content = "#" + value, Style = (Style)FindResource("MacTool"),
                Margin = new(1, 0, 6, 7), Padding = new(8, 0, 8, 0), FontSize = 14, Height = 30, MaxWidth = 158 };
            button.SetResourceReference(Control.BackgroundProperty,
                !CloudVisible && tag == value && Query.Length == 0 ? "NotesSelected" : "NotesFolderSelection");
            button.Click += (_, _) => SelectFolder(null, value);
            TagRows.Children.Add(button);
        }
        TagsBlock.Visibility = TagRows.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
