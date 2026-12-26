using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace WindowsCalendar.Updater;

internal sealed partial class SignedUpdate
{
    internal ActivationSlot Stage(Stream input, DirectoryInfo workspace)
    {
        workspace.Refresh();
        Require(workspace.Exists && !workspace.Attributes.HasFlag(FileAttributes.ReparsePoint));
        var slot = new ActivationSlot(Guid.NewGuid(), Version, Commit);
        string path = slot.Program(workspace);
        Require(!Path.Exists(path));
        var stage = workspace.CreateSubdirectory(Path.GetFileName(path));
        try
        {
            Require(!stage.Attributes.HasFlag(FileAttributes.ReparsePoint));
            VerifyFiles(input, stage);
            foreach (var name in Required.Where(n => n.EndsWith(".exe") || n.EndsWith(".dll")))
            {
                var file = Path.Combine(path, name);
                using var stream = File.OpenRead(file);
                using var pe = new PEReader(stream);
                Require(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64 &&
                    FileVersionInfo.GetVersionInfo(file).ProductVersion == $"{Version}+{Commit}");
            }
            return slot;
        }
        catch (Exception error)
        {
            stage.Refresh();
            if (stage.Exists && stage.FullName == path && !stage.Attributes.HasFlag(FileAttributes.ReparsePoint))
                stage.Delete(true);
            if (error is BadImageFormatException)
                throw new InvalidDataException("Unexpected package binary.");
            throw;
        }
    }

    internal void CheckArchive(Stream input) => VerifyFiles(input, null);

    private void VerifyFiles(Stream input, DirectoryInfo? output)
    {
        Require(input.CanRead && input.CanSeek && input.Length == manifest.Bytes);
        input.Position = 0;
        Require(Convert.ToHexString(SHA256.HashData(input)).Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase));
        input.Position = 0;
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        Require(archive.Entries.Count == manifest.Files.Length);
        var files = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            int kind = (entry.ExternalAttributes >> 16) & 0xF000;
            Require(kind is 0 or 0x8000 && (entry.ExternalAttributes & (int)(FileAttributes.Directory |
                FileAttributes.ReparsePoint)) == 0 && !entry.IsEncrypted);
            Require(files.Remove(entry.FullName, out var file) && entry.Length == file.Bytes);
            using var source = entry.Open();
            using var destination = output == null ? Stream.Null : CreateFile(output, file.Path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = file.Bytes;
            while (remaining > 0)
            {
                int n = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                Require(n > 0);
                hash.AppendData(buffer, 0, n);
                destination.Write(buffer, 0, n);
                remaining -= n;
            }
            Require(source.ReadByte() < 0 &&
                Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase));
        }
        Require(files.Count == 0);
    }

    private static Stream CreateFile(DirectoryInfo root, string name)
    {
        var path = Path.GetFullPath(Path.Combine(root.FullName, name));
        Require(path.StartsWith(root.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        var parent = root;
        foreach (string part in name.Split('/')[..^1])
        {
            parent = parent.CreateSubdirectory(part);
            Require(!parent.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
}
