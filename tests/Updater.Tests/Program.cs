using WindowsCalendar.Updater;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

if (args is ["--release-proof", var directory, var key, var commit, var release])
{
    const string name = "WindowsCalendar-win-x64.zip";
    using var input = File.OpenRead(Path.Combine(directory, name));
    var asset = new AssetIdentity("v" + release, commit, name, input.Length, null, new Version(0, 1, 0));
    var verified = SignedUpdate.Verify(File.ReadAllBytes(Path.Combine(directory, "update.json")),
        File.ReadAllBytes(Path.Combine(directory, "update.json.sig")), Convert.FromBase64String(key), asset);
    var root = Directory.CreateTempSubdirectory("WindowsCalendar-Release-");
    try
    {
        var slot = verified.Stage(input, root);
        await ActivationChecks.ProveStage(root, slot, Check);
        Console.WriteLine($"Verified signed v{verified.Version} with {verified.FileCount} files, staged and reopened");
    }
    finally { root.Delete(true); }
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
Console.WriteLine($"Passed {checks} offline update checks");
