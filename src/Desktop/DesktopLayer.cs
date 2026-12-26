// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Adapted from Yummy-He/WinMacCalendar, Services/Desktop.cs at
// bc25401fa23aa8a744419f796ea5c7514e76cdfd. See third-party/WinMacCalendar.

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WindowsCalendar.Desktop;

internal static class DesktopLayer
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const uint ZPOS_FLAGS = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_NOSENDCHANGING;
    private const uint GW_HWNDPREV = 3;
    private const int SW_SHOWNOACTIVATE = 4;
    private static readonly nint HWND_NOTOPMOST = -2;
    private const int DWMWA_EXCLUDED_FROM_PEEK = 12;
    private const string WidgetProperty = "WindowsCalendar.Desktop.Widget.v1";

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetStyle(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetStyle(nint hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    internal static bool Place(PanelWindow panel, Rect pixels)
    {
        var handle = new WindowInteropHelper(panel).Handle;
        return handle != 0 && SetWindowPos(handle, 0, (int)pixels.Left, (int)pixels.Top,
            (int)pixels.Width, (int)pixels.Height, SWP_NOACTIVATE | SWP_NOZORDER);
    }

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(nint hwnd, string key, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetProp(nint hwnd, string key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RemoveProp(nint hwnd, string key);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsClickThrough(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && (GetStyle(handle, GWL_EXSTYLE) & WS_EX_TRANSPARENT) != 0;
    }

    public static bool SetClickThrough(Window window, bool enabled)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return false;
        int before = GetStyle(handle, GWL_EXSTYLE);
        if (enabled && (before & WS_EX_LAYERED) == 0) return false;
        int after = enabled ? before | WS_EX_TRANSPARENT : before & ~WS_EX_TRANSPARENT;
        if (before == after) return true;
        SetStyle(handle, GWL_EXSTYLE, after);
        const uint flags = ZPOS_FLAGS | SWP_NOZORDER | SWP_FRAMECHANGED;
        if (SetWindowPos(handle, 0, 0, 0, 0, 0, flags) && IsClickThrough(window) == enabled) return true;
        // A failed transition must not leave an unreachable widget.
        SetStyle(handle, GWL_EXSTYLE, before & ~WS_EX_TRANSPARENT);
        SetWindowPos(handle, 0, 0, 0, 0, 0, flags);
        return false;
    }

    public static bool Attach(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == nint.Zero || FindDesktopIconsHostWindow() == 0) return false;

        SetStyle(hwnd, GWL_EXSTYLE, GetStyle(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        int excludeFromPeek = 1;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_EXCLUDED_FROM_PEEK, ref excludeFromPeek, sizeof(int));
        if (!Lower(w) || !SetProp(hwnd, WidgetProperty, 1)) return false;
        w.Closed += (_, _) => RemoveProp(hwnd, WidgetProperty);
        HwndSource.FromHwnd(hwnd)?.AddHook(BlockExternalZOrderHook);
        return true;
    }

    public static void Detach(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        HwndSource.FromHwnd(hwnd)?.RemoveHook(BlockExternalZOrderHook);
        RemoveProp(hwnd, WidgetProperty);
        SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, ZPOS_FLAGS);
    }

    private static nint FindDesktopIconsHostWindow()
    {
        nint shellW = GetShellWindow();
        if (shellW == nint.Zero) return nint.Zero;

        // Windows 11 24H2+ (and fresh Win10) hosts SHELLDLL_DefView directly under Progman.
        if (FindWindowExW(shellW, nint.Zero, "SHELLDLL_DefView", "") != nint.Zero)
            return shellW;

        // Pre-24H2 Windows 10/11 moves SHELLDLL_DefView into a WorkerW owned by explorer.exe.
        _ = GetWindowThreadProcessId(shellW, out uint shellPid);
        nint workerW = nint.Zero;
        while ((workerW = FindWindowExW(nint.Zero, workerW, "WorkerW", "")) != nint.Zero)
        {
            if (!IsWindowVisible(workerW)) continue;
            _ = GetWindowThreadProcessId(workerW, out uint pid);
            if (pid != shellPid) continue;
            if (FindWindowExW(workerW, nint.Zero, "SHELLDLL_DefView", "") != nint.Zero)
                return workerW;
        }
        return nint.Zero;
    }

    // Explorer may put HWND_BOTTOM behind its icon surface. Re-read that surface
    // each time and insert immediately above it, below ordinary windows. A raised
    // shell can change neighbours even when its foreground handle stays the same.
    public static bool Lower(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var desktop = FindDesktopIconsHostWindow();
        if (hwnd == 0 || desktop == 0 || !IsWindowVisible(desktop)) return false;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        var previous = GetWindow(desktop, GW_HWNDPREV);
        // Demo and account previews can run together. Keep a stable order between them.
        for (int i = 0; i < 8 && previous != 0; i++)
        {
            if (previous == hwnd) return true;
            if (GetProp(previous, WidgetProperty) == 0) break;
            previous = GetWindow(previous, GW_HWNDPREV);
        }
        if (previous == 0 || (GetStyle(previous, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
            previous = HWND_NOTOPMOST;
        return SetWindowPos(hwnd, previous, 0, 0, 0, 0, ZPOS_FLAGS);
    }

    private static nint BlockExternalZOrderHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && lParam != nint.Zero)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            pos.flags |= SWP_NOZORDER;
            Marshal.StructureToPtr(pos, lParam, false);
        }
        return nint.Zero;
    }
}
