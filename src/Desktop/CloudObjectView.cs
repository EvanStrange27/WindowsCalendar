using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// A table owns an array of text editors, never a tab-separated surrogate.
// Replace the changed row on input so a queued snapshot cannot be mutated.
internal sealed class CloudObjectView : Border
{
    internal CloudPiece Item { get; private set; }
    internal CloudRun StyleRun { get; private set; }
    private readonly CloudEditor editor;
    private readonly DockPanel layout = new();
    private readonly Button more;
    private Grid? table;
    private ScrollViewer? scroll;
    private bool readOnly;
    private double available = 360;

    internal CloudObjectView(CloudEditor editor, CloudPiece item, CloudRun run)
    {
        this.editor = editor;
        Item = item;
        StyleRun = run;
        Child = layout;
        Margin = new(0, 5, 2, 6);
        more = new Button
        {
            Content = "•••", FontSize = 13, Width = 29, Height = 28, Margin = new(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top, ToolTip = item.Kind == "table" ? "表格选项" : "附件选项",
            Visibility = Visibility.Hidden
        };
        more.SetResourceReference(StyleProperty, "Tool");
        AutomationProperties.SetName(more, (string)more.ToolTip);
        more.Click += (_, _) => Menu();
        DockPanel.SetDock(more, Dock.Right);
        layout.Children.Add(more);
        MouseEnter += (_, _) => more.Visibility = Visibility.Visible;
        MouseLeave += (_, _) => { if (!IsKeyboardFocusWithin) more.Visibility = Visibility.Hidden; };
        IsKeyboardFocusWithinChanged += (_, _) =>
            more.Visibility = IsKeyboardFocusWithin || IsMouseOver ? Visibility.Visible : Visibility.Hidden;
        if (item.Cells != null)
        {
            scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            layout.Children.Add(scroll);
            AutomationProperties.SetName(this, "表格");
            DrawTable();
        }
        else DrawAttachment();
        ReadOnly(editor.IsReadOnly);
    }

    internal void Fit(double width)
    {
        available = Math.Clamp(width, 150, 1600);
        if (table != null && scroll != null)
        {
            scroll.Width = Math.Max(110, available - 36);
            table.Width = Math.Max(scroll.Width, table.ColumnDefinitions.Count * 91);
        }
        else MaxWidth = Math.Min(available, 660);
    }

    internal void ReadOnly(bool value)
    {
        readOnly = value;
        if (table != null)
            foreach (var cell in table.Children.OfType<TextBox>()) cell.IsReadOnly = value;
    }

    internal void Rebase(CloudPiece confirmed)
    {
        Item = confirmed;
        StyleRun = StyleRun with { Piece = confirmed.Key };
    }

    private void Menu()
    {
        var menu = new AppMenu { PlacementTarget = more };
        if (Item.Cells is { } cells && !readOnly)
        {
            menu.Add("在下方添加行", "\uE710", () => Resize(1, 0), cells.Length < 32);
            menu.Add("在右侧添加列", "\uE710", () => Resize(0, 1), cells[0].Length < 32);
            menu.Add("删除末行", "\uE738", () => Resize(-1, 0), cells.Length > 1);
            menu.Add("删除末列", "\uE738", () => Resize(0, -1), cells[0].Length > 1);
            menu.Divide();
        }
        if (Item.Kind is "file" or "image")
            menu.Add("另存为…", "\uE74E", () => editor.SaveObject(this));
        if (!readOnly)
            menu.Add(Item.Kind == "table" ? "删除表格" : "移除附件", "\uE74D", () => editor.RemoveObject(this), destructive: true);
        if (menu.Items.Count != 0) menu.IsOpen = true;
    }

    private void DrawAttachment()
    {
        string title = Item.Name ?? "附件";
        var preview = Item.Preview ?? (Item.Kind == "image" ? Item.Data : null);
        var button = new Button
        {
            Padding = new(0), BorderThickness = new(0), HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, ToolTip = Item.Kind is "file" or "image" ? title + " · 另存为…" : title,
            Focusable = true, Cursor = Item.Kind is "file" or "image" ? Cursors.Hand : Cursors.Arrow,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.SetResourceReference(StyleProperty, "CloudAttachment");
        AutomationProperties.SetName(button, title);
        if (preview is { Length: > 0 } && NotesPhoto.Supported(preview))
            button.Content = NotesPhoto.View(preview, loading: true, cloud: true);
        else
        {
            var border = new Border { CornerRadius = new(10), BorderThickness = new(1), Padding = new(13, 10, 16, 10) };
            border.SetResourceReference(BorderBrushProperty, "MacBorder");
            border.SetResourceReference(BackgroundProperty, "NotesToolFill");
            var content = new DockPanel();
            var symbol = AppMenu.Symbol(Item.Kind == "image" ? "\uEB9F" : "\uE8A5", 24);
            symbol.SetResourceReference(TextBlock.ForegroundProperty, "NotesGold");
            symbol.Margin = new(0, 0, 10, 0);
            content.Children.Add(symbol);
            var column = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15,
                MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(TextBlock.ForegroundProperty, "NotesInk");
            column.Children.Add(name);
            long size = Item.Data?.LongLength ?? Item.Size;
            if (size > 0)
            {
                var label = new TextBlock { FontSize = 12, Margin = new(0, 2, 0, 0),
                    Text = size < 1024 ? $"{size} 字节" : size < 1048576 ? $"{size / 1024d:0.#} KB" : $"{size / 1048576d:0.#} MB" };
                label.SetResourceReference(TextBlock.ForegroundProperty, "MacMuted");
                column.Children.Add(label);
            }
            content.Children.Add(column);
            border.Child = content;
            button.Content = border;
        }
        button.Click += (_, _) =>
        {
            if (Item.Kind is "image" or "file") editor.SaveObject(this);
            else Menu();
        };
        layout.Children.Add(button);
    }

    private void DrawTable()
    {
        var cells = Item.Cells!;
        var grid = table = new Grid { SnapsToDevicePixels = true };
        scroll!.Content = grid;
        int columns = cells[0].Length;
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (int i = 0; i < cells.Length; i++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int j = 0; j < columns; j++)
            {
                int row = i, col = j;
                var cell = new TextBox
                {
                    Text = cells[row][col], AcceptsReturn = true, AcceptsTab = false, TextWrapping = TextWrapping.Wrap,
                    IsReadOnly = readOnly, AllowDrop = false, Background = Brushes.Transparent,
                    BorderThickness = new(j == 0 ? 1 : 0, i == 0 ? 1 : 0, 1, 1),
                    MinHeight = 35, Padding = new(8, 5, 8, 5), FontSize = 16, FontWeight = FontWeights.Normal,
                    VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 65536
                };
                cell.SetResourceReference(StyleProperty, "CloudCell");
                cell.SetResourceReference(Control.BorderBrushProperty, "MacBorder");
                cell.SetResourceReference(Control.ForegroundProperty, "NotesInk");
                cell.SetResourceReference(TextBox.CaretBrushProperty, "NotesGold");
                AutomationProperties.SetName(cell, $"第 {row + 1} 行，第 {col + 1} 列");
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, col);
                grid.Children.Add(cell);
                cell.TextChanged += (_, e) =>
                {
                    e.Handled = true;
                    if (grid != table || readOnly) return;
                    var data = Item.Cells!.ToArray();
                    data[row] = data[row].ToArray();
                    data[row][col] = cell.Text.ReplaceLineEndings("\n");
                    Item = Item with { Cells = data };
                    editor.ObjectEdited(this);
                };
                cell.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key != Key.Tab || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
                    int target = row * columns + col + (Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
                    if (target >= grid.Children.Count && !readOnly && cells.Length < 32) Resize(1, 0);
                    else if (target < 0 || target >= grid.Children.Count) { editor.Focus(); return; }
                    else FocusCell(target);
                    e.Handled = true;
                };
            }
        }
        Fit(available);
    }

    internal void Resize(int rows, int columns)
    {
        if (readOnly || Item.Cells is not { } current || !editor.ContainsObject(this)) return;
        int height = current.Length + rows, width = current[0].Length + columns;
        if (height is < 1 or > 32 || width is < 1 or > 32) return;
        string[][] grid = Enumerable.Range(0, height).Select(i =>
            Enumerable.Range(0, width).Select(j => i < current.Length && j < current[i].Length ? current[i][j] : "").ToArray()).ToArray();
        Item = Item with { Cells = grid };
        DrawTable();
        editor.ObjectEdited(this);
        FocusCell(rows > 0 ? (height - 1) * width : columns > 0 ? width - 1 : 0);
    }

    internal void FocusCell(int index = 0)
    {
        if (table?.Children[index] is not TextBox box) return;
        box.Focus();
        box.SelectAll();
    }

    internal IEnumerable<TextBox> Cells => table?.Children.OfType<TextBox>() ?? [];
}
