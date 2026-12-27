using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed class NotesCard : Grid
{
    internal NotesCard(NotesStore store, bool dark, bool privacy, double opacity, Action<string?, bool> open,
        CloudNote[]? archived = null)
    {
        Width = Height = 183;
        var size = new Size(183, 183);
        Clip = CalendarCard.Shell(size, 0);
        var accent = Palette.Color(dark ? "#FFD42A" : "#E7A600");
        var ink = Palette.Color(dark ? "#F5F5F7" : "#151517");
        var secondary = Palette.Color(dark ? "#AEAEB2" : "#828287");
        var divider = Palette.Color(dark ? "#464648" : "#E8E8EB");
        var hover = Palette.Color(dark ? "#38383A" : "#F5F5F7");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        Children.Add(new Path
        {
            Data = CalendarCard.Shell(size, .5),
            Fill = Palette.Alpha(dark ? "#242426" : "#FFFFFF", (byte)Math.Round(Math.Clamp(opacity, .55, 1) * 255)),
            Stroke = Palette.Alpha(dark ? "#FFFFFF" : "#000000", dark ? (byte)28 : (byte)20), StrokeThickness = 1
        });

        static TextBlock Text(string text, Brush color, double size, bool strong = false) => new()
        {
            Text = text, Foreground = color, FontFamily = WidgetFonts.Text, FontSize = size,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
        };
        Button Tap(FrameworkElement content, string name, Action action)
        {
            var button = new Button
            {
                Content = content, Background = Brushes.Transparent, BorderThickness = new(0),
                Padding = new(0), Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, e) => { e.Handled = true; action(); };
            return button;
        }

        var card = new DockPanel { Margin = new(16, 13, 16, 11) };
        Children.Add(card);
        var head = new DockPanel { Height = 28, Margin = new(0, 0, 0, 4) };
        DockPanel.SetDock(head, Dock.Top);
        card.Children.Add(head);
        head.Children.Add(new Path
        {
            Fill = accent, Data = Geometry.Parse("M0,3 Q0,1 2,1 H7 L9,3 H17 Q19,3 19,5 V6 H0 Z M0,7 H19 V14 Q19,16 17,16 H2 Q0,16 0,14 Z"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new(1, 0, 6, 0)
        });
        bool available = store.Available || archived != null;
        if (!privacy && available)
        {
            var pencil = new Path
            {
                Stroke = accent, StrokeThickness = 1.55, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = Geometry.Parse("M9,4 H4 Q1,4 1,7 V16 Q1,19 4,19 H13 Q16,19 16,16 V11 M7,13 L8,10 L17,1 L19,3 L10,12 Z"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var create = Tap(pencil, "新建备忘录", () => open(null, true));
            create.Width = 25;
            create.ToolTip = "新建备忘录";
            DockPanel.SetDock(create, Dock.Right);
            head.Children.Add(create);
            var notes = archived != null
                ? archived.Where(n => !n.Locked && !n.Trash).OrderByDescending(n => n.Pinned).ThenByDescending(n => n.Modified)
                    .Select(n => (n.Id, n.Title, Preview: n.Snippet.ReplaceLineEndings(" "), Modified: n.Modified ?? DateTimeOffset.MinValue, n.Pinned)).ToList()
                : store.Visible().Select(n => (n.Id, n.Title, n.Preview, n.Modified, n.Pinned)).ToList();
            var count = Text(notes.Count.ToString(), secondary, 13);
            count.Margin = new(6, 1, 4, 0);
            head.Children.Add(Text("备忘录", accent, 16, true));
            head.Children.Add(count);
            var menu = new AppMenu();
            menu.Add("新建备忘录", "\uE70F", () => open(null, true));
            menu.Add("打开备忘录", "\uE8A7", () => open(null, false));
            ContextMenu = menu;
            if (notes.Count != 0)
            {
                var rows = new StackPanel();
                card.Children.Add(rows);
                foreach (var note in notes.Take(3))
                {
                    if (rows.Children.Count != 0) rows.Children.Add(new Border { Height = 1, Background = divider });
                    var entry = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(3, 0, 3, 0) };
                    var title = new DockPanel();
                    if (note.Pinned)
                    {
                        var pin = AppMenu.Symbol("\uE840", 11);
                        pin.Foreground = accent;
                        pin.Margin = new(0, 0, 4, 0);
                        title.Children.Add(pin);
                    }
                    title.Children.Add(Text(note.Title, ink, 13.7, true));
                    entry.Children.Add(title);
                    var date = note.Modified.LocalDateTime;
                    var stamp = date.Date == DateTime.Today ? date.ToString("HH:mm") :
                        date.Date == DateTime.Today.AddDays(-1) ? "昨天" : date.ToString("M/d");
                    entry.Children.Add(Text(stamp + "  " + note.Preview, secondary, 11.6));
                    var line = new Border { Child = entry, Background = Brushes.Transparent, Height = 41, CornerRadius = new(7) };
                    var row = Tap(line, note.Title, () => open(note.Id, false));
                    row.MouseEnter += (_, _) => line.Background = hover;
                    row.MouseLeave += (_, _) => line.Background = Brushes.Transparent;
                    row.Margin = new(-3, 0, -3, 0);
                    var actions = new AppMenu();
                    actions.Add("打开备忘录", "\uE8A7", () => open(note.Id, false));
                    actions.Add("新建备忘录", "\uE70F", () => open(null, true));
                    row.ContextMenu = actions;
                    rows.Children.Add(row);
                }
                return;
            }
        }
        else head.Children.Add(Text("备忘录", accent, 16, true));
        var empty = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 0, 12) };
        var glyph = AppMenu.Symbol(privacy ? "\uE72E" : available ? "\uE70B" : "\uE7BA", 29);
        glyph.Foreground = secondary;
        glyph.Opacity = .72;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        empty.Children.Add(glyph);
        var label = Text(privacy ? "隐私模式" : available ? "没有备忘录" : "打开 iCloud 备忘录", secondary, 13);
        label.Margin = new(0, 8, 0, 0);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        empty.Children.Add(label);
        card.Children.Add(empty);
    }
}
