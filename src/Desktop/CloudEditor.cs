using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// Editable text stays in a FlowDocument. The check controls are paragraph
// decorations, and each inline object occupies exactly one UTF-16 position.
public sealed partial class CloudEditor : RichTextBox
{
    private CloudPaper? cached;
    private bool loading;
    internal event Action? Edited;
    internal event Action<CloudPiece>? SaveRequested;
    internal event Action<string>? Problem;
    internal int MaxLength => 250000;

    public CloudEditor()
    {
        AllowDrop = true;
        PreviewDragEnter += FileDrag;
        PreviewDragOver += FileDrag;
        PreviewDrop += FileDrop;
        IsDocumentEnabled = true;
        AcceptsReturn = AcceptsTab = true;
        IsInactiveSelectionHighlightEnabled = true;
        SetResourceReference(SelectionBrushProperty, "NotesSelected");
        SetResourceReference(CaretBrushProperty, "NotesGold");
        SetResourceReference(ForegroundProperty, "NotesInk");
        SelectionOpacity = .85;
        Background = Brushes.Transparent;
        BorderThickness = Padding = new(0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        AddHandler(DataObject.PastingEvent, new DataObjectPastingEventHandler(Pasting), true);
        CommandManager.AddPreviewExecutedHandler(this, Commands);
        ConfigureLinks();
        PreviewKeyDown += KeyPressed;
        SizeChanged += (_, _) => FitObjects();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsReadOnlyProperty && Document != null)
            foreach (var item in Blocks()) item.ReadOnly(IsReadOnly);
    }

    private void Changed()
    {
        cached = null;
        if (!loading) Edited?.Invoke();
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        cached = null;
        base.OnTextChanged(e);
        if (!loading) Edited?.Invoke();
    }

    [System.Diagnostics.CodeAnalysis.AllowNull]
    internal string Text
    {
        get => Capture().Text;
        set => Load(value ?? "", null);
    }

    internal void Load(string text, CloudPaper? paper)
    {
        loading = true;
        try
        {
            paper ??= CloudPaper.FromText(text);
            var doc = new FlowDocument
            {
                PagePadding = new(1, 1, 8, 20), FontFamily = WidgetFonts.Text, FontSize = 17,
                TextAlignment = TextAlignment.Left, ColumnWidth = double.PositiveInfinity
            };
            int number = 0;
            var pieces = paper.Objects.ToDictionary(o => o.Key);
            foreach (var line in paper.Lines)
            {
                var p = new Paragraph();
                number = line.Kind == 102 ? line.Start > 0 ? line.Start : number + 1 : 0;
                StyleLine(p, line, number);
                foreach (var r in line.Runs)
                {
                    if (r.Piece != null && pieces.TryGetValue(r.Piece, out var piece))
                        p.Inlines.Add(Container(piece, r));
                    else if (r.Text.Length != 0)
                        p.Inlines.Add(Render(r));
                }
                if (p.Inlines.LastInline is not Run) p.Inlines.Add(new Run());
                doc.Blocks.Add(p);
            }
            // A document replacement also clears undo across accounts and selections.
            Document = doc;
            cached = null;
            Select(0, 0);
            ScrollToHome();
        }
        finally { loading = false; }
        Changed();
    }

    internal static Run Render(CloudRun part)
    {
        var run = new Run(part.Text) { Tag = part with { Text = "" } };
        if ((part.Marks & 1) != 0) run.FontWeight = FontWeights.Bold;
        if ((part.Marks & 2) != 0) run.FontStyle = FontStyles.Italic;
        var lines = new TextDecorationCollection();
        if ((part.Marks & 4) != 0 || part.Link != null) lines.Add(TextDecorations.Underline);
        if ((part.Marks & 8) != 0) lines.Add(TextDecorations.Strikethrough);
        if (lines.Count > 0) run.TextDecorations = lines;
        if (part.Link != null)
        {
            run.Foreground = Palette.Color("#C48D0D");
            if (WebAddress(part.Link) != null) run.Cursor = Cursors.Hand;
            run.ToolTip = part.Link + (run.Cursor == Cursors.Hand ? "\n单击打开，右键查看更多操作" : "\n右键可复制链接");
        }
        else if (part.Color is { Length: 7 } color && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit))
            run.Foreground = Palette.Color(color);
        if (part.Highlight is >= 1 and <= 5)
            run.Background = Palette.Alpha(part.Highlight switch
            {
                1 => "#AC79FF", 2 => "#F983C0", 3 => "#FFAB32", 4 => "#65DABB", _ => "#6EABFF"
            }, 86);
        if (part.Shift != 0) run.BaselineAlignment = part.Shift > 0 ? BaselineAlignment.Superscript : BaselineAlignment.Subscript;
        // Remote names are never resolved as font files, pack URIs, or network resources.
        if (part.Font is { Length: > 0 and < 128 } family &&
            family.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_'))
            run.FontFamily = new(family + ", " + WidgetFonts.Text.Source);
        if (part.Points > 0) run.FontSize = Math.Clamp(part.Points, 10, 64);
        return run;
    }

    private static CloudRun ReadRun(Inline inline, string text, Paragraph p)
    {
        var style = inline.Tag as CloudRun ?? new CloudRun("");
        bool heavy = inline.FontWeight.ToOpenTypeWeight() >= 600;
        bool heading = p.Tag is CloudLine { Kind: 0 or 1 or 2 };
        bool bold = heavy && (!heading || (style.Marks & 1) != 0 ||
            inline.ReadLocalValue(TextElement.FontWeightProperty) != DependencyProperty.UnsetValue);
        bool underline = inline.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true &&
            (style.Link == null || (style.Marks & 4) != 0);
        bool strike = inline.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;
        int marks = (bold ? 1 : 0) | (inline.FontStyle == FontStyles.Normal ? 0 : 2) |
            (underline ? 4 : 0) | (strike ? 8 : 0);
        return style with { Text = text, Marks = marks };
    }

    private static IEnumerable<Inline> Elements(InlineCollection elements)
    {
        foreach (var inline in elements)
        {
            if (inline is Span span)
            {
                foreach (var child in Elements(span.Inlines)) yield return child;
            }
            else yield return inline;
        }
    }

    private IEnumerable<Paragraph> Paragraphs() => Document.Blocks.OfType<Paragraph>();

    internal CloudPaper Capture()
    {
        if (cached != null) return cached;
        var lines = new List<CloudLine>();
        var objects = new List<CloudPiece>();
        foreach (var p in Paragraphs())
        {
            var format = p.Tag as CloudLine ?? new CloudLine([]);
            var runs = new List<CloudRun>();
            foreach (var inline in Elements(p.Inlines))
            {
                if (inline is InlineUIContainer { Child: CloudObjectView block })
                {
                    objects.Add(block.Item);
                    runs.Add(block.StyleRun);
                }
                else if (inline is Run { Text.Length: > 0 } run)
                {
                    var part = ReadRun(run, run.Text, p);
                    if (runs.LastOrDefault() is { Piece: null } last && last with { Text = part.Text } == part)
                        runs[^1] = last with { Text = last.Text + part.Text };
                    else runs.Add(part);
                }
                else if (inline is LineBreak)
                {
                    lines.Add(format with { Runs = [.. runs] });
                    runs.Clear();
                }
            }
            lines.Add(format with { Runs = [.. runs] });
        }
        if (lines.Count == 0) lines.Add(new([]));
        return cached = new([.. lines], [.. objects]);
    }

    // Pasting into the title must not borrow the first paragraph's checkbox or link.
    internal void PrependText(string value)
    {
        if (IsReadOnly || value.Length == 0) return;
        if (Document.Blocks.FirstBlock is not Paragraph first || !value.EndsWith('\n') ||
            Text.Length == 0 && Capture().Plain)
        {
            Select(0, 0);
            SelectedText = value;
            return;
        }
        using (DeclareChangeBlock())
        {
            foreach (var text in value[..^1].Split('\n'))
            {
                var line = new Paragraph(new Run(text));
                StyleLine(line, new([]));
                Document.Blocks.InsertBefore(first, line);
            }
        }
    }

    internal bool Matches(CloudNote? note)
    {
        var value = Capture();
        return note?.Paper != null ? value.Same(note.Paper) : value.Plain && value.Text == (note?.Body ?? "");
    }

    // WPF positions also count element boundaries. Expose only visible UTF-16
    // offsets to find, selection restoration, and the split-heading command.
    private IEnumerable<(TextPointer Start, TextPointer End, int Count)> Segments()
    {
        Paragraph? previous = null;
        foreach (var p in Paragraphs())
        {
            if (previous != null) yield return (previous.ContentEnd, p.ContentStart, 1);
            foreach (var inline in Elements(p.Inlines))
            {
                if (inline is Run run) yield return (run.ContentStart, run.ContentEnd, run.Text.Length);
                else if (inline is LineBreak or InlineUIContainer { Child: CloudObjectView })
                    yield return (inline.ElementStart, inline.ElementEnd, 1);
            }
            previous = p;
        }
    }

    private TextPointer At(int index)
    {
        foreach (var (start, end, length) in Segments())
        {
            if (index <= 0) return start;
            if (index < length) return start.GetPositionAtOffset(index) ?? end;
            if (index == length && start.Parent is Run) return end;
            index -= length;
        }
        return Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
    }

    private int Offset(TextPointer point)
    {
        int count = 0;
        foreach (var (start, end, length) in Segments())
        {
            if (point.CompareTo(start) <= 0) break;
            if (point.CompareTo(end) < 0) return count + Math.Min(length, start.GetOffsetToPosition(point));
            count += length;
        }
        return count;
    }

    internal int SelectionStart => Offset(Selection.Start);
    internal int SelectionLength => Offset(Selection.End) - SelectionStart;
    internal int CaretIndex { get => Offset(CaretPosition); set => Select(value, 0); }
    internal string SelectedText
    {
        get => Selection.Text.ReplaceLineEndings("\n");
        set => Selection.Text = value.ReplaceLineEndings("\r\n");
    }

    internal void Select(int index, int length) => Selection.Select(At(index), At(index + length));

    internal void ScrollToCaret() => Selection.Start.Paragraph?.BringIntoView();
}
