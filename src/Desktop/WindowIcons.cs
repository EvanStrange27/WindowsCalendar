using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Icon = System.Drawing.Icon;

namespace WindowsCalendar.Desktop;

// Windows can query either HICON on a borderless HWND, independently of
// the icon Explorer uses for a pinned shortcut. Keep both alive until teardown.
internal sealed class WindowIcons
{
    private readonly nint handle;
    private Icon? small, large;
    private byte[]? bytes;

    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int msg, nint kind, nint value);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);

    internal static nint Read(nint hwnd, int kind) => SendMessage(hwnd, 0x7F, kind, 0);

    internal WindowIcons(Window window, byte[] source)
    {
        handle = new WindowInteropHelper(window).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(IconMessage);
        Apply(source);
        window.DpiChanged += (_, e) => Apply(bytes, e.NewDpi.DpiScaleX);
        window.Closed += (_, _) =>
        {
            bytes = null;
            small?.Dispose();
            large?.Dispose();
            small = large = null;
        };
    }

    private nint IconMessage(nint hwnd, int message, nint kind, nint dpi, ref bool handled)
    {
        if (message != 0x7F || kind is < 0 or > 2) return 0; // WM_GETICON
        var icon = kind == 1 ? large : small;
        if (icon == null) return 0;
        handled = true;
        return icon.Handle;
    }

    internal void Apply(byte[]? source, double scale = 0)
    {
        if (source == null) return;
        if (scale <= 0) scale = Math.Max(1, GetDpiForWindow(handle) / 96d);
        Icon Load(int dip)
        {
            int size = (int)Math.Round(dip * scale);
            using var stream = new MemoryStream(source, writable: false);
            return new Icon(stream, size, size);
        }
        Icon? next = null;
        try
        {
            next = Load(16);
            var big = Load(32);
            var old = (small, large);
            (small, large, bytes) = (next, big, source);
            next = null;
            SendMessage(handle, 0x80, 0, small.Handle); // WM_SETICON
            SendMessage(handle, 0x80, 1, large.Handle);
            old.small?.Dispose();
            old.large?.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            // WPF still supplies the decoded window icon.
        }
        finally { next?.Dispose(); }
    }

    internal static BitmapFrame Decode(byte[] source)
    {
        using var stream = new MemoryStream(source, writable: false);
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames.MaxBy(f => f.PixelWidth)!;
    }
}
