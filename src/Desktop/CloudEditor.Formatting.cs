using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public sealed partial class CloudEditor
{
    private static CloudLine FormatOf(Paragraph p) => p.Tag as CloudLine ?? new([]);

    private void StyleLine(Paragraph p, CloudLine line, int number = 0)
    {
        if (p.Inlines.FirstInline is InlineUIContainer { Child: CheckBox or TextBlock } previous)
            p.Inlines.Remove(previous);
        p.Tag = line with { Runs = [] };
        p.FontSize = line.Kind switch { 0 => 26, 1 => 21, 2 => 18, 4 => 16, _ => 17 };
        p.FontWeight = line.Kind <= 2 ? FontWeights.Bold : FontWeights.Normal;
        p.FontFamily = line.Kind == 4 ? new("Cascadia Mono, Consolas, Microsoft YaHei UI") : WidgetFonts.Text;
        p.TextAlignment = line.Align switch
        {
            1 => TextAlignment.Center, 2 => TextAlignment.Right, 3 => TextAlignment.Justify, _ => TextAlignment.Left
        };
        p.Margin = new(20 * Math.Min(12, Math.Max(0, line.Indent)), 0, 0, line.Kind <= 2 ? 6 : 2);
        p.LineHeight = line.Kind <= 2 ? p.FontSize + 10 : 25;
        p.LineStackingStrategy = LineStackingStrategy.MaxHeight;
        p.BorderBrush = Palette.Color("#D9A72C");
        p.BorderThickness = line.Quote ? new(3, 0, 0, 0) : new(0);
        p.Padding = line.Quote ? new(10, 0, 0, 0) : new(0);
        if (line.Kind < 100) return;

        FrameworkElement prefix;
        if (line.Kind == 103)
        {
            var check = new CheckBox { IsChecked = line.Done, Cursor = Cursors.Hand };
            check.SetResourceReference(StyleProperty, "CloudCheckStyle");
            AutomationProperties.SetName(check, "核对清单项");
            void Toggled(object sender, RoutedEventArgs e)
            {
                var format = FormatOf(p);
                if (check.IsChecked == format.Done) return;
                if (IsReadOnly || p.Parent != Document) { check.IsChecked = format.Done; return; }
                p.Tag = format with { Done = check.IsChecked == true };
                Changed();
            }
            check.Checked += Toggled;
            check.Unchecked += Toggled;
            prefix = check;
        }
        else
        {
            var label = new TextBlock
            {
                FontSize = 17, Text = line.Kind switch { 100 => "•", 101 => "–", _ => $"{Math.Max(1, number)}." },
                MinWidth = 19, TextAlignment = TextAlignment.Center, Margin = new(0, 0, 6, 0)
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "NotesInk");
            prefix = label;
        }
        var container = new InlineUIContainer(prefix) { BaselineAlignment = BaselineAlignment.Center };
        if (p.Inlines.FirstInline is { } first) p.Inlines.InsertBefore(first, container);
        else p.Inlines.Add(container);
    }

    private void Renumber()
    {
        int current = 0;
        foreach (var p in Paragraphs())
        {
            var style = FormatOf(p);
            if (style.Kind != 102) { current = 0; continue; }
            current = style.Start > 0 ? style.Start : current + 1;
            if (p.Inlines.FirstInline is InlineUIContainer { Child: TextBlock count }) count.Text = $"{current}.";
        }
    }

    internal void ParagraphFormat(int kind, bool toggle = false)
    {
        if (IsReadOnly) return;
        Focus();
        int start = SelectionStart, length = SelectionLength;
        var selected = Paragraphs().Where(p => p.ContentEnd.CompareTo(Selection.Start) >= 0 &&
            p.ContentStart.CompareTo(Selection.End) <= 0).ToArray();
        if (selected.Length == 0 && CaretPosition.Paragraph is { } current) selected = [current];
        bool remove = toggle && selected.All(p => FormatOf(p).Kind == kind);
        using (DeclareChangeBlock())
        {
            foreach (var p in selected)
            {
                var old = FormatOf(p);
                int next = remove ? 3 : kind;
                StyleLine(p, old with { Kind = next, Done = next == 103 && old.Done, Start = 0 });
                if (p.Inlines.LastInline is not Run) p.Inlines.Add(new Run());
            }
            Renumber();
            Select(start, length);
        }
        Changed();
    }

    internal void Format(int mark)
    {
        if (IsReadOnly) return;
        Focus();
        if (mark == 1) EditingCommands.ToggleBold.Execute(null, this);
        if (mark == 2) EditingCommands.ToggleItalic.Execute(null, this);
        if (mark == 4) EditingCommands.ToggleUnderline.Execute(null, this);
        if (mark == 8)
        {
            var applied = Selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
            var result = new TextDecorationCollection(applied ?? []);
            if (result.Any(d => d.Location == TextDecorationLocation.Strikethrough))
                result = new(result.Where(d => d.Location != TextDecorationLocation.Strikethrough));
            else result.Add(TextDecorations.Strikethrough);
            Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, result);
        }
        Changed();
    }

    internal void InsertLink(string value)
    {
        if (IsReadOnly) return;
        Focus();
        using (DeclareChangeBlock())
        {
            Selection.Text = "";
            var run = Render(new(value, Link: value));
            var position = CaretPosition;
            var p = position.Paragraph;
            if (p == null) return;
            var siblings = p.Inlines;
            if (position.Parent is Run current)
            {
                if (current.Parent is Span span) siblings = span.Inlines;
                var tail = new TextRange(position, current.ContentEnd);
                var right = tail.Text;
                tail.Text = "";
                if (right.Length != 0)
                    siblings.InsertAfter(current, Render(ReadRun(current, right, p)));
                siblings.InsertAfter(current, run);
            }
            else p.Inlines.Add(run);
            var spacer = new Run();
            siblings.InsertAfter(run, spacer);
            CaretPosition = spacer.ContentStart;
        }
    }

    private void Commands(object sender, ExecutedRoutedEventArgs e)
    {
        if (!IsKeyboardFocused && e.OriginalSource != this) return;
        if (e.Command == EditingCommands.ToggleBullets || e.Command == EditingCommands.ToggleNumbering)
        {
            e.Handled = true;
            ParagraphFormat(e.Command == EditingCommands.ToggleBullets ? 100 : 102, true);
        }
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (IsReadOnly || !IsKeyboardFocused || e.Handled || CaretPosition.Paragraph is not { } p) return;
        if (e.Key == Key.L && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            e.Handled = true;
            ParagraphFormat(103, true);
            return;
        }
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        var format = FormatOf(p);
        bool list = format.Kind >= 100;
        if (e.Key == Key.Back && list && Selection.IsEmpty && Offset(CaretPosition) == Offset(p.ContentStart))
        {
            e.Handled = true;
            ParagraphFormat(3);
            return;
        }
        if (e.Key != Key.Enter || e.ImeProcessedKey != Key.None) return;
        e.Handled = true;
        BreakParagraph();
    }

    internal void BreakParagraph()
    {
        if (IsReadOnly || CaretPosition.Paragraph is not { } p) return;
        var format = FormatOf(p);
        bool list = format.Kind >= 100;
        if (list && Offset(p.ContentStart) == Offset(p.ContentEnd))
        {
            ParagraphFormat(3);
            return;
        }
        using (DeclareChangeBlock())
        {
            if (!Selection.IsEmpty) Selection.Text = "";
            bool before = list && Offset(CaretPosition) == Offset(p.ContentStart);
            var at = CaretPosition.InsertParagraphBreak();
            if (at.Paragraph is not { } next) return;
            if (before && next.PreviousBlock is Paragraph empty) StyleLine(empty, format with { Done = false });
            StyleLine(next, list ? format with { Done = before && format.Done, Start = 0 } : new([]));
            if (next.Inlines.LastInline is not Run) next.Inlines.Add(new Run());
            Renumber();
            CaretPosition = next.Inlines.FirstInline is InlineUIContainer { Child: CheckBox or TextBlock } marker
                ? marker.ElementEnd.GetInsertionPosition(LogicalDirection.Forward) : at;
        }
    }
}
