using System.Security.Cryptography;

namespace WindowsCalendar.Updater;

// The installed directory stays at the same path so startup links and MCP
// registrations survive. Only files in the signed program list are touched.
internal static class ProgramInstall
{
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
        var changed = new Stack<(string Target, string? Prior)>();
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
                if (exists)
                {
                    using var exclusive = File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                changes.Add((input, output, exists ? Target(backup, file.Path) : null, file));
            }
            foreach (var (input, output, prior, file) in changes)
            {
                string temp = output + "." + Guid.NewGuid().ToString("N") + ".new";
                try
                {
                    File.Copy(input, temp);
                    if (!Matches(temp, file)) throw new InvalidDataException();
                    if (prior == null) File.Move(temp, output);
                    else File.Replace(temp, output, prior);
                    changed.Push((output, prior));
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
                    if (change.Prior == null) File.Delete(change.Target);
                    else File.Copy(change.Prior, change.Target, overwrite: true);
                }
                catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0) throw new AggregateException("Rollback incomplete.", errors);
            throw;
        }
    }
}
