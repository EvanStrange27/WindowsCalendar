using System.IO;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

public sealed class NotesEditor : RichTextBox
{
    private const string OpenCheck = "○ ", DoneCheck = "◉ ", Bullet = "• ";
    private static readonly Brush Gold = Palette.Color("#DDA304");
    private static readonly Brush Highlight = Palette.Alpha("#FFC229", 84);
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private static readonly Thickness ParagraphMargin = new(0, 0, 0, 4);

    public NotesEditor()
    {
        IsDocumentEnabled = true;
        AllowDrop = false;
        IsInactiveSelectionHighlightEnabled = true;
        SelectionBrush = Palette.Color("#F1BB29");
        SelectionOpacity = .58;
        DataObject.AddPastingHandler(this, (_, e) =>
        {
            if (e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText))
                e.FormatToApply = DataFormats.UnicodeText;
            else e.CancelCommand();
        });
        CommandManager.AddPreviewExecutedHandler(this, (_, e) =>
        {
            if (e.Command != EditingCommands.ToggleBullets && e.Command != EditingCommands.ToggleNumbering) return;
            e.Handled = true;
            if (!IsReadOnly) Prefix(e.Command == EditingCommands.ToggleBullets ? Bullet : "1. ");
        });
        PreviewKeyDown += KeyPressed;
    }

    internal event Action? CheckChanged;

    private InlineUIContainer Check(bool value)
    {
        var box = new CheckBox { IsChecked = value, Cursor = Cursors.Hand };
        box.SetResourceReference(StyleProperty, "CloudCheckStyle");
        System.Windows.Automation.AutomationProperties.SetName(box, "核对清单项");
        void Changed(object sender, RoutedEventArgs args)
        {
            if (box.IsChecked == value) return;
            if (IsReadOnly) { box.IsChecked = value; return; }
            value = box.IsChecked == true;
            CheckChanged?.Invoke();
        }
        box.Checked += Changed;
        box.Unchecked += Changed;
        return new(box) { BaselineAlignment = BaselineAlignment.Center };
    }

    private static InlineUIContainer? LeadingCheck(Paragraph p) =>
        p.Inlines.FirstOrDefault(i => i is not Run { Text.Length: 0 }) is
            InlineUIContainer { Child: CheckBox } first ? first : null;

    private Button FileButton(NotesFile file)
    {
        var button = new Button
        {
            Tag = file, ToolTip = "另存附件", Padding = new(12, 7, 12, 7), Margin = new(0, 3, 0, 4),
            Content = new TextBlock { Text = $"{file.Name}    {Math.Ceiling(file.Data.Length / 1024d)} KB",
                MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis },
            Cursor = Cursors.Hand
        };
        System.Windows.Automation.AutomationProperties.SetName(button, "另存附件 " + file.Name);
        button.Click += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } owner) return;
            var save = new Microsoft.Win32.SaveFileDialog { FileName = file.Name, AddToRecent = false };
            try
            {
                if (save.ShowDialog(owner) == true) File.WriteAllBytes(save.FileName, file.Data);
            }
            catch (Exception e) when (App.IsStorageError(e) || e is ArgumentException)
            {
                MessageBox.Show(owner, "无法保存附件，请选择其他位置。", "备忘录");
            }
        };
        return button;
    }

    private static void StyleParagraph(Paragraph p, NotesStyle role, int indent = 0)
    {
        p.Tag = role;
        p.FontSize = role switch
        {
            NotesStyle.Title => 26, NotesStyle.Heading => 21, NotesStyle.Subheading => 18,
            NotesStyle.Code => 16, _ => 17
        };
        p.FontWeight = role is NotesStyle.Title or NotesStyle.Heading or NotesStyle.Subheading
            ? FontWeights.Bold : FontWeights.Normal;
        p.FontFamily = role == NotesStyle.Code ? Mono : WidgetFonts.Text;
        p.Margin = new(20 * Math.Clamp(indent, 0, 16), 0, 0, role is NotesStyle.Title or NotesStyle.Heading ? 8 : 4);
        p.BorderBrush = Gold;
        p.BorderThickness = role == NotesStyle.Quote ? new(3, 0, 0, 0) : new(0);
        p.Padding = role == NotesStyle.Quote ? new(10, 0, 0, 0) : new(0);
    }

    private Paragraph ParagraphFor(NotesLine line)
    {
        var p = new Paragraph();
        StyleParagraph(p, line.Style, line.Indent);
        foreach (var r in line.Runs)
        {
            if (r.File is { } file)
            {
                p.Inlines.Add(new InlineUIContainer(FileButton(file)));
                continue;
            }
            if (r.Photo is { } bytes)
            {
                p.Inlines.Add(new InlineUIContainer(NotesPhoto.View(bytes, loading: true)));
                continue;
            }
            if (r.Text.Length == 0) continue;
            var run = new Run(r.Text)
            {
                FontWeight = r.Marks.HasFlag(NotesMarks.Bold) ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = r.Marks.HasFlag(NotesMarks.Italic) ? FontStyles.Italic : FontStyles.Normal
            };
            var decorations = new TextDecorationCollection();
            if (r.Marks.HasFlag(NotesMarks.Underline)) decorations.Add(TextDecorations.Underline);
            if (r.Marks.HasFlag(NotesMarks.Strike)) decorations.Add(TextDecorations.Strikethrough);
            if (decorations.Count != 0) run.TextDecorations = decorations;
            if (r.Marks.HasFlag(NotesMarks.Highlight)) run.Background = Highlight;
            p.Inlines.Add(run);
        }
        // Previous local archives used a leading circle. Convert it to an interactive
        // control on load, keeping the original ranges of the following text.
        if (line.Checked is { } done)
        {
            var box = Check(done);
            if (p.Inlines.FirstInline is { } first) p.Inlines.InsertBefore(first, box);
            else p.Inlines.Add(box);
        }
        else if (Marker(p) is OpenCheck or DoneCheck) ReplaceMarker(p, Marker(p));
        return p;
    }

    private TableCell Cell(IEnumerable<NotesLine> lines)
    {
        var cell = new TableCell
        {
            BorderBrush = Palette.Alpha("#969699", 110), BorderThickness = new(.5),
            Padding = new(7, 5, 7, 2)
        };
        foreach (var line in lines) cell.Blocks.Add(ParagraphFor(line));
        return cell;
    }

    private Table TableFor(NotesLine[][][] cells)
    {
        var table = new Table { CellSpacing = 0, Margin = new(0, 5, 0, 9) };
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        foreach (var items in cells)
        {
            var row = new TableRow();
            foreach (var lines in items) row.Cells.Add(Cell(lines));
            group.Rows.Add(row);
        }
        return table;
    }

    internal void LoadBody(NotesBody body)
    {
        var document = new FlowDocument
        {
            PagePadding = new(2), FontFamily = WidgetFonts.Text, FontSize = 17,
            TextAlignment = TextAlignment.Left, ColumnWidth = double.PositiveInfinity
        };
        foreach (var block in body.Blocks)
            document.Blocks.Add(block.Line != null ? ParagraphFor(block.Line) : TableFor(block.Table!));
        // Replacing the document isolates Undo from any previously opened note.
        Document = document;
        CaretPosition = document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        ScrollToHome();
    }

    private static NotesLine ReadLine(Block block)
    {
        if (block is not Paragraph p) throw new InvalidDataException();
        var runs = new List<NotesRun>();
        bool? done = null;
        void Add(Inline inline)
        {
            if (inline is InlineUIContainer { Child: CheckBox check })
            {
                if (runs.Count == 0 && done == null) done = check.IsChecked == true;
                else runs.Add(new(check.IsChecked == true ? DoneCheck : OpenCheck));
                return;
            }
            if (inline is InlineUIContainer { Child: Button { Tag: NotesFile file } })
            {
                runs.Add(new(file.Label, File: file));
                return;
            }
            if (inline is InlineUIContainer { Child: FrameworkElement { Tag: byte[] image } })
            {
                runs.Add(new(NotesPhoto.Label, Photo: image));
                return;
            }
            if (inline is Span span)
            {
                foreach (var child in span.Inlines) Add(child);
                return;
            }
            var text = inline switch
            {
                Run run => run.Text,
                LineBreak => "\n",
                _ => throw new InvalidDataException()
            };
            if (text.Length == 0) return;
            var marks = NotesMarks.None;
            if (inline.FontWeight.ToOpenTypeWeight() >= 600) marks |= NotesMarks.Bold;
            if (inline.FontStyle != FontStyles.Normal) marks |= NotesMarks.Italic;
            if (inline.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true)
                marks |= NotesMarks.Underline;
            if (inline.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true)
                marks |= NotesMarks.Strike;
            if (inline.Background is SolidColorBrush { Color.A: > 0 }) marks |= NotesMarks.Highlight;
            runs.Add(new(text, marks));
        }
        foreach (var inline in p.Inlines) Add(inline);
        int indent = double.IsFinite(p.Margin.Left) ? Math.Clamp((int)Math.Round(p.Margin.Left / 20), 0, 16) : 0;
        return new(runs.ToArray(), p.Tag is NotesStyle role ? role : NotesStyle.Body, indent, done);
    }

    internal NotesBody ReadBody()
    {
        var blocks = new List<NotesBlock>();
        foreach (var block in Document.Blocks)
        {
            if (block is Table table)
                blocks.Add(new(Table: table.RowGroups.SelectMany(g => g.Rows).Select(row =>
                    row.Cells.Select(cell => cell.Blocks.Select(ReadLine).ToArray()).ToArray()).ToArray()));
            else blocks.Add(new(ReadLine(block)));
        }
        return blocks.Count > 0 ? new(blocks.ToArray()) : NotesBody.Plain("");
    }

    private IEnumerable<Paragraph> Paragraphs() => Document.Blocks.SelectMany(b => b is Table table
        ? table.RowGroups.SelectMany(g => g.Rows).SelectMany(row => row.Cells)
            .SelectMany(cell => cell.Blocks).OfType<Paragraph>()
        : b is Paragraph p ? [p] : Enumerable.Empty<Paragraph>());

    // Search saved text, even across a run boundary introduced by formatting. Keep
    // keyboard focus in the search field, and wrap to the first result on Ctrl+G.
    internal bool SelectMatch(string query, bool next = false)
    {
        if (query.Length == 0) return false;
        TextRange? first = null;
        foreach (var line in Paragraphs())
        {
            if (next && first != null && line.ContentEnd.CompareTo(Selection.End) < 0) continue;
            var text = new TextRange(line.ContentStart, line.ContentEnd).Text;
            for (int index = 0; (index = text.IndexOf(query, index, StringComparison.OrdinalIgnoreCase)) >= 0; index += query.Length)
            {
                var match = new TextRange(AfterCharacters(line, index), AfterCharacters(line, index + query.Length));
                if (!match.Text.Equals(query, StringComparison.OrdinalIgnoreCase)) continue;
                first ??= match;
                if (next && match.Start.CompareTo(Selection.End) < 0)
                {
                    if (line.ContentEnd.CompareTo(Selection.End) <= 0) break;
                    var offset = new TextRange(line.ContentStart, Selection.End).Text.Length;
                    index = Math.Max(index, offset - query.Length);
                    continue;
                }
                Selection.Select(match.Start, match.End);
                line.BringIntoView();
                return true;
            }
        }
        if (first == null) return false;
        Selection.Select(first.Start, first.End);
        first.Start.Paragraph?.BringIntoView();
        return true;
    }

    private Paragraph[] SelectedLines()
    {
        if (Selection.IsEmpty && CaretPosition.Paragraph is { } current) return [current];
        return Paragraphs()
            .Where(p => p.ContentStart.CompareTo(Selection.End) <= 0 && p.ContentEnd.CompareTo(Selection.Start) >= 0)
            .ToArray();
    }

    internal void Format(NotesStyle role)
    {
        if (IsReadOnly) return;
        Focus();
        using (DeclareChangeBlock())
        {
            foreach (var paragraph in SelectedLines())
            {
                StyleParagraph(paragraph, role);
                var range = new TextRange(paragraph.ContentStart, paragraph.ContentEnd);
                range.ApplyPropertyValue(TextElement.FontFamilyProperty, paragraph.FontFamily);
                range.ApplyPropertyValue(TextElement.FontSizeProperty, paragraph.FontSize);
                range.ApplyPropertyValue(TextElement.FontWeightProperty, paragraph.FontWeight);
            }
        }
    }

    internal void Mark(NotesMarks mark)
    {
        if (IsReadOnly) return;
        Focus();
        switch (mark)
        {
            case NotesMarks.Bold: EditingCommands.ToggleBold.Execute(null, this); break;
            case NotesMarks.Italic: EditingCommands.ToggleItalic.Execute(null, this); break;
            case NotesMarks.Underline: EditingCommands.ToggleUnderline.Execute(null, this); break;
            case NotesMarks.Highlight:
                var fill = Selection.GetPropertyValue(TextElement.BackgroundProperty);
                Selection.ApplyPropertyValue(TextElement.BackgroundProperty,
                    fill is SolidColorBrush { Color.A: > 0 } ? Brushes.Transparent : Highlight);
                break;
            case NotesMarks.Strike:
                var lines = Selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
                var result = lines?.Clone() ?? new TextDecorationCollection();
                if (result.Any(d => d.Location == TextDecorationLocation.Strikethrough))
                    result = new(result.Where(d => d.Location != TextDecorationLocation.Strikethrough));
                else result.Add(TextDecorations.Strikethrough);
                Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, result);
                break;
        }
    }

    internal void AddPhoto(byte[] bytes)
    {
        if (IsReadOnly) return;
        InsertObject(NotesPhoto.View(bytes, loading: false));
    }

    internal void AddFile(NotesFile file)
    {
        if (IsReadOnly) return;
        if (!file.Valid) throw new InvalidDataException();
        InsertObject(FileButton(file));
    }

    private void InsertObject(FrameworkElement photo)
    {
        Focus();
        using (DeclareChangeBlock())
        {
            if (CaretPosition.Paragraph is not { } p) return;
            var blank = p.Inlines.Count == 0 || p.Inlines.FirstInline is Run { Text.Length: 0 } && p.Inlines.Count == 1;
            var insert = blank ? CaretPosition : CaretPosition.InsertParagraphBreak();
            if (insert.Paragraph is not { } next) return;
            StyleParagraph(next, NotesStyle.Body);
            var image = new InlineUIContainer(photo, insert);
            var after = image.ElementEnd.InsertParagraphBreak();
            if (after.Paragraph is { } following) StyleParagraph(following, NotesStyle.Body);
            CaretPosition = after;
        }
    }

    private static string Marker(Paragraph p)
    {
        if (LeadingCheck(p)?.Child is CheckBox box) return box.IsChecked == true ? DoneCheck : OpenCheck;
        string text = new TextRange(p.ContentStart, p.ContentEnd).Text;
        foreach (var prefix in new[] { OpenCheck, DoneCheck, Bullet })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return prefix;
        int end = text.IndexOf(". ", StringComparison.Ordinal);
        if (end is > 0 and < 6 && text[..end].All(char.IsAsciiDigit)) return text[..(end + 2)];
        return "";
    }

    // TextPointer offsets include span boundaries. A prefix may be split by undo,
    // rich text formatting or an input method, so count only text characters.
    private static TextPointer AfterCharacters(Paragraph p, int length)
    {
        for (TextPointer? pos = p.ContentStart; pos != null && pos.CompareTo(p.ContentEnd) < 0;
             pos = pos.GetNextContextPosition(LogicalDirection.Forward))
        {
            var context = pos.GetPointerContext(LogicalDirection.Forward);
            if (context != TextPointerContext.Text)
            {
                if (context == TextPointerContext.ElementStart && pos.GetAdjacentElement(LogicalDirection.Forward)
                    is InlineUIContainer or LineBreak)
                {
                    if (length == 0) return pos;
                    var inline = (Inline)pos.GetAdjacentElement(LogicalDirection.Forward);
                    length -= new TextRange(inline.ElementStart, inline.ElementEnd).Text.Length;
                    if (length <= 0) return inline.ElementEnd;
                }
                continue;
            }
            var available = pos.GetTextRunLength(LogicalDirection.Forward);
            if (length <= available) return pos.GetPositionAtOffset(length, LogicalDirection.Forward);
            length -= available;
        }
        return p.ContentEnd;
    }

    private void ReplaceMarker(Paragraph p, string prefix)
    {
        var length = Marker(p).Length;
        if (LeadingCheck(p) is { } previous) p.Inlines.Remove(previous);
        else if (length > 0) new TextRange(p.ContentStart, AfterCharacters(p, length)).Text = "";
        if (prefix.Length == 0) return;
        Inline marker = prefix is OpenCheck or DoneCheck ? Check(prefix == DoneCheck) :
            new Run(prefix) { FontWeight = FontWeights.Normal };
        if (p.Inlines.FirstInline is { } first) p.Inlines.InsertBefore(first, marker);
        else p.Inlines.Add(marker);
    }

    internal void Checklist() => Prefix(OpenCheck);
    internal void Bullets() => Prefix(Bullet);
    internal void Numbers() => Prefix("1. ");

    private void Prefix(string prefix)
    {
        if (IsReadOnly) return;
        Focus();
        var lines = SelectedLines();
        var remove = lines.All(p => prefix switch
        {
            OpenCheck => Marker(p) is OpenCheck or DoneCheck,
            Bullet => Marker(p) == Bullet,
            _ => Marker(p).EndsWith(". ", StringComparison.Ordinal)
        });
        using (DeclareChangeBlock())
        {
            int number = 1;
            foreach (var p in lines)
            {
                if (p.Tag is NotesStyle.Title) StyleParagraph(p, NotesStyle.Body);
                ReplaceMarker(p, remove ? "" : prefix == "1. " ? $"{number++}. " : prefix);
            }
            if (lines.Length == 1 && Selection.IsEmpty)
                CaretPosition = lines[0].ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        }
    }

    internal void ToggleCheck(Paragraph? line = null)
    {
        if (IsReadOnly || (line ?? CaretPosition.Paragraph) is not { } p) return;
        if (Marker(p) is not (OpenCheck or DoneCheck)) { Checklist(); return; }
        using (DeclareChangeBlock()) ReplaceMarker(p, Marker(p) == OpenCheck ? DoneCheck : OpenCheck);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (IsReadOnly) return;
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.L)
        {
            e.Handled = true;
            Checklist();
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            e.Handled = true;
            ToggleCheck();
            return;
        }
        if (!Selection.IsEmpty || CaretPosition.Paragraph is not { } p) return;
        var marker = Marker(p);
        if (e.Key == Key.Tab && marker.Length > 0 && p.Parent is not TableCell)
        {
            e.Handled = true;
            int indent = (int)(double.IsFinite(p.Margin.Left) ? p.Margin.Left / 20 : 0);
            StyleParagraph(p, NotesStyle.Body, indent + (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1));
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            e.Handled = ContinueParagraph();
    }

    internal bool ContinueParagraph()
    {
        if (IsReadOnly || !Selection.IsEmpty || CaretPosition.Paragraph is not { } p) return false;
        var marker = Marker(p);
        if (marker.Length == 0 && p.Tag is not (NotesStyle.Title or NotesStyle.Heading or NotesStyle.Subheading)) return false;
        using (DeclareChangeBlock())
        {
            if (marker.Length > 0 && ReadLine(p).Text.TrimEnd() == marker.TrimEnd())
            {
                ReplaceMarker(p, "");
                return true;
            }
            var cursor = CaretPosition.InsertParagraphBreak();
            if (cursor.Paragraph is not { } next) return true;
            var depth = double.IsFinite(p.Margin.Left) ? (int)(p.Margin.Left / 20) : 0;
            StyleParagraph(next, NotesStyle.Body, depth);
            if (marker.Length > 0)
            {
                var prefix = marker switch
                {
                    OpenCheck or DoneCheck => OpenCheck, Bullet => Bullet, _ => $"{int.Parse(marker[..^2]) + 1}. "
                };
                ReplaceMarker(next, prefix);
                cursor = LeadingCheck(next)?.ElementEnd ?? AfterCharacters(next, prefix.Length);
            }
            CaretPosition = cursor;
            Selection.ApplyPropertyValue(TextElement.FontSizeProperty, 17d);
            Selection.ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Normal);
            Selection.ApplyPropertyValue(TextElement.ForegroundProperty, Foreground);
        }
        return true;
    }

    internal bool InTable => CaretPosition.Paragraph?.Parent is TableCell;

    internal void TableAction(string action)
    {
        if (IsReadOnly) return;
        Focus();
        using (DeclareChangeBlock())
        {
            if (CaretPosition.Paragraph is not { } p) return;
            if (p.Parent is not TableCell cell)
            {
                if (p.Parent != Document) return;
                var table = TableFor([[[new([])], [new([])]], [[new([])], [new([])]]]);
                Document.Blocks.InsertAfter(p, table);
                if (table.NextBlock == null) Document.Blocks.Add(new Paragraph { Tag = NotesStyle.Body, Margin = ParagraphMargin });
                CaretPosition = table.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                return;
            }
            if (cell.Parent is not TableRow row || row.Parent is not TableRowGroup group) return;
            var column = row.Cells.IndexOf(cell);
            if (action == "row" && group.Rows.Count < 1000)
            {
                var next = new TableRow();
                foreach (var _ in row.Cells) next.Cells.Add(Cell([new([])]));
                group.Rows.Insert(group.Rows.IndexOf(row) + 1, next);
                CaretPosition = next.Cells[column].ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            }
            else if (action == "column" && row.Cells.Count < 30)
            {
                foreach (var item in group.Rows) item.Cells.Insert(column + 1, Cell([new([])]));
                CaretPosition = row.Cells[column + 1].ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            }
            else if (action == "removeRow" && group.Rows.Count > 1) group.Rows.Remove(row);
            else if (action == "removeColumn" && row.Cells.Count > 1)
                foreach (var item in group.Rows) item.Cells.RemoveAt(column);
            else if (action == "remove" && group.Parent is Table parent) Document.Blocks.Remove(parent);
        }
    }
}
