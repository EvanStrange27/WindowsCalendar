using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void RichNotesChecks(Action<bool, string> check, string directory)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        var original = new CloudPiece(Key(), "table", "表格", Key(), [["标题", "数量"], ["柠檬", "三份"]],
            CellStyles: [[[new("标题", 1)], [new("数量", 1)]], [[], [new("三", 3), new("份", 8)]]]);
        var attachment = new CloudPiece(Key(), "file", "测试.txt", Key(), Size: 9);
        var sample = new CloudPaper([
            new([new("初秋", 3), new(" 参考", Link: "https://example.org/walk"), new(" 地图", 4, Color: "#AD7000")]),
            new([new("整理书单")], 103, Indent: 1), new([new("图书馆 📚")], 103, true),
            new([new(CloudPaper.Marker, Piece: original.Key)]), new([new(CloudPaper.Marker, Piece: attachment.Key)]),
            new([new("结束", 8, Font: "Arial", Points: 19, Highlight: 2)], Quote: true), new([])
        ], [original, attachment]);

        var editor = new CloudEditor();
        var pageWithLink = new CloudPaper([new([new("查阅"), new("线路", 1, "https://example.org/a"),
            new("地图", 2, "https://example.org/a"), new("。")])], []);
        editor.Load(pageWithLink.Text, pageWithLink);
        editor.Measure(new Size(500, 260));
        editor.Arrange(new Rect(0, 0, 500, 260));
        editor.UpdateLayout();
        var launches = new List<Uri>();
        editor.LaunchLink = launches.Add;
        var label = ((Paragraph)editor.Document.Blocks.FirstBlock).Inlines.OfType<Run>().Single(r => r.Text == "线路");
        var rect = label.ContentStart.GetPositionAtOffset(1)!.GetCharacterRect(LogicalDirection.Forward);
        var point = new Point(rect.Left + 1, rect.Top + rect.Height / 2);
        editor.StartLink(point, true);
        editor.EndLink(point);
        check(launches.Count == 1 && launches[0].AbsoluteUri == "https://example.org/a", "Hit a rendered link in the note");
        editor.StartLink(point, true);
        editor.TrackLink(new Point(point.X + SystemParameters.MinimumHorizontalDragDistance + 1, point.Y), true);
        editor.EndLink(point);
        editor.StartLink(point, true);
        editor.Select(2, 2);
        editor.EndLink(point);
        editor.Select(2, 0);
        check(launches.Count == 1, "Dragging or selecting link text does not open a browser");
        launches.Clear();
        var range = editor.LinkAt(4)!;
        check(range is { Start: 2, Length: 4 } && editor.LinkAt(1) == null && editor.LinkAt(6) == null,
            "A link spans differently formatted runs and excludes neighboring punctuation");
        MenuItem Command(AppMenu menu, string label) => menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, label));
        editor.IsReadOnly = true;
        var menu = editor.LinkMenu(range, true);
        Command(menu, "打开链接").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(launches.Single().AbsoluteUri == range.Address && !menu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "移除链接")) &&
            editor.Capture().Same(pageWithLink), "Read-only links open without changing the note");
        editor.IsReadOnly = false;
        var expired = editor.LinkMenu(range, true, () => false);
        Command(expired, "打开链接").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(launches.Count == 1 && !editor.ShowLink(0, 4, () => false) && !editor.ShowLink(1, 1, () => true),
            "Expired navigation cannot request an external launch");
        editor.SetLink(2, 4, "https://example.org/b");
        editor.OpenLink(range);
        check(launches.Count == 1 && editor.LinkAt(5)?.Address == "https://example.org/b",
            "Editing a link invalidates the old target");
        Command(editor.LinkMenu(editor.LinkAt(2)!, true), "移除链接").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        check(editor.LinkAt(3) == null && editor.Text == pageWithLink.Text &&
            editor.Capture().Lines[0].Runs.Select(r => r.Marks).SequenceEqual([0, 1, 2, 0]),
            "Removing a link preserves its label and formatting");
        editor.SetLink(1, 3, "https://example.org/c");
        check(editor.LinkAt(1) is { Start: 1, Length: 3 } && editor.Text == pageWithLink.Text, "Link a selected substring");
        editor.Undo();
        check(editor.LinkAt(1) == null && editor.Text == pageWithLink.Text, "Link formatting is one undo step");
        foreach (string invalid in new[] { "file:///sample", "javascript:void(0)", "https://user@example.org", "a.exe", "https://example.org/\n" })
            check(CloudEditor.WebAddress(invalid) == null, "Do not launch an unsafe target");
        var placeholder = new CloudPiece(original.Key, "preview", "表格（仅预览）", original.Version);
        var legacy = sample with { Objects = [placeholder, attachment] };
        var otherVersion = sample with { Objects = [original with { Version = Key() }, attachment] };
        var otherKey = sample with { Objects = [original with { Key = Key() }, attachment] };
        check(legacy.Same(sample, receipt: true) && !legacy.Same(sample) && !legacy.Same(otherVersion, receipt: true) &&
            !legacy.Same(otherKey, receipt: true) && legacy.ResolveTables(otherVersion).Same(legacy),
            "Only the same version of the same table can satisfy a previous placeholder receipt");
        editor.Load(legacy.Text, legacy);
        editor.AppendText("继续输入");
        editor.Rebase(legacy, sample);
        check(editor.Blocks().First().Cells.Count() == 4 && editor.Capture().Text.EndsWith("继续输入") &&
            editor.Capture().Objects[0].Cells![0][0] == "标题", "A late upgrade of a placeholder keeps active typing and draws the table");
        editor.Load(sample.Text, sample);
        check(sample.Same(editor.Capture()) && sample.Valid(sample.Text, false) && !editor.CanUndo,
            "Round trip phone marks, quote, font, color, link, checklist, table, attachment and final break");
        check(sample.Readable().Contains("柠檬\t三份") && sample.Readable().Contains("测试.txt") &&
            sample.Readable().Contains("☑ 图书馆"), "Text export contains readable attachments and table cells");
        var box = (CheckBox)((InlineUIContainer)((Paragraph)editor.Document.Blocks.ElementAt(1)).Inlines.FirstInline!).Child;
        var control = new CheckBoxAutomationPeer(box);
        ((IToggleProvider)control.GetPattern(PatternInterface.Toggle)!).Toggle();
        var toggled = editor.Capture();
        check(toggled.Lines[1].Done && toggled.Text == sample.Text && !sample.Same(toggled),
            "Keyboard and assistive toggles change the model without changing plain text");
        var grid = editor.Blocks().First();
        var cell = new TextBoxAutomationPeer(grid.Cells.Last());
        ((IValueProvider)cell.GetPattern(PatternInterface.Value)!).SetValue("两份 🍋");
        var edited = editor.Capture();
        check(grid.Cells.First().Tag is TextBlock { Inlines.FirstInline.FontWeight: var weight } && weight == FontWeights.Bold &&
            grid.Cells.Last().Tag is TextBlock styled && string.Concat(styled.Inlines.OfType<Run>().Select(r => r.Text)) == "两份 🍋",
            "Device cell formatting renders on top of editable values and tracks local changes");
        check(edited.Objects[0].Cells![1][1] == "两份 🍋" && toggled.Objects[0].Cells![1][1] == "三份" &&
            edited.Lines[0].Runs.SequenceEqual(sample.Lines[0].Runs),
            "Editing one table cell cannot modify an earlier pending write or other styles");
        editor.IsReadOnly = true;
        box.IsChecked = false;
        grid.Resize(0, 1);
        check(box.IsChecked == true && editor.Capture().Same(edited) && grid.Cells.All(c => c.IsReadOnly),
            "Recently deleted controls cannot change until restored");
        editor.IsReadOnly = false;
        grid.Resize(0, 1);
        check(grid.Cells.Count() == 6 && grid.Cells.ElementAt(4).Text == "两份 🍋", "Append a column without moving cell text");
        editor.Select(1, 0);
        editor.SelectedText = "😊";
        check(editor.Text.StartsWith("初😊秋") && editor.Capture().Lines[0].Runs.Any(r => r.Link != null) &&
            editor.Capture().Objects.Length == 2, "Inline input keeps a following link and child references");
        editor.Select(0, 0);
        editor.InsertTable();
        check(editor.Capture().Lines[1].Text.StartsWith("初😊秋") && editor.Blocks().Count() == 3,
            "A table at offset zero leaves the existing paragraph intact");
        var block = editor.Blocks().First();
        editor.RemoveObject(block);
        check(editor.Capture().Objects.Length == 2 && !editor.ContainsObject(block),
            "Removal drops only the selected embedded object");

        var checkedList = new CloudPaper([new([new("周一", Link: "https://example.org/1")], 103, true)], []);
        editor.Load(checkedList.Text, checkedList);
        editor.Select(0, 0);
        editor.BreakParagraph();
        check(editor.Capture().Lines is [{ Kind: 103, Done: false, Text: "" }, { Kind: 103, Done: true, Text: "周一" }],
            "Return before a checked task keeps the check with the existing text");
        editor.Load(checkedList.Text, checkedList);
        editor.Select(checkedList.Text.Length, 0);
        editor.BreakParagraph();
        check(editor.Capture().Lines is [{ Kind: 103, Done: true }, { Kind: 103, Done: false, Text: "" }],
            "Return continues a checklist with an unchecked control");
        editor.BreakParagraph();
        check(editor.Capture().Lines is [{ Kind: 103, Done: true }, { Kind: 3, Text: "" }],
            "A second Return ends the empty checklist item");
        editor.Load(checkedList.Text, checkedList);
        editor.Select(0, 0);
        editor.InsertTable();
        check(editor.Capture().Lines[1] is { Kind: 103, Done: true } && editor.Capture().Lines[1].Runs[0].Link != null,
            "A new table before a checked task cannot uncheck it or drop its link");
        editor.Load(checkedList.Text, checkedList);
        editor.PrependText("说明\n日程\n");
        check(editor.Capture().Lines is [{ Kind: 3 }, { Kind: 3 }, { Kind: 103, Done: true }] &&
            editor.Capture().Lines[2].Runs[0].Link != null,
            "Pasting a heading preserves a checked first paragraph with its original link");
        editor.Text = "";
        editor.InsertTable();
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null,
            new byte[] { 30, 139, 241, 255 }, 4)));
        using var bytes = new MemoryStream();
        png.Save(bytes);
        var pngPath = Path.Combine(directory, "校验.png");
        var filePath = Path.Combine(directory, "行程.txt");
        File.WriteAllBytes(pngPath, bytes.ToArray());
        File.WriteAllBytes(filePath, "one"u8.ToArray());
        editor.AddFiles([pngPath, filePath]);
        var first = editor.Capture();
        check(editor.AllowDrop && first.Objects[1].Name == "校验.png" && first.Objects[2].Name == "行程.txt" &&
            first.Objects[1].Data!.SequenceEqual(bytes.ToArray()), "Picker, paste and drop import only file names and original bytes");
        check(first.Valid(first.Text, true) && first.Objects.Select(o => o.Kind).SequenceEqual(["table", "image", "file"]),
            "Embedded image and file bytes stay in the encrypted draft until acknowledged");

        var folder = new CloudFolder(Key(), "备忘录", null, false, true, true);
        var vault = Path.Combine(directory, "rich-queue");
        string owner = Key();
        var disk = new NotesArchive(vault);
        disk.Store(owner, [folder], [], checkedCatalog: true);
        var create = disk.Enqueue(owner, "create", null, folder.Id, "计划", first.Text, null, first);
        var preview = disk.Preview(owner).Opened.Single();
        disk.MarkSent(owner, create, true);
        editor.Blocks().First().Cells.First().Text = "后续改动";
        var second = editor.Capture();
        disk.Enqueue(owner, "update", preview, null, "计划", second.Text, null, second);
        disk = new NotesArchive(vault);
        var writes = disk.Load(owner).Outbox;
        check(ReferenceEquals(writes[0].Paper!.Objects[1].Data, writes[1].Paper!.Objects[1].Data) &&
            ReferenceEquals(writes[1].Original!.Paper!.Objects[2].Data, writes[0].Paper!.Objects[2].Data) &&
            writes[1].Paper!.Objects[2].Data!.SequenceEqual("one"u8.ToArray()),
            "Repeated references to a pending upload use one copy per encrypted snapshot");
        check(disk.Load(owner).Outbox.Length == 2 && disk.Preview(owner).Opened.Single().Paper!.Same(second) &&
            disk.Load(owner).Rows.Length == 0 && !File.ReadAllText(Directory.GetFiles(vault, "*.protected", SearchOption.AllDirectories).Single())
                .Contains("行程.txt"), "Encrypted restart keeps both a sent creation and newer local cells");
        var actual = first.Objects.Select(o => o with
        {
            Key = Key(), Version = Key(), Data = null, Preview = o.Kind == "image" ? o.Data : null
        }).ToArray();
        var ack = first.Rebase(first, first with { Objects = actual });
        var withoutImages = ack.WithoutPreviews();
        var changedImage = withoutImages with { Objects = withoutImages.Objects.Select(o => o with { Version = Key() }).ToArray() };
        check(withoutImages.WithCachedPreviews(ack).Objects[1].Preview!.SequenceEqual(bytes.ToArray()) &&
            changedImage.WithCachedPreviews(ack).Objects[1].Preview == null,
            "Move, trash and restore keep only version-matched inline images without downloading them again");
        string revision = Key();
        var saved = new CloudNote(Key(), folder.Id, "计划", "表格", DateTimeOffset.Now, false, false,
            first.Text, revision, true, revision, true, true, Paper: ack);
        var result = new CloudNotesResult { Account = owner, Handle = "test", Selected = saved };
        result.Validate(owner, create.Query("test"));
        disk.Acknowledge(owner, create, result);
        editor.Rebase(first, ack);
        var waiting = disk.Load(owner).Outbox.Single().Query("test");
        waiting.Validate();
        check(create.Query("test").Replica is { Length: 32 } actor && waiting.Replica == actor &&
            new NotesArchive(vault).Load(owner).Replica == actor && new NotesArchive(null).Load(owner).Replica != actor &&
            new NotesArchive(vault).Load(Key()).Replica != actor,
            "A stable archive-specific actor survives a restart without being shared across accounts or installations");
        check(waiting.Id == saved.Id && waiting.Version == saved.Version && waiting.Paper!.Objects.All(o => o.Data == null &&
            o.Preview == null && o.Version != null) && waiting.Paper.Objects[0].Cells![0][0] == "后续改动" &&
            editor.Capture().Same(disk.Preview(owner).Opened.Single().Paper),
            "An upload receipt rebases the next edit and live controls without losing input or uploading twice");
        var draft = disk.Withdraw(owner, disk.Load(owner).Outbox.Single(), true);
        check(draft!.Paper!.Objects[0].Cells![0][0] == "后续改动" && new NotesArchive(vault).Load(owner).Drafts.Length == 1,
            "An uncertain result retains the edited table and links in the recovery draft");
        check(!first.Valid(first.Text + CloudPaper.Marker, true) && !(first with { Objects = [] }).Valid(first.Text, true),
            "An orphan marker can never become a text-only write");
    }
}
