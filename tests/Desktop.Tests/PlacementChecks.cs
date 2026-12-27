using System.Text.Json;
using System.Windows;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;

internal static class PlacementChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var primary = new ScreenArea("main", new Rect(0, 40, 1920, 1040));
        var left = new ScreenArea("left", new Rect(-2560, -300, 2560, 1400));
        var lower = new ScreenArea("lower", new Rect(40, 1080, 980, 650));
        ScreenArea[] all = [primary, left, lower];
        var compact = new Size(395, 607);
        var wide = new Size(819, 607);
        var start = PanelAnchor.Default(primary);
        var initial = start.Fit(all, compact, 1, 1);
        check(initial == new Rect(1501, 72, 395, 607), "Default edge spacing accounts for a top taskbar");
        check(start.Fit(all, wide, 1, 1).Right == initial.Right, "Wider layout keeps right margin");
        var across = PanelAnchor.Capture(all, new Rect(-70, 180, 395, 607), 1);
        check(across.Display == primary.Name && across.Fit(all, compact, 1, 1).Left == 0,
            "Choose largest overlap, not monitor of the top-left corner");
        var leftRect = new Rect(-641, -220, 593, 911);
        var anchor = PanelAnchor.Capture(all, leftRect, 1.5);
        check(anchor.Display == left.Name && anchor.Right && !anchor.Bottom, "Negative coordinates and edge selection");
        check(anchor.Fit(all, compact, 1, 1.5) == leftRect, "Mixed scale exact round trip");
        var atTwo = anchor.Fit(all, compact, 1, 2);
        check(atTwo.Right == -64 && atTwo.Top == -193, "Relative offsets persist in logical pixels");
        check(anchor.Fit([primary], compact, 1, 1) == initial && anchor.Fit(all, compact, 1, 1.5) == leftRect,
            "Recover on primary after unplug and return when reconnected");
        var bottom = PanelAnchor.Capture(all, new Rect(502, 1112, 395, 607), 1);
        check(bottom.Display == lower.Name && bottom.Bottom && bottom.Fit(all, compact, .6, 1).Bottom == 1719,
            "Bottom corner survives size change");
        var smaller = new ScreenArea("left", new Rect(0, 0, 640, 480));
        check(smaller.Area.Contains(anchor.Fit([smaller], wide, 1.3, 2)), "Small work area fits the full panel");
        check(PanelAnchor.Capture(all, new Rect(9000, -5600, 10, 10), 1) == start,
            "Lost legacy coordinates reset to a reachable corner");
        check((start with { X = double.NaN }).Fit(all, compact, 1, 1) == initial,
            "Invalid margin never hides the panel");
        var state = new PanelState { Anchor = anchor, Locked = true, TaskSize = TaskCardSize.Long };
        check(JsonSerializer.Deserialize<PanelState>(JsonSerializer.Serialize(state)) is { Locked: true, TaskSize: TaskCardSize.Long } restored &&
            restored.Anchor == anchor, "Restart preserves the preferred display and lock independently");
        foreach (var screen in all)
        foreach (var dpi in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        foreach (var size in new[] { compact, wide, new Size(395, 790), new Size(819, 973) })
        {
            var fitted = (anchor with { Display = screen.Name, X = 4000, Y = 5000 }).Fit(all, size, 1.3, dpi);
            check(screen.Area.Contains(fitted) && fitted.Width > 0 && fitted.Height > 0 &&
                Math.Abs(fitted.Width - fitted.Height * size.Width / size.Height) <= 1.25,
                "Keep the full panel in its work area at every scale");
        }
        var panel = new PanelWindow(new CalendarBook(true, new DateOnly(2031, 1, 1)), state, () => { }, false);
        try
        {
            state.Position(panel, true);
            check(state.Anchor != null && state.Anchor != anchor && state.Locked, "Reset chooses main work area");
            var screens = PanelState.Screens();
            check(PanelState.Bounds(panel) is { } bounds && screens[0].Area.Contains(bounds),
                "Own hidden HWND is actually on screen");
            foreach (var (layout, taskSize, size) in new[] { (0, TaskCardSize.Long, new Size(395, 973)),
                (4, TaskCardSize.Long, new Size(819, 973)), (1, TaskCardSize.Large, new Size(395, 790)),
                (2, TaskCardSize.Large, new Size(395, 790)), (3, TaskCardSize.Medium, compact) })
            {
                state.Layout = layout;
                state.TaskSize = taskSize;
                panel.RefreshView();
                check(panel.LogicalSize == size && PanelState.Bounds(panel) is { } actual && screens[0].Area.Contains(actual),
                    "Resizing the task card fits every layout within the display work area");
            }
        }
        finally { panel.Close(); }
    }
}
