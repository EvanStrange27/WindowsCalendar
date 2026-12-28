using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Desktop;

internal static class MacNotesChecks
{
    internal static void Run(Action<bool, string> check, string? path)
    {
        var root = Path.Combine(Path.GetTempPath(), "WindowsCalendar-notes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Storage(check, Path.Combine(root, "storage"));
            Editing(check, Path.Combine(root, "editing"));
            Controls(check, path, Path.Combine(root, "window"));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Storage(Action<bool, string> check, string dir)
    {
        static bool Fails(Action a)
        {
            try { a(); return false; }
            catch (Exception e) when (NotesStore.IsFileError(e) || e is ArgumentException or InvalidOperationException)
            { return true; }
        }
        var preview = new NotesStore();
        check(!preview.Available && preview.Visible().Count == 0 && !preview.CanRecover &&
            Fails(() => preview.Import("", "不应写入")), "A disconnected preview never opens the user's profile");
        var store = new NotesStore(dir);
        int changes = 0;
        store.Changed += () => changes++;
        check(store.Available && !Directory.Exists(dir) && store.Notes.Count == 0 && store.Folders.Count == 1,
            "Creating the notes model never opens a real account or writes an empty database");
        var personal = store.SetFolder("灵感");
        check(Fails(() => store.SetFolder(" 灵感 ")) && Fails(() => store.RemoveFolder(NotesStore.Inbox)),
            "Duplicate folders and removal of the inbox are refused");
        var marker = "private-note-" + Guid.NewGuid().ToString("N");
        var a = store.Import("第一条", marker + "\r\n#创作 #创作", personal.Id);
        var b = store.Import("第二条", "另一个文件夹");
        check(changes == 3 && a.Title == "第一条" && a.Tags.SequenceEqual(["创作"]) &&
            store.Visible(personal.Id).Count == 1 && store.Visible(search: marker).Single().Id == a.Id,
            "Plain text import, tag de-duplication, search and folder scope");
        var pinned = store.Pin(a);
        check(store.Visible().First() == pinned && Fails(() => store.Update(a, NotesBody.Plain("旧改动"))),
            "Pinned notes sort first and stale object edits fail");
        var other = new NotesStore(dir);
        var older = other.Find(a.Id)!;
        check(older.Text == a.Text && older.Pinned && other.Folders[1] == personal, "Current-user round trip");
        var moved = store.Move(b, personal.Id);
        check(Fails(() => other.Pin(older)) && other.Find(a.Id)!.Pinned && new NotesStore(dir).Find(b.Id)!.FolderId == personal.Id,
            "Two stores cannot overwrite each other and a failed save leaves both records intact");
        var deleted = store.TrashOrRestore(moved);
        check(store.Visible(NotesStore.Trash).Single() == deleted && store.Visible().Single() == pinned &&
            Fails(() => store.Update(deleted, NotesBody.Plain("不可改"))) && Fails(() => store.Erase(pinned)),
            "Trash is outside normal search, read-only and required for permanent deletion");
        store.RemoveFolder(personal.Id);
        var restored = store.TrashOrRestore(store.Find(deleted.Id)!);
        check(restored.FolderId == NotesStore.Inbox && store.Visible(NotesStore.Inbox).Count == 2 &&
            store.Visible(NotesStore.Trash).Count == 0, "Removing a folder preserves its notes, including recoverable ones");
        store.Erase(store.TrashOrRestore(restored));
        check(new NotesStore(dir).Find(b.Id) == null && !Directory.EnumerateFiles(dir).Any(f =>
            Encoding.UTF8.GetString(File.ReadAllBytes(f)).Contains(marker)),
            "Erased note stays absent and neither protected snapshot contains the plaintext marker");
        var primary = Path.Combine(dir, "notes.protected");
        byte[] damaged = [1, 2, 3, 4, 5];
        File.WriteAllBytes(primary, damaged);
        var recovered = new NotesStore(dir);
        check(!recovered.Available && recovered.CanRecover && Fails(() => recovered.Import("禁止覆盖", "")) &&
            File.ReadAllBytes(primary).SequenceEqual(damaged), "An unreadable store is never overwritten on startup");
        recovered.Recover();
        check(recovered.Available && recovered.Find(a.Id)!.Text == a.Text &&
            recovered.Find(b.Id) == null && Directory.EnumerateFiles(dir, "*.damaged")
                .Any(f => File.ReadAllBytes(f).SequenceEqual(damaged)),
            "Explicit recovery retains the damaged original without resurrecting permanently erased notes");
        File.WriteAllBytes(primary, []);
        var truncated = new NotesStore(dir);
        truncated.Recover();
        check(truncated.Available && truncated.Find(a.Id)!.Text == a.Text &&
            Directory.EnumerateFiles(dir, "*.damaged").Any(f => new FileInfo(f).Length == 0),
            "Truncation to zero bytes is recoverable with the original retained");
    }

    private static void Editing(Action<bool, string> check, string dir)
    {
        var editor = new NotesEditor();
        var page = new NotesBody([
            new(new([new("周末", NotesMarks.Bold)], NotesStyle.Title)),
            new(new([new("路线", NotesMarks.Highlight | NotesMarks.Underline), new(" / 预算", NotesMarks.Italic)])),
            new(Table: [[[new([new("A")])], [new([new("B")])]], [[new([new("值一")])], [new([new("值二")])]]])
        ]);
        editor.LoadBody(page);
        var copy = editor.ReadBody();
        check(editor.SelectMatch("线 / 预") && editor.Selection.Text == "线 / 预" &&
            editor.SelectMatch("值二") && editor.Selection.Text == "值二", "Search spans formatted runs and table cells");
        check(editor.SelectMatch("值") && editor.SelectMatch("值", true) && editor.SelectMatch("值", true) &&
            editor.Selection.Start.Paragraph is { } selectedLine && new TextRange(selectedLine.ContentStart,
            selectedLine.ContentEnd).Text == "值一", "Next search result wraps to the first matching table cell");
        check(copy.Text == page.Text && copy.Blocks[1].Line!.Runs[0].Marks == (NotesMarks.Highlight | NotesMarks.Underline)
            && copy.Blocks[1].Line!.Runs[1].Marks == NotesMarks.Italic && copy.Blocks[2].Table!.Length == 2,
            "Rich paragraphs, text formatting and table cells survive the editor round trip");
        editor.LoadBody(NotesBody.Plain("行程\n雨伞"));
        var last = (Paragraph)editor.Document.Blocks.LastBlock!;
        editor.Selection.Select(last.ContentStart, last.ContentEnd);
        editor.Format(NotesStyle.Quote);
        editor.Mark(NotesMarks.Highlight);
        editor.Mark(NotesMarks.Bold);
        editor.Mark(NotesMarks.Underline);
        var formatted = editor.ReadBody().Blocks[1].Line!;
        check(formatted.Style == NotesStyle.Quote && formatted.Runs[0].Marks ==
            (NotesMarks.Bold | NotesMarks.Highlight | NotesMarks.Underline),
            "Formatting commands apply to selected text in a paragraph");
        editor.LoadBody(NotesBody.Plain("行程\n雨伞"));
        check(!editor.CanUndo, "Reopening the editor does not allow Undo into a different note");
        last = (Paragraph)editor.Document.Blocks.LastBlock!;
        editor.CaretPosition = last.ContentEnd;
        editor.Checklist();
        check(editor.ReadBody().Text.EndsWith("○ 雨伞"), "Create a checklist item at the caret");
        int toggles = 0;
        editor.CheckChanged += () => toggles++;
        var checkBox = (CheckBox)((InlineUIContainer)last.Inlines.FirstInline!).Child;
        checkBox.IsChecked = true;
        check(toggles == 1 && editor.ReadBody().Blocks.Last().Line?.Checked == true,
            "Local checklists use interactive controls and trigger autosave");
        editor.ToggleCheck(last);
        editor.ToggleCheck(last);
        check(editor.ReadBody().Text.EndsWith("◉ 雨伞"), "Checking an item preserves the text");
        editor.CaretPosition = last.ContentEnd;
        editor.Checklist();
        check(editor.ReadBody().Text == "行程\n雨伞", "Remove checklist formatting without deleting the item");
        editor.TableAction("new");
        check(editor.InTable && editor.ReadBody().Blocks[2].Table!.Length == 2, "Insert table at the caret");
        editor.TableAction("row");
        editor.TableAction("column");
        check(editor.ReadBody().Blocks[2].Table is { Length: 3 } rows && rows.All(r => r.Length == 3),
            "Insert a table row and a table column");
        editor.TableAction("remove");
        check(editor.ReadBody().Blocks.All(b => b.Table == null), "Remove the selected table only");
        editor.LoadBody(NotesBody.Plain("标题"));
        editor.CaretPosition = ((Paragraph)editor.Document.Blocks.LastBlock!).ContentEnd;
        check(editor.ContinueParagraph() && editor.ReadBody().Blocks.Last().Line?.Style == NotesStyle.Body,
            "Enter after the title changes to body text");
        editor.LoadBody(NotesBody.Plain("出门\n钥匙"));
        editor.CaretPosition = ((Paragraph)editor.Document.Blocks.LastBlock!).ContentEnd;
        editor.Checklist();
        check(editor.ContinueParagraph() && editor.ReadBody().Text == "出门\n○ 钥匙\n○ ",
            "Pressing Enter continues a checklist");
        check(editor.ContinueParagraph() && editor.ReadBody().Text == "出门\n○ 钥匙\n",
            "Pressing Enter again ends a blank checklist line");

        var picture = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 233, 166, 0, 255 }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using var data = new MemoryStream();
        encoder.Save(data);
        var bytes = data.ToArray();
        check(NotesPhoto.Supported(bytes) && !NotesPhoto.Supported(Encoding.UTF8.GetBytes("<Page>foo</Page>")),
            "Only bounded local JPEG and PNG data can be embedded");
        editor.LoadBody(NotesBody.Plain("旧清单\n◉ 检查"));
        check(editor.ReadBody().Blocks.Last().Line?.Checked == true, "Upgrade a legacy checklist without inserting text");
        editor.CaretPosition = editor.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        editor.AddFile(new NotesFile("plan.txt", "Coffee"u8.ToArray()));
        editor.AddPhoto(bytes);
        var saved = new NotesStore(dir).Create(editor.ReadBody());
        editor.LoadBody(new NotesStore(dir).Find(saved.Id)!.Body);
        var attachment = editor.ReadBody().Blocks.SelectMany(b => b.Line?.Runs ?? []).Single(r => r.File != null);
        check(attachment.File!.Name == "plan.txt" && attachment.File.Data.SequenceEqual("Coffee"u8.ToArray()),
            "Local document embeds files without storing a filesystem path");
        check(editor.ReadBody().Blocks.SelectMany(b => b.Line?.Runs ?? []).Single(r => r.Photo != null)
            .Photo!.SequenceEqual(bytes) && saved.Text.Contains(NotesPhoto.Label), "Embedded image round-trips without a path");
    }

    private static void Controls(Action<bool, string> check, string? path, string dir)
    {
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b));
        var store = new NotesStore(dir);
        var empty = new NotesWindow(store);
        check(empty.Empty.Visibility == Visibility.Visible && empty.Editor.IsReadOnly && empty.Flush(), "No seeded notes");
        if (path != null)
        {
            Render(path, "notes-empty", (FrameworkElement)empty.Content, 1032, 554);
            Render(path, "notes-card-empty", new NotesCard(store, false, false, 1, (_, _) => { }), 183, 183);
        }
        empty.OpenNote(null, true);
        check(empty.Flush() && store.Notes.Count == 0, "An untouched draft does not make a phantom note");
        empty.Editor.AppendText("读书摘录");
        check(empty.Flush() && store.Notes.Count == 1 && store.Notes[0].Text == "读书摘录", "First note saves from the editor");
        empty.Editor.AppendText("与思考");
        using (File.Open(Path.Combine(dir, "notes.protected.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            check(!empty.Flush() && !empty.EnterCloud() && empty.SaveActions.Visibility == Visibility.Visible &&
                empty.Editor.ReadBody().Text == "读书摘录与思考"
                && store.Notes[0].Text == "读书摘录", "Failed saves keep the pending draft and block a source change");
        }
        Click(empty.RetrySave);
        check(empty.ErrorBanner.Visibility == Visibility.Collapsed && store.Notes[0].Text == "读书摘录与思考",
            "A retry after a failed write uses the existing editor draft");
        empty.Editor.AppendText("。");
        check(empty.EnterCloud() && empty.CloudContent.Visibility == Visibility.Visible &&
            store.Notes[0].Title == "读书摘录与思考。" && empty.LeaveCloud(), "Switching sources flushes pending text");
        empty.Close();

        var trip = store.SetFolder("旅行");
        var ideas = store.SetFolder("灵感");
        store.Import("周六晚餐", "番茄、小葱、薄荷和橄榄油", NotesStore.Inbox);
        store.Import("图书馆", "一楼阅览区临窗的位置 #阅读", ideas.Id);
        store.Import("城市散步", "从旧车站出发，沿运河向北走。", trip.Id);
        store.Import("周末清单", "买花，取相片，整理花架。");
        var active = store.Pin(store.Create(new NotesBody([
            new(new([new("海边的一天", NotesMarks.Bold)], NotesStyle.Title)),
            new(new([new("周六早上乘车出发，下午沿海岸步道走到灯塔。")])),
            new(new([new("出发前", NotesMarks.Bold)], NotesStyle.Heading)),
            new(new([new("◉ "), new("订好车票")])),
            new(new([new("○ "), new("带相机和备用电池")])),
            new(new([new("○ "), new("下载离线地图")])),
            new(new([])),
            new(new([new("落日时间", NotesMarks.Bold), new("  18:20，提前半小时到观景台。")])),
            new(new([new("#旅行   #摄影")]))
        ]), trip.Id));
        var window = new NotesWindow(store);
        check(window.Rows.SelectedValue as string == active.Id && window.Editor.ReadBody().Text == active.Text,
            "A pinned selection opens with its document");
        check(window.FolderRows.Children.OfType<Button>().Count(b => b.AllowDrop) == store.Folders.Count + 1,
            "All local folders and trash accept drags from the note list");
        Click(window.LocalSection);
        check(window.FolderRows.Visibility == Visibility.Collapsed && window.Rows.Items.Count == 6,
            "Collapsing an account hides only its folders");
        Click(window.LocalSection);
        Click(window.SmartFolders.Children.OfType<Button>().Single(b =>
            System.Windows.Automation.AutomationProperties.GetName(b) == "核对清单"));
        check(window.Rows.Items.Count == 1 && window.ListTitle.Text == "核对清单" && window.Rows.SelectedValue as string == active.Id,
            "Smart folder filters checklist notes without altering their home folder");
        var ideaButton = window.FolderRows.Children.OfType<Button>().Single(b => b.Tag as string == ideas.Id);
        Click(ideaButton);
        check(window.Rows.Items.Count == 1 && window.Editor.ReadBody().Text.Contains("#阅读"), "Scope the list to one folder");
        Click(window.TagRows.Children.OfType<Button>().Single(b => b.Content as string == "#旅行"));
        check(window.Rows.Items.Count == 1 && window.Rows.SelectedValue as string == active.Id, "Filter notes by a tag");
        Click(window.FolderRows.Children.OfType<Button>().Single(b => b.Tag == null));
        if (path != null)
        {
            MacFrame.Theme(window, true);
            Render(path, "notes-dark", (FrameworkElement)window.Content, 1032, 554);
            MacFrame.Theme(window, false);
            Render(path, "notes", (FrameworkElement)window.Content, 1032, 554);
            Render(path, "notes-tablet", (FrameworkElement)window.Content, 1180, 780);
        }
        Click(window.FocusPage);
        check(window.ListPane.Width.Value == 0 && window.LeftPane.Width.Value == 0 &&
            window.BrowsePane.Visibility == Visibility.Collapsed && window.Editor.ReadBody().Text == active.Text,
            "Focus mode hides both sidebars and keeps the active note");
        if (path != null) Render(path, "notes-focused", (FrameworkElement)window.Content, 1180, 780);
        window.PageFind.Text = "落日时间";
        check(window.Editor.Selection.Text == "落日时间" && window.Rows.Items.Count == 6 &&
            window.PageFindNext.Visibility == Visibility.Visible,
            "Find in focus mode searches the selected rich document without filtering the library");
        window.PageFind.Text = "未写入的段落";
        check(window.PageNoMatch.Visibility == Visibility.Visible && window.Editor.ReadBody().Text == active.Text,
            "A missing match is indicated without editing the document");
        Click(window.FocusPage);
        check(window.LeftPane.Width.Value == 280 && window.ListPane.Width.Value == 340 &&
            window.PageFind.Text.Length == 0 && !window.PageFind.CanUndo,
            "Returning from focus restores tablet sidebar and list widths");
        Click(window.ShowGallery);
        check(window.EditorPane.Visibility == Visibility.Collapsed && Grid.GetColumnSpan(window.BrowsePane) == 3,
            "Gallery uses the list and editor columns together");
        if (path != null) Render(path, "notes-gallery", (FrameworkElement)window.Content, 1032, 554);
        Click(window.ShowList);
        Click(window.Find);
        window.Search.Text = "海岸";
        check(window.Rows.Items.Count == 1 && window.Rows.SelectedValue as string == active.Id && window.Editor.Selection.Text == "海岸",
            "Search matches note bodies and selects the result");
        Click(window.Find);
        Click(window.Trash);
        check(store.Visible(NotesStore.Trash).Single().Id == active.Id, "Toolbar trash is recoverable");
        window.OpenNote(active.Id, false);
        check(window.Editor.IsReadOnly && window.Restore.IsEnabled, "Trash opens in read-only mode");
        Click(window.Restore);
        check(store.Visible(NotesStore.Trash).Count == 0 && !window.Editor.IsReadOnly, "Restore opens the editable local note");
        Click(window.Sidebar);
        check(window.LeftPane.Width.Value == 0, "Hide folders while keeping toolbar controls");
        if (path != null) Render(path, "notes-compact", (FrameworkElement)window.Content, 760, 400);
        Click(window.Sidebar);
        window.Close();

        string? opened = null;
        bool create = false;
        var widget = new NotesCard(store, false, false, 1, (id, add) => { opened = id; create = add; });
        if (path != null)
        {
            Render(path, "notes-card", widget, 183, 183);
            Render(path, "notes-card-dark", new NotesCard(store, true, false, 1, (_, _) => { }), 183, 183);
        }
        var buttons = Descendants(widget).OfType<Button>().ToArray();
        check(buttons.Length == 4, "The desktop widget exposes compose and three recent note buttons");
        Click(buttons[0]);
        check(create, "Compose button opens a new note");
        Click(buttons[1]);
        check(!create && opened == active.Id, "The first widget row opens the pinned note");
        var privacy = new NotesCard(store, true, true, .7, (_, _) => throw new Exception());
        check(!Descendants(privacy).OfType<Button>().Any() && privacy.ContextMenu == null &&
            Descendants(privacy).OfType<TextBlock>().All(t => !t.Text.Contains(active.Title)),
            "The private widget omits names, previews, counts and controls");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Render(string dir, string name, FrameworkElement element, int width, int height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(dir, name + ".png"));
        encoder.Save(file);
    }
}
