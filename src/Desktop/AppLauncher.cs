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
        or InvalidCastException or ArgumentException or NotSupportedException or FormatException or InvalidDataException
        or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    internal static void RefreshCalendar(string desktop, string executable, string directory, DateOnly day)
    {
        var entry = For(FullApp.Calendar);
        try
        {
            string icon = CalendarIcon.Save(directory, day);
            SHChangeNotify(0x2000, 5, entry.IconPath(directory), 0); // SHCNE_UPDATEITEM, SHCNF_PATHW
            if (!Directory.Exists(desktop)) return;
            if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return;
            foreach (var path in entry.Paths(desktop))
                if (entry.Owned(type, path, executable)) { Update(path); break; }

            void Update(string path)
            {
                // Do not recreate a shortcut the user removed or reset other options.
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

    private string[] Paths(string desktop) =>
        [Path.Combine(desktop, Name + ".lnk"), Path.Combine(desktop, Name + " (WindowsCalendar).lnk")];

    private bool Owned(Type type, string path, string executable)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).LinkTarget == null &&
                !File.GetAttributes(path).HasFlag(FileAttributes.Hidden) &&
                WindowIdentity.Shortcut(path) == Identity(false) &&
                WithLink(type, path, link => MatchesTarget(link, executable));
        }
        catch (Exception e) when (IconError(e)) { return false; }
    }

    internal static (FullApp App, string Path)[] Existing(string desktop, string executable)
    {
        if (Type.GetTypeFromProgID("WScript.Shell") is not { } type) return [];
        var found = new List<(FullApp, string)>();
        foreach (var entry in All)
            if (entry.Paths(desktop).FirstOrDefault(path => entry.Owned(type, path, executable)) is { } path)
                found.Add((entry.App, path));
        return found.ToArray();
    }

    internal sealed record ShortcutReport(string[] Paths, int Created, string[] Failed, bool Alternate)
    {
        internal string Message
        {
            get
            {
                var status = (Created, Paths.Length) switch
                {
                    (0, 3) => "桌面上已有日历、提醒事项和备忘录，已刷新三个图标。",
                    (3, 3) => "已在桌面创建日历、提醒事项和备忘录。",
                    _ => $"已创建 {Created} 个，已有 {Paths.Length - Created} 个。"
                };
                if (Alternate) status += "同名文件已保留，新入口带有 WindowsCalendar 后缀。";
                if (Failed.Length != 0) status += $"未能创建{string.Join("、", Failed)}。请检查桌面权限或同名文件。";
                return status;
            }
        }
    }

    internal static ShortcutReport Install(string desktop, string executable, string directory, DateOnly? today = null)
    {
        if (!Directory.Exists(desktop) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
            Type.GetTypeFromProgID("WScript.Shell") is not { } type)
            return new([], 0, All.Select(a => a.Name).ToArray(), false);
        var day = today ?? DateOnly.FromDateTime(DateTime.Today);
        RefreshCalendar(desktop, executable, directory, day);
        var ready = new List<string>();
        var failed = new List<string>();
        int created = 0;
        bool alternate = false;
        foreach (var entry in All)
        {
            try
            {
                var choices = entry.Paths(desktop);
                var path = choices.FirstOrDefault(p => entry.Owned(type, p, executable));
                bool exists = path != null;
                if (!exists)
                {
                    path = choices.FirstOrDefault(p => !Path.Exists(p));
                    if (path == null) { failed.Add(entry.Name); continue; }
                    // Stage and verify in this directory. A race must not overwrite any existing file.
                    string temporary = Path.Combine(desktop, $"WindowsCalendar-{Guid.NewGuid():N}.lnk");
                    try
                    {
                        string icon = entry.App == FullApp.Calendar
                            ? Path.Combine(directory, "Icons", "Calendar", CalendarIcon.FileName(day))
                            : entry.EnsureIcon(directory, day);
                        entry.WriteLink(type, temporary, executable, File.Exists(icon) ? icon : executable);
                        WindowIdentity.Shortcut(temporary, entry.Identity(false));
                        if (!entry.Owned(type, temporary, executable)) throw new InvalidDataException();
                        File.Move(temporary, path);
                    }
                    finally { File.Delete(temporary); }
                }
                if (!entry.Owned(type, path!, executable)) throw new InvalidDataException();
                ready.Add(path!);
                alternate |= path == choices[1];
                if (!exists) created++;
                // Notify Explorer about the final name, not the staging file.
                SHChangeNotify(exists ? 0x2000 : 0x0002, 5, path!, 0);
            }
            catch (Exception e) when (IconError(e)) { failed.Add(entry.Name); }
        }
        if (ready.Count > 0) SHChangeNotify(0x1000, 5, desktop, 0); // SHCNE_UPDATEDIR
        return new([.. ready], created, [.. failed], alternate);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false, ExactSpelling = true)]
    private static extern void SHParseDisplayName(string path, nint context, out nint item, uint attributes, nint result);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint item);

    [DllImport("shell32.dll", PreserveSig = false, ExactSpelling = true)]
    private static extern void SHOpenFolderAndSelectItems(nint folder, uint count, [In] nint[] children, uint flags);

    internal static bool Reveal(string[] paths)
    {
        if (paths.Length == 0 || Path.GetDirectoryName(paths[0]) is not { } desktop) return false;
        var items = new nint[paths.Length];
        nint folder = 0;
        try
        {
            SHParseDisplayName(desktop, 0, out folder, 0, 0);
            for (int i = 0; i < paths.Length; i++)
            {
                if (Path.GetDirectoryName(paths[i]) != desktop || !File.Exists(paths[i])) return false;
                SHParseDisplayName(paths[i], 0, out items[i], 0, 0);
            }
            SHOpenFolderAndSelectItems(folder, (uint)items.Length, items.Select(ILFindLastID).ToArray(), 0);
            return true;
        }
        catch (Exception e) when (IconError(e)) { return false; }
        finally
        {
            foreach (var item in items) Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(folder);
        }
    }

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
