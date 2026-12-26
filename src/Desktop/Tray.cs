using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace WindowsCalendar.Desktop;

// A hidden, top-level window receives TaskbarCreated even while the panel is hidden.
internal sealed class Tray : Forms.NativeWindow, IDisposable
{
    private const uint Add = 0, Modify = 1, Delete = 2;
    private const int Callback = 0x8001;
    private readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Icon icon;
    private IconData data;
    public bool Ready { get; private set; }
    public event Action? Toggle;
    public event Action? Failed;
    public event Action? Restored;

    public Tray(bool demo)
    {
        CreateHandle(new Forms.CreateParams { Caption = "WindowsCalendar.Tray", ExStyle = 0x80 });
        icon = CreateIcon();
        data = new IconData
        {
            Size = Marshal.SizeOf<IconData>(), Window = Handle, Id = 1, Flags = 7,
            Message = Callback, Icon = icon.Handle, Tip = demo ? "WindowsCalendar · 离线演示" : "WindowsCalendar"
        };
        Ready = Shell_NotifyIcon(Add, ref data);
    }

    private static Icon CreateIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using var brush = new SolidBrush(Color.FromArgb(255, 56, 60));
        using var g = Graphics.FromImage(bitmap);
        g.FillRectangle(brush, 1, 4, 30, 26);
        g.FillRectangle(Brushes.White, 4, 11, 24, 16);
        foreach (var x in new[] { 7, 21 }) g.FillRectangle(brush, x, 1, 4, 9);
        using var pen = new Pen(brush, 3);
        g.DrawLines(pen, new System.Drawing.Point[] { new(9, 18), new(14, 22), new(23, 14) });
        nint handle = bitmap.GetHicon();
        try { using var borrowed = Icon.FromHandle(handle); return (Icon)borrowed.Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void AddItem(string text, Action action, Func<bool>? isChecked = null)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        if (isChecked != null) menu.Opening += (_, _) => item.Checked = isChecked();
        menu.Items.Add(item);
    }

    public void Separator() => menu.Items.Add(new Forms.ToolStripSeparator());

    public void Hint()
    {
        var hint = data;
        hint.Flags = 0x10;
        hint.InfoTitle = "面板已隐藏";
        hint.Info = "单击通知区域的日历图标恢复。右键可重置位置或退出。";
        hint.InfoFlags = 1;
        if (!Shell_NotifyIcon(Modify, ref hint)) { Ready = false; Failed?.Invoke(); }
    }

    protected override void WndProc(ref Forms.Message m)
    {
        if (m.Msg == taskbarCreated && taskbarCreated != 0 && data.Window != 0)
        {
            bool hadIcon = Ready;
            Ready = Shell_NotifyIcon(Modify, ref data) || Shell_NotifyIcon(Add, ref data);
            if (!Ready) Failed?.Invoke();
            else if (!hadIcon) Restored?.Invoke();
        }
        if (m.Msg == Callback && m.WParam == 1)
        {
            if (m.LParam == 0x202) Toggle?.Invoke();
            if (m.LParam == 0x205)
            {
                SetForegroundWindow(Handle);
                menu.Show(Forms.Cursor.Position);
            }
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        Shell_NotifyIcon(Delete, ref data);
        menu.Dispose();
        icon.Dispose();
        DestroyHandle();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public int Size;
        public nint Window;
        public int Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Timeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref IconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
