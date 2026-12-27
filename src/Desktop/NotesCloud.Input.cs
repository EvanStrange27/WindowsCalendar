using System.Windows.Controls;
using System.Windows.Input;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private bool composing;

    private void ConfigureTextInput()
    {
        foreach (var field in new System.Windows.Controls.Primitives.TextBoxBase[] { CloudTitle, CloudBody })
        {
            // Do not transmit an intermediate IME candidate during a long pause.
            field.AddHandler(TextCompositionManager.PreviewTextInputStartEvent,
                new TextCompositionEventHandler((_, _) => { composing = true; editTimer.Stop(); }), true);
            field.AddHandler(TextCompositionManager.PreviewTextInputEvent,
                new TextCompositionEventHandler((_, _) => FinishComposition()), true);
            field.LostKeyboardFocus += (_, _) => FinishComposition();
        }
        CloudTitle.PreviewKeyDown += (_, e) =>
        {
            if (composing || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                if (CloudTitle.IsReadOnly) CloudBody.Focus();
                else SplitHeading("\n");
            }
            else if (e.Key == Key.Down && CloudTitle.CaretIndex == CloudTitle.Text.Length)
            {
                e.Handled = true;
                CloudBody.Focus();
                CloudBody.Select(0, 0);
            }
        };
        CloudBody.PreviewKeyDown += (_, e) =>
        {
            if (e.Handled || !CloudBody.IsKeyboardFocused || composing || Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Up or Key.Back) ||
                CloudBody.SelectionLength != 0 || CloudBody.CaretIndex != 0 || CloudTitle.IsReadOnly) return;
            e.Handled = true;
            CloudTitle.Focus();
            CloudTitle.Select(CloudTitle.Text.Length, 0);
        };
        DataObject.AddPastingHandler(CloudTitle, (_, e) =>
        {
            if (CloudTitle.IsReadOnly || e.DataObject.GetData(DataFormats.UnicodeText) is not string text ||
                !text.Contains('\r') && !text.Contains('\n') &&
                text.Length + CloudTitle.Text.Length - CloudTitle.SelectionLength <= CloudTitle.MaxLength) return;
            e.CancelCommand();
            SplitHeading(text);
        });
    }

    private void FinishComposition()
    {
        composing = false;
        if (!closed && CloudVisible && CloudDirty && !openingDraft) editTimer.Start();
    }

    // Treat the heading and the body as consecutive paragraphs. WPF's default
    // single-line paste would silently discard the rest of the document.
    internal void SplitHeading(string text)
    {
        if (!CloudHasNote || CloudTitle.IsReadOnly || CloudBody.IsReadOnly) return;
        int start = CloudTitle.SelectionStart;
        string suffix = CloudTitle.Text[(start + CloudTitle.SelectionLength)..];
        string clean = text.ReplaceLineEndings("\n");
        int split = clean.IndexOf('\n');
        string first = split < 0 ? clean : clean[..split];
        bool useHeading = start + first.Length <= CloudTitle.MaxLength && !first.Any(char.IsControl);
        string prefix = useHeading ? (split < 0 ? "" : clean[(split + 1)..]) + suffix : clean;
        string insert = prefix.ReplaceLineEndings("\n");
        int caret = insert.Length - (useHeading ? suffix.Length : 0);
        if (insert.Length > 0 && (CloudBody.Text.Length > 0 || !CloudBody.Capture().Plain)) insert += "\n";
        if (CloudBody.Text.Length + insert.Length > CloudBody.MaxLength)
        {
            CloudStatus.Text = "文字过长，未插入。请分段粘贴。";
            return;
        }
        if (useHeading)
        {
            CloudTitle.Select(start, CloudTitle.Text.Length - start);
            CloudTitle.SelectedText = first;
        }
        CloudBody.Focus();
        CloudBody.Select(0, 0);
        CloudBody.PrependText(insert);
        CloudBody.Select(Math.Min(caret, CloudBody.Text.Length), 0);
    }
}
