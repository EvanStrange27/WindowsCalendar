using WindowsCalendar.Updater;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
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
