using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WindowsCalendar.Updater;

// The installed directory stays at the same path so startup links and MCP
// registrations survive. Only files in the signed program list are touched.
internal static class ProgramInstall
{
    // Windows can rename a loaded executable when readers share deletion. Opening
    // for exclusive write would reject the normal, long-lived stdio MCP process.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, uint attributes, nint template);

    private static void CheckRename(string path)
    {
        const uint deleteAccess = 0x10000;
        using var handle = CreateFileW(path, deleteAccess, FileShare.Read | FileShare.Delete,
            0, FileMode.Open, 0, 0);
        if (handle.IsInvalid) throw new IOException("Cannot move the previous file.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    private sealed record Replacement(string Target, string? Prior, PackageFile File)
    {
        public bool Installed { get; set; }
    }

    internal static bool Matches(string path, PackageFile expected)
    {
        ActivationSlot.RequireRegular(path, false);
        using var stream = File.OpenRead(path);
        return stream.Length == expected.Bytes &&
            Convert.ToHexString(SHA256.HashData(stream)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string Target(string root, string name)
    {
        ActivationSlot.RequireRegular(root, true);
        var dir = root;
        foreach (string segment in name.Split('/')[..^1])
        {
            dir = Path.Combine(dir, segment);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            ActivationSlot.RequireRegular(dir, true);
        }
        return Path.Combine(root, name);
    }

    internal static void Apply(string installed, string stage, string backup, IReadOnlyList<PackageFile> files,
        Action verifyAndLaunch)
    {
        if (Path.Exists(backup)) throw new IOException("Backup already exists.");
        Directory.CreateDirectory(backup);
        var changed = new Stack<Replacement>();
        try
        {
            // Preflight all changed files before the first replacement.
            var changes = new List<(string Input, string Output, string? Prior, PackageFile File)>();
            foreach (var file in files)
            {
                string input = Target(stage, file.Path), output = Target(installed, file.Path);
                if (!Matches(input, file)) throw new InvalidDataException();
                bool exists = Path.Exists(output);
                if (exists && Matches(output, file)) continue;
                if (exists) CheckRename(output);
                changes.Add((input, output, exists ? Target(backup, file.Path) : null, file));
            }
            foreach (var (input, output, prior, file) in changes)
            {
                string temp = output + "." + Guid.NewGuid().ToString("N") + ".new";
                try
                {
                    File.Copy(input, temp);
                    if (!Matches(temp, file)) throw new InvalidDataException();
                    // Keep the old image intact for existing clients. Record the
                    // rename before installing so a failure in either step is reversible.
                    var change = new Replacement(output, prior, file);
                    if (prior != null) File.Move(output, prior);
                    changed.Push(change);
                    File.Move(temp, output);
                    change.Installed = true;
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            foreach (var file in files)
                if (!Matches(Path.Combine(installed, file.Path), file)) throw new InvalidDataException();
            verifyAndLaunch();
        }
        catch
        {
            List<Exception> errors = [];
            while (changed.TryPop(out var change))
                try
                {
                    if (change.Installed && File.Exists(change.Target))
                    {
                        if (!Matches(change.Target, change.File)) throw new IOException("Installed file changed during rollback.");
                        // A new reader may already have mapped the replacement too.
                        File.Move(change.Target, Path.Combine(backup, Guid.NewGuid().ToString("N") + ".failed"));
                    }
                    if (change.Prior != null) File.Move(change.Prior, change.Target);
                }
                catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0) throw new AggregateException("Rollback incomplete.", errors);
            throw;
        }
    }
}
