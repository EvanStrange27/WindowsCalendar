namespace WindowsCalendar.Desktop;

// The first work area is the primary display. Work areas and window bounds use virtual-screen pixels.
internal sealed record ScreenArea(string Name, Rect Area);

// Margins are device-independent. Keep the preferred display when temporarily using another one.
internal sealed record PanelAnchor(string Display, bool Right, bool Bottom, double X, double Y)
{
    internal static PanelAnchor Default(ScreenArea primary) => new(primary.Name, true, false, 24, 32);

    internal static PanelAnchor Capture(ScreenArea[] screens, Rect pixels, double dpi)
    {
        var best = screens[0];
        double largest = 0;
        foreach (var screen in screens)
        {
            var overlap = Rect.Intersect(screen.Area, pixels);
            if (overlap.IsEmpty || overlap.Width * overlap.Height <= largest) continue;
            best = screen;
            largest = overlap.Width * overlap.Height;
        }
        if (largest == 0) return Default(screens[0]);
        var work = best.Area;
        double left = pixels.Left - work.Left, right = work.Right - pixels.Right;
        double top = pixels.Top - work.Top, bottom = work.Bottom - pixels.Bottom;
        return new(best.Name, right < left, bottom < top,
            Math.Max(0, Math.Min(left, right)) / dpi, Math.Max(0, Math.Min(top, bottom)) / dpi);
    }

    internal Rect Fit(ScreenArea[] screens, Size logicalSize, double zoom, double dpi)
    {
        var preferred = screens.FirstOrDefault(s => StringComparer.OrdinalIgnoreCase.Equals(s.Name, Display));
        bool valid = preferred != null && double.IsFinite(X) && double.IsFinite(Y) && X >= 0 && Y >= 0;
        var use = valid ? this : Default(screens[0]);
        var area = valid ? preferred!.Area : screens[0].Area;
        double factor = Math.Min(Math.Clamp(zoom, .6, 1.3) * dpi,
            Math.Min(area.Width / logicalSize.Width, area.Height / logicalSize.Height));
        double width = Math.Max(1, Math.Round(logicalSize.Width * factor, MidpointRounding.AwayFromZero));
        double height = Math.Max(1, Math.Round(logicalSize.Height * factor, MidpointRounding.AwayFromZero));
        double x = Math.Round(use.X * dpi), y = Math.Round(use.Y * dpi);
        return new(Math.Clamp(use.Right ? area.Right - width - x : area.Left + x, area.Left, area.Right - width),
            Math.Clamp(use.Bottom ? area.Bottom - height - y : area.Top + y, area.Top, area.Bottom - height),
            width, height);
    }
}
