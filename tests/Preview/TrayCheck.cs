// Loaded by the local ZIP smoke test. Only inspect windows of its newly started demo's UI thread.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CalendarFixture;

public sealed class TrayCheck
{
    private readonly Process host;
    private readonly nint panel;
    private readonly uint thread;
    private Identifier icon;

    public TrayCheck(Process host, nint panel)
    {
        this.host = host;
        this.panel = panel;
        thread = GetWindowThreadProcessId(panel, out uint pid);
        if (host.HasExited || pid != host.Id || thread == 0)
            throw new InvalidOperationException("Unexpected demo window");
        icon = new Identifier { Size = Marshal.SizeOf<Identifier>(), Window = FindTray(), Id = 1 };
    }

    private nint FindTray()
    {
        nint found = 0;
        int count = 0;
        EnumThreadWindows(thread, (window, _) =>
        {
            var caption = new StringBuilder(64);
            GetWindowTextW(window, caption, caption.Capacity);
            if (caption.ToString() == "WindowsCalendar.Tray") { found = window; count++; }
            return true;
        }, 0);
        if (count != 1) throw new InvalidOperationException("Expected exactly one demo tray window");
        return found;
    }

    public void CheckIcon()
    {
        if (host.HasExited || FindTray() != icon.Window ||
            GetWindowThreadProcessId(icon.Window, out uint pid) != thread || pid != host.Id ||
            Shell_NotifyIconGetRect(ref icon, out _) < 0)
            throw new InvalidOperationException("Missing demo notification icon");
    }

    private void Deliver(uint message, nuint wParam, nint lParam)
    {
        CheckIcon();
        // No broadcasts or system-wide input. Abort if the fixture has stopped responding.
        if (message == 0 || SendMessageTimeoutW(icon.Window, message, wParam, lParam, 0x22, 3000, out _) == 0)
            throw new InvalidOperationException("No response from demo tray");
    }

    public void ClickAndCheck(bool visible)
    {
        Deliver(0x8001, 1, 0x202); // Tray.Callback, notification id 1, WM_LBUTTONUP.
        if (GetWindowThreadProcessId(panel, out uint pid) != thread || pid != host.Id ||
            IsWindowVisible(panel) != visible)
            throw new InvalidOperationException("Tray callback did not toggle the demo panel");
        CheckIcon();
    }

    public void CheckTaskbarCallback()
    {
        uint created = RegisterWindowMessageW("TaskbarCreated");
        Deliver(created, 0, 0);
        Deliver(created, 0, 0);
        CheckIcon();
    }

    public void CheckRemoved()
    {
        if (!host.HasExited) throw new InvalidOperationException("Demo still running");
        if (!SpinWait.SpinUntil(() => Shell_NotifyIconGetRect(ref icon, out _) < 0, 3000))
            throw new InvalidOperationException("Demo notification icon remained after exit");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identifier { public int Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool Visitor(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, Visitor visitor, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder caption, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string text);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint window, uint message,
        nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Rect rect);
}
