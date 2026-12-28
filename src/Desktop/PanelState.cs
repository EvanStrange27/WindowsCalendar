using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace WindowsCalendar.Desktop;

internal enum TaskCardSize { Medium = 1, Large = 2, Long = 3 }

// Provider content, identifiers and credentials never belong in panel.json.
internal sealed class PanelState
{
    internal static readonly string[] LayoutNames = { "月历、大字日期与双栏摘要", "月历、紧凑摘要与双栏摘要", "日程列表", "双栏时间线", "四栏时间线、月历与日期", "月历、备忘录和双栏摘要" };
    internal CalendarVisibility CalendarDisplay { get; set; } = new();
    public CalendarWindow.Period CalendarPeriod { get; set; } = CalendarWindow.Period.Month;
    public double CalendarSidebarWidth { get; set; } = 290;
    public bool CalendarSidebarHidden { get; set; }
    public bool CalendarMiniHidden { get; set; }
    public double? Left { get; set; }
    public double? Top { get; set; }
    public PanelAnchor? Anchor { get; set; }
    public bool Hidden { get; set; }
    public bool HintShown { get; set; }
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }
    public double Opacity { get; set; } = 1;
    public bool Privacy { get; set; }
    public bool Paused { get; set; }
    public bool Compatibility { get; set; }
    public Widgets.ThemePreference Theme { get; set; }
    public Widgets.FontPreferences? Fonts { get; set; }
    public int Layout { get; set; }
    public TaskCardSize TaskSize { get; set; } = TaskCardSize.Medium;
    public TaskOrder TaskSort { get; set; } = TaskOrder.Due;
    public bool ReverseTaskSort { get; set; }
    public double Scale { get; set; } = 1;
    public string[]? CompletedDemoIds { get; set; }

    internal static string DirectoryFor(bool demo) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsCalendar", demo ? DesktopPipe.DemoScope : "User");
    private static string PathFor(bool demo) => Path.Combine(DirectoryFor(demo), "panel.json");

    public static PanelState Load(CalendarBook book)
    {
        string path = PathFor(book.Demo);
        var state = File.Exists(path)
            ? JsonSerializer.Deserialize<PanelState>(File.ReadAllText(path)) ?? throw new JsonException()
            : new PanelState();
        state.CalendarDisplay = new CalendarVisibility(new SavedConnections(DirectoryFor(book.Demo)));
        state.CalendarSidebarWidth = Math.Clamp(state.CalendarSidebarWidth, 168, 360);
        if (!Enum.IsDefined(state.CalendarPeriod)) state.CalendarPeriod = CalendarWindow.Period.Month;
        state.Opacity = Math.Clamp(state.Opacity, .55, 1);
        state.Scale = Math.Clamp(state.Scale, .6, 1.3);
        if (state.Layout is < 0 or > 5) state.Layout = 0;
        if (!Enum.IsDefined(state.TaskSize)) state.TaskSize = TaskCardSize.Medium;
        if (!Enum.IsDefined(state.TaskSort)) state.TaskSort = TaskOrder.Due;
        if (!Enum.IsDefined(state.Theme)) state.Theme = Widgets.ThemePreference.System;
        if (book.Demo && state.CompletedDemoIds is { } ids)
            foreach (var task in book.Tasks)
                if (task.Completed != ids.Contains(task.Id)) book.Apply(book.PreviewToggle(task.Id)!);
        return state;
    }

    public void Save(PanelWindow panel, CalendarBook book)
    {
        Left = panel.Left;
        Top = panel.Top;
        Hidden = !panel.IsVisible;
        // Legacy completion is imported on first use. New data only goes to the protected store.
        CompletedDemoIds = null;
        string path = PathFor(book.Demo);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    internal static Rect? Bounds(Window panel)
    {
        var handle = new WindowInteropHelper(panel).Handle;
        if (handle == 0 || !GetWindowRect(handle, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            return null;
        return new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    internal static ScreenArea[] Screens() => Forms.Screen.AllScreens.OrderByDescending(s => s.Primary)
        .Select(s => new ScreenArea(s.DeviceName,
            new Rect(s.WorkingArea.Left, s.WorkingArea.Top, s.WorkingArea.Width, s.WorkingArea.Height)))
        .Where(s => s.Area.Width >= 1 && s.Area.Height >= 1).ToArray();

    public void Capture(PanelWindow panel)
    {
        var screens = Screens();
        if (screens.Length != 0 && Bounds(panel) is { } pixels)
            Anchor = PanelAnchor.Capture(screens, pixels, VisualTreeHelper.GetDpi(panel).DpiScaleX);
    }

    public void Position(PanelWindow panel, bool reset = false)
    {
        if (panel.Dragging || panel.WindowState == WindowState.Minimized) return;
        var screens = Screens();
        if (screens.Length == 0) return;
        double dpi = VisualTreeHelper.GetDpi(panel).DpiScaleX;
        if (reset) Anchor = PanelAnchor.Default(screens[0]);
        // Migrate only on first placement. A temporary fallback must never overwrite the saved anchor.
        Anchor ??= Left is { } x && Top is { } y && double.IsFinite(x) && double.IsFinite(y)
            ? PanelAnchor.Capture(screens, new Rect(x * dpi, y * dpi,
                panel.LogicalSize.Width * Scale * dpi, panel.LogicalSize.Height * Scale * dpi), dpi)
            : PanelAnchor.Default(screens[0]);
        var target = Anchor.Fit(screens, panel.LogicalSize, Scale, dpi);
        panel.Width = target.Width / dpi;
        panel.Height = target.Height / dpi;
        if (Bounds(panel) is not { } current || current != target && !DesktopLayer.Place(panel, target))
        {
            panel.Left = target.Left / dpi;
            panel.Top = target.Top / dpi;
        }
        Left = panel.Left;
        Top = panel.Top;
    }
}
