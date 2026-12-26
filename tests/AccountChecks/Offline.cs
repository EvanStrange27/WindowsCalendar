using System.Text;

namespace AccountChecks;

internal static class Offline
{
    private static int passed;
    private static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException(name);
        passed++;
    }

    private static void Refuse(Action action, string label)
    {
        try { action(); }
        catch (GuardFailure) { passed++; return; }
        throw new Exception(label);
    }

    internal static int Run()
    {
        var folder = Directory.CreateTempSubdirectory("WindowsCalendar-Fixture-");
        try
        {
            const string secret = "fictional-persisted-identifier";
            using (var first = new Receipt<string>(folder.FullName, "sample"))
            {
                first.Save(secret);
                try
                {
                    using var contender = new Receipt<string>(folder.FullName, "sample");
                    throw new Exception("Concurrent writers");
                }
                catch (IOException) { passed++; }
            }
            using (var reopened = new Receipt<string>(folder.FullName, "sample"))
                Check(reopened.Read() == secret, "Recover receipt after restart");
            Check(folder.EnumerateFiles().All(f => !Encoding.UTF8.GetString(File.ReadAllBytes(f.FullName))
                .Contains(secret)), "No plaintext receipt");
            CheckTasks(folder.FullName);
        }
        finally { folder.Delete(true); }
        Console.WriteLine($"Passed {passed} offline account checks");
        return 0;
    }

    private static void CheckTasks(string folder)
    {
        var mailbox = new FixtureMailbox();
        using var file = new Receipt<TaskRecord>(folder, "task");
        var check = new TaskCheck(file, mailbox);
        var code = check.Run("prepare").Code;
        Refuse(() => check.Run("create", "invalid"), "Unconfirmed run");
        Check(mailbox.Saves == 0, "Prepare is read-only");
        check.Run("create", code);
        var original = mailbox.Item!.Id;
        Refuse(() => check.Run("create", code), "Duplicate create");
        foreach (var step in new[] { "rename", "complete", "reopen", "inspect" })
            check.Run(step, code);
        Check(mailbox.Item.Id == original && !mailbox.Item.Complete && mailbox.Saves == 4,
            "One creation, rename, completion and reopening of the original");
        mailbox.Target = "replacement";
        Refuse(() => check.Run("inspect", code), "Folder changed");
        using var second = new Receipt<TaskRecord>(folder, "timeout");
        var uncertain = new FixtureMailbox { LoseReply = true };
        var retry = new TaskCheck(second, uncertain);
        var other = retry.Run("prepare").Code;
        try { retry.Run("create", other); throw new Exception("Expected response loss"); }
        catch (TimeoutException) { passed++; }
        Refuse(() => retry.Run("create", other), "Retry after unknown creation");
        Check(uncertain.Saves == 1 && second.Read()!.InFlight == TaskStage.Created, "Persist uncertain write");
        using var third = new Receipt<TaskRecord>(folder, "conflict");
        var remote = new FixtureMailbox();
        var external = new TaskCheck(third, remote);
        var last = external.Run("prepare").Code;
        external.Run("create", last);
        remote.Item = remote.Item! with { Complete = true };
        Refuse(() => external.Run("rename", last), "User change not overwritten");
        Check(remote.Saves == 1 && external.Run("inspect", last) is { Changed: true, Completed: true },
            "Read the change to the same task");
    }
}
