using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Interop;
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
        ("MacSidebar", "#F2F3F6", "#262628"), ("MacBar", "#FAFAFC", "#29292B"),
        ("MacMain", "#FFFFFF", "#1D1D1F"), ("MacBorder", "#DEDEE0", "#414145"),
        ("MacText", "#1D1D1F", "#F2F2F4"), ("MacMuted", "#666971", "#ABABB0"),
        ("MacSelected", "#DCDCE0", "#49494D"), ("MacHover", "#E7E7EA", "#39393D"),
        ("MacBlue", "#006BE6", "#409CFF"), ("MacSearchFill", "#E4E4E8", "#37373B"),
        ("EditControl", "#F1F1F5", "#39393E"), ("EditPopup", "#FFFFFF", "#303034"),
        ("EditText", "#18181C", "#F2F2F4"), ("EditHover", "#E6EBF5", "#484852"),
        ("EditChoice", "#E1EDFF", "#204671"), ("EditFocus", "#FCE4E7", "#603639"),
        ("EditSecondary", "#696970", "#B7B7BF"), ("EditRule", "#D5D5DB", "#46464F"),
        ("CalendarAction", "#DF333D", "#FF696F"),
        ("NotesSidebar", "#EEEBE5", "#262628"), ("NotesFolderSelection", "#D9D6CF", "#49494D"),
        ("NotesRowSelection", "#FFE696", "#725317"), ("NotesSelectionInk", "#372700", "#FFFFFF"), ("NotesIcon", "#DDAE2E", "#F7C445"),
        ("NotesInk", "#414141", "#F2F2F4"), ("NotesToolFill", "#FAFAFA", "#323235"),
        ("NotesGold", "#AC7400", "#F9C637"), ("NotesSelected", "#FFE88D", "#715B23")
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
            // Keep one DIP of DWM composition so Windows casts the native,
            // activation-aware shadow outside the borderless client area.
            GlassFrameThickness = new Thickness(1), UseAeroCaptionButtons = false
        });
        window.SourceInitialized += ApplyShadow;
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    private static void ApplyShadow(object? sender, EventArgs args)
    {
        var handle = new WindowInteropHelper((Window)sender!).Handle;
        int enabled = 2, noBorder = -2;
        DwmSetWindowAttribute(handle, 2, in enabled, 4); // DWMNCRP_ENABLED
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            DwmSetWindowAttribute(handle, 33, in enabled, 4); // DWMWCP_ROUND
            DwmSetWindowAttribute(handle, 34, in noBorder, 4); // DWMWA_COLOR_NONE
        }
    }

    internal static void EditorTheme(Window window, bool dark)
    {
        window.SourceInitialized += ApplyShadow;
        Theme(window, dark);
        var r = window.Resources;
        r["RemHint"] = r["RemSecondary"] = r["MacMuted"];
        r["RemFieldInk"] = r["MacText"];
        r["RemAccent"] = r["MacBlue"];
        r["RemGroup"] = r[dark ? "MacBar" : "MacMain"];
        r["RemSeparator"] = Palette.Color(dark ? "#414145" : "#E5E6EB");
        r["RemTrack"] = Palette.Color(dark ? "#56565D" : "#C9C9CE");
        r["RemBackdrop"] = r[dark ? "MacMain" : "MacSidebar"];
        r["RemClock"] = r[dark ? "MacSearchFill" : "MacSidebar"];
        r["RemWarning"] = Palette.Color(dark ? "#483924" : "#FFF1D6");
        r["RemWarningText"] = Palette.Color(dark ? "#FFE3AD" : "#704510");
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
