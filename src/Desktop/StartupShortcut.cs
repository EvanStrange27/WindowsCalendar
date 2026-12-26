using System.IO;
using System.Runtime.InteropServices;

namespace WindowsCalendar.Desktop;

// The shortcut itself is the setting. Never register the demo, test host or dotnet.exe.
internal sealed class StartupShortcut(string folder, string executable)
{
    internal static StartupShortcut? ForCurrentUser()
    {
        string? path = Environment.ProcessPath;
        return path != null && string.Equals(Path.GetFileName(path), "WindowsCalendar.exe", StringComparison.OrdinalIgnoreCase)
            ? new(Environment.GetFolderPath(Environment.SpecialFolder.Startup), path) : null;
    }

    // Null means the shortcut is unavailable or belongs to another program or copy.
    internal bool? Apply(bool? enable = null)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return null;
        string path = Path.Combine(folder, "WindowsCalendar.lnk");
        try
        {
            bool exists = File.Exists(path);
            if (!exists && enable != true) return false;
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic link = shell.CreateShortcut(path);
                try
                {
                    if (exists)
                    {
                        if (!string.Equals((string)link.TargetPath, executable, StringComparison.OrdinalIgnoreCase) ||
                            !string.IsNullOrEmpty((string)link.Arguments)) return null;
                        if (enable == false) File.Delete(path);
                    }
                    else
                    {
                        link.TargetPath = executable;
                        link.WorkingDirectory = Path.GetDirectoryName(executable);
                        link.IconLocation = executable + ",0";
                        link.Description = "登录 Windows 时启动 WindowsCalendar";
                        link.Save();
                    }
                    return File.Exists(path);
                }
                finally { Marshal.ReleaseComObject((object)link); }
            }
            finally { Marshal.ReleaseComObject((object)shell); }
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
