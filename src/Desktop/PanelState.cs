using System.IO;
using System.Text.Json;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace WindowsCalendar.Desktop;

// No provider content or identifiers are persisted by the prototype.
internal sealed class PanelState
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Hidden { get; set; }
    public bool HintShown { get; set; }
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }
    public double Opacity { get; set; } = 1;
    public bool Privacy { get; set; }
    public bool Paused { get; set; }
    public bool Compatibility { get; set; }
    public Widgets.ThemePreference Theme { get; set; }
    public int Layout { get; set; }
    public double Scale { get; set; } = 1;
    public string[]? CompletedDemoIds { get; set; }

    internal static string DirectoryFor(bool demo) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsCalendar", demo ? DesktopPipe.DemoScope : "User");
    private static string PathFor(bool demo) => Path.Combine(DirectoryFor(demo), "panel.json");

    public static PanelState Load(CalendarBook book)
    {
        string path = PathFor(book.Demo);
        if (!File.Exists(path)) return new();
        var state = JsonSerializer.Deserialize<PanelState>(File.ReadAllText(path)) ?? throw new JsonException();
        state.Opacity = Math.Clamp(state.Opacity, .55, 1);
        state.Scale = Math.Clamp(state.Scale, .6, 1.3);
        if (state.Layout is < 0 or > 4) state.Layout = 0;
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

    public void Position(PanelWindow panel, bool reset = false)
    {
        var dpi = VisualTreeHelper.GetDpi(panel);
        var x = reset ? null : Left;
        var y = reset ? null : Top;
        var area = x is not null && y is not null
            ? Forms.Screen.FromPoint(new((int)(x * dpi.DpiScaleX), (int)(y * dpi.DpiScaleY))).WorkingArea
            : Forms.Screen.PrimaryScreen!.WorkingArea;
        var l = area.Left / dpi.DpiScaleX;
        var t = area.Top / dpi.DpiScaleY;
        var w = area.Width / dpi.DpiScaleX;
        var h = area.Height / dpi.DpiScaleY;
        var size = panel.LogicalSize;
        var scale = Math.Min(Math.Clamp(Scale, 0.6, 1.3), Math.Min(w / size.Width, h / size.Height));
        panel.Width = size.Width * scale;
        panel.Height = size.Height * scale;
        panel.Left = Math.Clamp(x ?? l + w - panel.Width - 24, l, Math.Max(l, l + w - panel.Width));
        panel.Top = Math.Clamp(y ?? t + 32, t, Math.Max(t, t + h - panel.Height));
        Left = panel.Left;
        Top = panel.Top;
    }
}
