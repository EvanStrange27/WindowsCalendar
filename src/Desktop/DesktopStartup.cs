using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WindowsCalendar.Desktop;

// A packaged launcher can redirect writes even when both the process path
// and the LocalApplicationData known folder look identical to Explorer's.
internal static class DesktopStartup
{
    internal const string ViaExplorer = "--via-explorer";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    internal static bool IsRedirected(string directory)
    {
        // Reading an existing file can fall through to the ordinary profile.
        // Check a new, empty file before opening any settings, credentials or queues.
        Directory.CreateDirectory(directory);
        string probe = Path.Combine(directory, Path.GetRandomFileName());
        using var file = File.OpenHandle(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            FileOptions.DeleteOnClose);
        var path = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        if (length == 0 || length >= path.Capacity) throw new IOException("Cannot resolve profile directory");
        return IsPackageCopy(probe, path.ToString());
    }

    internal static bool IsPackageCopy(string requested, string resolved)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        var parts = Path.GetRelativePath(local, resolved).Split('\\', 3);
        return parts is [var packages, { Length: > 0 }, var tail] &&
            packages.Equals("Packages", StringComparison.OrdinalIgnoreCase) &&
            tail.Equals(Path.Combine("LocalCache", "Local", Path.GetRelativePath(local, requested)),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ExplorerArguments(string[] args)
    {
        if (args.Contains(ViaExplorer) || args.Contains("--demo")) return null;
        string command = ViaExplorer;
        if (args.Contains("--restart")) command += " --restart";
        if (args.Contains("--settings")) command += " --settings";
        else if (AppLauncher.Parse(args) is { } launcher) command += " " + launcher.Argument;
        return command;
    }

    internal static bool Relaunch(string[] args)
    {
        if (ExplorerArguments(args) is not { } command || Environment.ProcessPath is not { } exe ||
            !Path.GetFileName(exe).Equals("WindowsCalendar.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            // Use the running desktop, not a new Shell.Application's ShellExecute:
            // the latter can still inherit the original package's storage view.
            if (Type.GetTypeFromProgID("Shell.Application") is not { } type) return false;
            dynamic shell = Activator.CreateInstance(type)!;
            object location = 0, root = 0;
            int hwnd = 0;
            const int desktop = 8, needDispatch = 1;
            dynamic window = shell.Windows().FindWindowSW(ref location, ref root, desktop, ref hwnd, needDispatch);
            if (hwnd == 0 || window is null) return false;
            window.Document.Application.ShellExecute(exe, command, Path.GetDirectoryName(exe), "open", 1);
            return true;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or
            Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
    }
}
