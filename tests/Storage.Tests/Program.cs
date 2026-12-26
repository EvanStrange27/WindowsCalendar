using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using WindowsCalendar.Core;
using WindowsCalendar.Storage;

if (args is ["--interrupt-fixture", var keyText] && Guid.TryParseExact(keyText, "N", out var token))
{
    // A dedicated test child only operates on its own new temporary database.
    var childPath = Path.Combine(Path.GetTempPath(), $"WindowsCalendar-Interrupt-{token:N}", "child.sqlite");
    if (!Directory.Exists(Path.GetDirectoryName(childPath)) || File.Exists(childPath)) return 2;
    var child = new ChangeQueue(new WorkspaceStore(childPath));
    child.Submit(new(token, Guid.NewGuid(), 0, new("fixture", "Recovery sample")), DateTimeOffset.UtcNow);
    _ = child.BeginNext("fixture", DateTimeOffset.UtcNow) ?? throw new Exception("Child did not dispatch");
    Environment.Exit(73);
}
if (args.Length != 0) return 2;

int checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    checks++;
}

var folder = Directory.CreateTempSubdirectory("WindowsCalendar-Storage-");
try
{
    string path = Path.Combine(folder.FullName, "store.sqlite");
    var key = Guid.NewGuid();
    string marker = "PrivateFixture-" + Guid.NewGuid().ToString("N");
    using (var db = new WorkspaceStore(path))
    {
        db.Commit(new StoreEdit(Section.Draft, key, 0, marker));
        Check(db.Get<string>(Section.Draft, key) is { Revision: 1 } draft && draft.Value == marker,
            "Read first protected draft");
        try { using var other = new WorkspaceStore(path); throw new Exception("Second writer admitted"); }
        catch (IOException) { checks++; }
    }
    using (var db = new WorkspaceStore(path))
    {
        Check(db.List<string>(Section.Draft).Single().Value == marker, "Restart recovers the draft");
        Check(db.Get<string>(Section.Entry, key) is null, "Keys are scoped to their section");
        var op = Guid.NewGuid();
        try
        {
            db.Commit(new(Section.Operation, op, 0, marker), new(Section.Draft, key, 99, "stale"));
            throw new Exception("Accepted stale revision");
        }
        catch (RevisionConflict) { checks++; }
        Check(db.Get<string>(Section.Operation, op) == null && db.Get<string>(Section.Draft, key)?.Revision == 1,
            "Roll back the entire batch");
        db.Commit(new(Section.Operation, op, 0, marker), new(Section.Draft, key, 1, marker + "-second"));
        Check(db.Get<string>(Section.Operation, op)?.Revision == 1 && db.Get<string>(Section.Draft, key)?.Revision == 2,
            "Commit record and operation together");
        db.CreateRecoveryPoint();
        db.Commit(new StoreEdit(Section.Draft, key, 2, null));
        Check(db.Get<string>(Section.Draft, key) == null, "Delete the exact revision");
    }
    var prior = WorkspaceStore.RecoverDrafts<string>(path).Single();
    Check(prior.Id == key && prior.Value == marker + "-second", "Recover drafts without replaying an old queue");
    using (var tamper = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
    {
        tamper.Open();
        using var broken = tamper.CreateCommand();
        broken.CommandText = "UPDATE documents SET revision=revision+1";
        broken.ExecuteNonQuery();
    }
    using (var db = new WorkspaceStore(path))
    {
        try { db.List<string>(Section.Operation); throw new Exception("Accepted misbound content"); }
        catch (CryptographicException) { checks++; }
        try { db.CreateRecoveryPoint(); throw new Exception("Overwrote backup with corrupt data"); }
        catch (CryptographicException) { checks++; }
    }
    Check(WorkspaceStore.RecoverDrafts<string>(path).Single() == prior, "Keep the prior recovery point");
    checks += QueueChecks.Run(Path.Combine(folder.FullName, "queue.sqlite"), marker);
    checks += WorkspaceChecks.Run(Path.Combine(folder.FullName, "demo.sqlite"), marker);
    checks += SourceChecks.Run(Path.Combine(folder.FullName, "source.sqlite"), marker);
    checks += DeliveryChecks.Run(Path.Combine(folder.FullName, "delivery.sqlite"), marker);
    AutomationChecks.Run(Path.Combine(folder.FullName, "automation.sqlite"), marker, Check);
    foreach (var file in folder.EnumerateFiles())
    {
        var bytes = File.ReadAllBytes(file.FullName).AsSpan();
        Check(bytes.IndexOf(Encoding.UTF8.GetBytes(marker)) < 0 && bytes.IndexOf(Encoding.Unicode.GetBytes(marker)) < 0,
            "Protected on disk");
    }
}
finally { folder.Delete(true); }
checks += QueueChecks.Interrupt();
Console.WriteLine($"Passed {checks} private storage checks");
return 0;
