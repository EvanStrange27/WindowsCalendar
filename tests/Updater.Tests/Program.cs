using WindowsCalendar.Updater;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

if (args is ["--release-proof", var directory, var key, var commit, var release, ..] && args.Length is 5 or 6)
{
    const string name = "WindowsCalendar-win-x64.zip";
    using var input = File.OpenRead(Path.Combine(directory, name));
    var asset = new AssetIdentity("v" + release, commit, name, input.Length, null, new Version(0, 1, 0));
    var verified = SignedUpdate.Verify(File.ReadAllBytes(Path.Combine(directory, "update.json")),
        File.ReadAllBytes(Path.Combine(directory, "update.json.sig")), Convert.FromBase64String(key), asset);
    // Optionally keep this exact verified extraction for the publisher's one runtime pass.
    var keep = args.Length == 6;
    var root = keep ? new DirectoryInfo(args[5]) : Directory.CreateTempSubdirectory("WindowsCalendar-Release-");
    if (keep && root.EnumerateFileSystemInfos().Any()) throw new IOException("Expected a fresh staging directory");
    try
    {
        var slot = verified.Stage(input, root);
        await ActivationChecks.ProveStage(root, slot, Check);
        Console.WriteLine(keep ? Path.GetFileName(slot.Program(root)) :
            $"Verified signed v{verified.Version} with {verified.FileCount} files, staged and reopened");
    }
    finally { if (!keep) root.Delete(true); }
    return;
}
if (args is ["--local-proof", var archive, var sha, var revision, var version])
{
    await ArchiveChecks.LocalProof(archive, sha, revision, version, Check);
    Console.WriteLine($"Passed {checks} temporary local ZIP verification checks");
    return;
}
if (args is ["--stop-in-trial", var token] && Guid.TryParseExact(token, "N", out var id))
{
    await ActivationChecks.Interrupt(id);
    throw new Exception("Expected the isolated child to interrupt its own test.");
}
if (args.Length != 0) throw new ArgumentException("Unknown check mode");
ManifestChecks.Run(Check);
ArchiveChecks.Run(Check);
await ActivationChecks.Run(Check);
await InstallChecks.Run(Check);
Console.WriteLine($"Passed {checks} offline update checks");
