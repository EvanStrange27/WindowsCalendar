using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal static class MacFrame
{
    private static readonly (string Name, string Light, string Dark)[] PalettePairs =
    [
        ("MacSidebar", "#F0F0F2", "#262628"), ("MacBar", "#FAFAFB", "#29292B"),
        ("MacMain", "#FFFFFF", "#1D1D1F"), ("MacBorder", "#DEDEE0", "#414145"),
        ("MacText", "#212123", "#F2F2F4"), ("MacMuted", "#79797F", "#ABABB0"),
        ("MacSelected", "#DCDCE0", "#49494D"), ("MacHover", "#E7E7EA", "#39393D"),
        ("MacBlue", "#0879FA", "#409CFF"), ("MacSearchFill", "#E4E4E8", "#37373B"),
        ("NotesGold", "#D69F00", "#F9C637"), ("NotesSelected", "#FFE88D", "#715B23")
    ];

    internal static void Theme(Window window, bool dark)
    {
        foreach (var (key, light, night) in PalettePairs)
            window.Resources[key] = Palette.Color(dark ? night : light);
        window.FontFamily = WidgetFonts.Text;
    }

    internal static void Prepare(Window window, double toolbar, bool? dark = null)
    {
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.CanResize;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.SnapsToDevicePixels = true;
        window.UseLayoutRounding = true;
        window.SetResourceReference(Control.BackgroundProperty, "MacMain");
        window.SetResourceReference(Control.ForegroundProperty, "MacText");
        Theme(window, dark ?? Palette.SystemDark);
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = Math.Max(12, toolbar - 5),
            ResizeBorderThickness = new Thickness(5), CornerRadius = new CornerRadius(11),
            GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        var work = SystemParameters.WorkArea;
        window.Width = Math.Clamp(window.Width, window.MinWidth, Math.Max(window.MinWidth, work.Width - 28));
        window.Height = Math.Clamp(window.Height, window.MinHeight, Math.Max(window.MinHeight, work.Height - 28));
        window.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || e.Key != Key.W) return;
            e.Handled = true;
            window.Close();
        };
    }
}

// Native WPF caption commands keep Snap, keyboard resizing and taskbar activation intact.
public sealed class MacLights : Grid
{
    public MacLights()
    {
        WindowChrome.SetIsHitTestVisibleInChrome(this, true);
        var group = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent
        };
        var resources = new ResourceDictionary { Source = new Uri("/WindowsCalendar;component/MacControls.xaml", UriKind.Relative) };
        void Add(string name, string color, string glyph, Action<Window> run)
        {
            var mark = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(glyph), Stroke = Palette.Color("#85222225"), StrokeThickness = 1.25,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Width = 10, Height = 10, Opacity = 0, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var disc = new Border
            {
                Width = 13, Height = 13, Background = Palette.Color(color), BorderBrush = Palette.Color("#15000000"),
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(.7), Child = mark
            };
            var button = new Button
            {
                Content = disc, Style = (Style)resources["MacTool"], Padding = new Thickness(0),
                Width = 20, MinWidth = 0, Height = 24, Cursor = Cursors.Arrow,
                ToolTip = name, Focusable = false
            };
            button.Click += (_, e) =>
            {
                e.Handled = true;
                if (Window.GetWindow(this) is { } window) run(window);
            };
            AutomationProperties.SetName(button, name);
            group.MouseEnter += (_, _) => mark.Opacity = 1;
            group.MouseLeave += (_, _) => mark.Opacity = 0;
            group.Children.Add(button);
        }
        Add("关闭", "#FF5F57", "M2.5,2.5 L7.5,7.5 M2.5,7.5 L7.5,2.5", w => w.Close());
        Add("最小化", "#FEBC2E", "M2,5 L8,5", SystemCommands.MinimizeWindow);
        Add("缩放", "#28C840", "M2,5 L2,2 L5,2 M5,8 L8,8 L8,5",
            w => { if (w.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(w); else SystemCommands.MaximizeWindow(w); });
        Children.Add(group);
    }
}
