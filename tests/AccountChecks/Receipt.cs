using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AccountChecks;

// This is a one-off acceptance receipt, never a store for passwords or event bodies.
internal sealed class Receipt<T> : IDisposable where T : class
{
    private readonly FileStream gate;
    private readonly string path;
    private readonly byte[] purpose;

    internal Receipt(string folder, string provider)
    {
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, provider + ".bin");
        purpose = Encoding.UTF8.GetBytes("WindowsCalendar check / " + provider);
        gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static Receipt<T> Local(string provider) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WindowsCalendar", "AccountChecks"), provider);

    internal T? Read()
    {
        byte[] encrypted;
        try { encrypted = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        var data = ProtectedData.Unprotect(encrypted, purpose, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal void Save(T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            var encoded = ProtectedData.Protect(data, purpose, DataProtectionScope.CurrentUser);
            var pending = path + ".pending";
            using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(encoded);
                stream.Flush(true);
            }
            File.Move(pending, path, true);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public void Dispose() => gate.Dispose();
}
