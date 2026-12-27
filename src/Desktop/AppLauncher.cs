using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace WindowsCalendar.Desktop;

// The three entry points have their own shell identities, but share the desktop writer.
internal sealed record AppLauncher(FullApp App, string Name, string Argument)
{
    internal static readonly AppLauncher[] All =
    [
        new(FullApp.Calendar, "日历", "--calendar"),
        new(FullApp.Reminders, "提醒事项", "--reminders"),
        new(FullApp.Notes, "备忘录", "--notes")
    ];

    internal static AppLauncher For(FullApp app) => All.Single(a => a.App == app);
    internal static AppLauncher? Find(string argument) => Array.Find(All, a => a.Argument == argument);
    internal static AppLauncher? Parse(string[] args) => Array.Find(All, a => args.Contains(a.Argument));
    internal string Identity(bool demo) => $"WindowsCalendar.Desktop.{(demo ? "Demo." : "")}{App}";

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint id);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint id);

    // Explorer grants foreground activation to the short-lived launcher. Pass
    // it to the running desktop instance before forwarding the user's click.
    internal static void ForwardActivation(Microsoft.Win32.SafeHandles.SafePipeHandle pipe)
    {
        if (GetNamedPipeServerProcessId(pipe, out var id) && id != 0) AllowSetForegroundWindow(id);
    }

    private string IconPath(string directory) => App == FullApp.Calendar
        ? Path.Combine(directory, "Icons", "Calendar", "Today.ico")
        : Path.Combine(directory, "Icons", App + ".ico");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int change, uint flags, string path, nint unused);

    private static bool IconError(Exception e) => e is COMException or IOException or UnauthorizedAccessException
        or InvalidCastException or ArgumentException or NotSupportedException or FormatException or InvalidDataException;

    internal static void RefreshCalendar(string desktop, string executable, string directory, DateOnly day)
    {
        var entry = For(FullApp.Calendar);
        try
        {
            string icon = CalendarIcon.Save(directory, day);
            SHChangeNotify(0x2000, 5, entry.IconPath(directory), 0); // SHCNE_UPDATEITEM, SHCNF_PATHW
            if (!Directory.Exists(desktop)) return;
            var path = Path.Combine(desktop, entry.Name + ".lnk");
            if (!File.Exists(path) || new FileInfo(path).LinkTarget != null ||
                WindowIdentity.Shortcut(path) != entry.Identity(false) ||
                Type.GetTypeFromProgID("WScript.Shell") is not { } type) return;
            // Only change a link that still belongs to this installation. Do not
            // recreate a shortcut the user removed or reset their other options.
            if (WithLink(type, path, link =>
            {
                if (!entry.MatchesTarget(link, executable)) return false;
                if (string.Equals(((string)link.IconLocation).Replace(", ", ","), icon + ",0",
                    StringComparison.OrdinalIgnoreCase)) return false;
                link.IconLocation = icon + ",0";
                link.Save();
                return true;
            })) SHChangeNotify(0x2000, 5, path, 0);
        }
        catch (Exception e) when (IconError(e)) { }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, WindowIcons> Icons = new();

    private byte[] LoadIcon(string path, DateOnly day)
    {
        if (App == FullApp.Calendar) return CalendarIcon.Encode(day);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= 2 * 1024 * 1024)
            {
                var bytes = File.ReadAllBytes(path);
                _ = WindowIcons.Decode(bytes);
                return bytes;
            }
        }
        catch (Exception e) when (IconError(e)) { }
        return CalendarIcon.Encode(day, App);
    }

    private string EnsureIcon(string directory, DateOnly day)
    {
        var path = IconPath(directory);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.Write(CalendarIcon.Encode(day, App));
        }
        return path;
    }

    internal static void ChangeDate(Window window, DateOnly day)
    {
        var source = CalendarIcon.Encode(day);
        window.Icon = WindowIcons.Decode(source);
        if (Icons.TryGetValue(window, out var icons)) icons.Apply(source);
    }

    internal void Attach(Window window, bool demo)
    {
        window.ShowInTaskbar = true;
        string directory = PanelState.DirectoryFor(demo);
        var day = DateOnly.FromDateTime(DateTime.Today);
        var path = IconPath(directory);
        try { if (!demo) EnsureIcon(directory, day); }
        catch (Exception e) when (IconError(e)) { }
        var source = LoadIcon(path, day);
        window.Icon = WindowIcons.Decode(source);
        string? resource = File.Exists(path) ? path + ",0" : null;
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            Icons.Add(window, new WindowIcons(window, source));
            string command = $"\"{Environment.ProcessPath}\" {(demo ? "--demo " : "")}{Argument}";
            WindowIdentity.Set(handle, Identity(demo), Name, command, resource);
            HwndSource.FromHwnd(handle)?.AddHook(Cleanup);
        };
    }

    private static nint Cleanup(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0002) WindowIdentity.Set(hwnd, null, null, null, null); // WM_DESTROY, after cancellable Closing
        return 0;
    }

    internal static int Install(string desktop, string executable, string directory, DateOnly? today = null)
    {
        if (!Directory.Exists(desktop) || !Path.IsPathFullyQualified(executable)) return 0;
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return 0;
        var day = today ?? DateOnly.FromDateTime(DateTime.Today);
        RefreshCalendar(desktop, executable, directory, day);
        int ready = 0;
        foreach (var entry in All)
        {
            string path = Path.Combine(desktop, entry.Name + ".lnk");
            try
            {
                if (entry.App != FullApp.Calendar) entry.EnsureIcon(directory, day);
                if (File.Exists(path))
                {
                    if (new FileInfo(path).LinkTarget == null && WindowIdentity.Shortcut(path) == entry.Identity(false) &&
                        entry.Matches(type, path, executable)) ready++;
                    continue;
                }
                // Stage alongside the target. An existing shortcut is never overwritten.
                string temporary = Path.Combine(desktop, $"WindowsCalendar-{Guid.NewGuid():N}.lnk");
                try
                {
                    string icon = entry.App == FullApp.Calendar
                        ? Path.Combine(directory, "Icons", "Calendar", CalendarIcon.FileName(day))
                        : entry.IconPath(directory);
                    entry.WriteLink(type, temporary, executable, File.Exists(icon) ? icon : executable);
                    WindowIdentity.Shortcut(temporary, entry.Identity(false));
                    if (WindowIdentity.Shortcut(temporary) != entry.Identity(false) ||
                        !entry.Matches(type, temporary, executable)) continue;
                    File.Move(temporary, path);
                    ready++;
                }
                finally { File.Delete(temporary); }
            }
            catch (Exception e) when (IconError(e)) { }
        }
        return ready;
    }

    private bool Matches(Type type, string path, string executable) =>
        WithLink(type, path, link => MatchesTarget(link, executable));

    private bool MatchesTarget(dynamic link, string executable) =>
        string.Equals((string)link.TargetPath, executable, StringComparison.OrdinalIgnoreCase) &&
        (string)link.Arguments == Argument;

    private void WriteLink(Type type, string path, string executable, string icon) =>
        WithLink(type, path, link =>
        {
            link.TargetPath = executable;
            link.WorkingDirectory = Path.GetDirectoryName(executable);
            link.IconLocation = icon + ",0";
            link.Description = $"WindowsCalendar · {Name}";
            link.Arguments = Argument;
            link.Save();
            return true;
        });

    private static bool WithLink(Type type, string path, Func<dynamic, bool> action)
    {
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try { return action(link); }
            finally { Marshal.ReleaseComObject((object)link); }
        }
        finally { Marshal.ReleaseComObject((object)shell); }
    }
}
