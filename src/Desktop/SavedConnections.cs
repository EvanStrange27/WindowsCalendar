using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WindowsCalendar.Desktop;

internal sealed record SavedICloud(string Account, string Password, bool Mainland,
    string[] Visible, string? DefaultId, bool Track)
{
    public override string ToString() => nameof(SavedICloud);
}

internal sealed record SavedOutlook(string Identity, bool Track)
{
    public override string ToString() => nameof(SavedOutlook);
}

// Keep secrets out of panel preferences, workspace snapshots and their recovery copies.
// Each provider can be replaced, forgotten or repaired independently.
internal sealed class SavedConnections(string directory)
{
    private readonly string cloud = Path.Combine(directory, "icloud.secrets.dpapi");
    private readonly string outlook = Path.Combine(directory, "outlook.secrets.dpapi");
    private const int MaxBytes = 1024 * 1024;

    internal bool HasICloud => File.Exists(cloud);
    internal bool HasOutlook => File.Exists(outlook);

    internal SavedICloud? LoadICloud() => Load<SavedICloud>(cloud);
    internal SavedOutlook? LoadOutlook() => Load<SavedOutlook>(outlook);
    internal void SaveICloud(SavedICloud value) => Save(cloud, value);
    internal void SaveOutlook(SavedOutlook value) => Save(outlook, value);
    internal void ForgetICloud() => Forget(cloud);
    internal void ForgetOutlook() => Forget(outlook);

    private static byte[] Context(string path) =>
        Encoding.UTF8.GetBytes("WindowsCalendar/connection/v1/" + Path.GetFileName(path));

    private static void Validate(object? value)
    {
        if (value is SavedOutlook o && !string.IsNullOrWhiteSpace(o.Identity)) return;
        if (value is SavedICloud c && !string.IsNullOrWhiteSpace(c.Account) &&
            !string.IsNullOrWhiteSpace(c.Password) && c.Visible != null &&
            !c.Visible.Any(string.IsNullOrWhiteSpace) && c.Visible.Distinct().Count() == c.Visible.Length &&
            (c.DefaultId == null || !string.IsNullOrWhiteSpace(c.DefaultId))) return;
        throw new InvalidDataException("Invalid connection settings");
    }

    private static T? Load<T>(string path) where T : class
    {
        byte[] encrypted;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid connection file");
            encrypted = new byte[file.Length];
            file.ReadExactly(encrypted);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }

        var bytes = ProtectedData.Unprotect(encrypted, Context(path), DataProtectionScope.CurrentUser);
        try
        {
            var value = JsonSerializer.Deserialize<T>(bytes);
            Validate(value);
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void Save<T>(string path, T value)
    {
        Validate(value);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, Context(path), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (encrypted.Length > MaxBytes) throw new InvalidDataException("Connection file too large");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private static void Forget(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
}
