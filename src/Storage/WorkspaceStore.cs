using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WindowsCalendar.Core;

namespace WindowsCalendar.Storage;

public sealed class WorkspaceStore : IWorkspaceStore
{
    private readonly FileStream gate;
    private readonly SqliteConnection db;
    private readonly string recoveryPath;
    private readonly object sync = new();
    private const int Format = 1;

    static WorkspaceStore()
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        SQLitePCL.raw.FreezeProvider();
    }

    private static SqliteConnection Connection(string path, bool create = true) => new(
        new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 2
        }.ToString());

    public WorkspaceStore(string path)
    {
        path = Path.GetFullPath(path);
        recoveryPath = path + ".lastgood";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        db = Connection(path);
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA synchronous=FULL;";
            setup.ExecuteNonQuery();
            setup.CommandText = "PRAGMA user_version";
            var version = (long)setup.ExecuteScalar()!;
            if (version == 0)
            {
                setup.CommandText = "SELECT count(*) FROM sqlite_master";
                if ((long)setup.ExecuteScalar()! != 0) throw new InvalidDataException("Unknown workspace");
                using var transaction = db.BeginTransaction();
                setup.Transaction = transaction;
                setup.CommandText = $"""
                    CREATE TABLE documents (
                        section INTEGER NOT NULL, id BLOB NOT NULL CHECK(length(id)=16),
                        revision INTEGER NOT NULL CHECK(revision>0), content BLOB NOT NULL,
                        PRIMARY KEY(section,id)
                    ) WITHOUT ROWID;
                    PRAGMA user_version={Format};
                    """;
                setup.ExecuteNonQuery();
                transaction.Commit();
            }
            else if (version != Format) throw new InvalidDataException("Unsupported workspace version");
        }
        catch { Dispose(); throw; }
    }

    private static byte[] Context(Section section, Guid id, long revision) =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"WindowsCalendar/{Format}/{(int)section}/{id:N}/{revision}"));

    private static byte[] Protect(StoreEdit edit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(edit.Value);
        try
        {
            return ProtectedData.Protect(bytes, Context(edit.Section, edit.Id, checked(edit.ExpectedRevision + 1)),
                DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static IReadOnlyList<Stored<T>> Read<T>(SqliteConnection connection, Section section, Guid? key)
        where T : class
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, revision, content FROM documents WHERE section=$section";
        cmd.Parameters.AddWithValue("$section", (int)section);
        if (key is Guid specific)
        {
            cmd.CommandText += " AND id=$id";
            cmd.Parameters.AddWithValue("$id", specific.ToByteArray());
        }
        var rows = new List<Stored<T>>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = new Guid((byte[])reader[0]);
            var revision = reader.GetInt64(1);
            var bytes = ProtectedData.Unprotect((byte[])reader[2], Context(section, id, revision),
                DataProtectionScope.CurrentUser);
            try
            {
                var value = JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Empty record");
                rows.Add(new(id, revision, value));
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return rows;
    }

    public Stored<T>? Get<T>(Section section, Guid id) where T : class
    {
        lock (sync) return Read<T>(db, section, id).SingleOrDefault();
    }

    public IReadOnlyList<Stored<T>> List<T>(Section section) where T : class
    {
        lock (sync) return Read<T>(db, section, null);
    }

    private static void Verify(SqliteConnection copy)
    {
        using var cmd = copy.CreateCommand();
        cmd.CommandText = "PRAGMA trusted_schema=OFF";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "PRAGMA quick_check";
        if (!Equals(cmd.ExecuteScalar(), "ok")) throw new InvalidDataException("Damaged recovery point");
        cmd.CommandText = "PRAGMA user_version";
        if ((long)cmd.ExecuteScalar()! != Format) throw new InvalidDataException("Unknown backup format");
        cmd.CommandText = "SELECT section,id,revision,content FROM documents";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var section = (Section)rows.GetInt32(0);
            if (!Enum.IsDefined(section)) throw new InvalidDataException("Unrecognized section");
            var bytes = ProtectedData.Unprotect((byte[])rows[3],
                Context(section, new Guid((byte[])rows[1]), rows.GetInt64(2)), DataProtectionScope.CurrentUser);
            try { using var json = JsonDocument.Parse(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public void CreateRecoveryPoint()
    {
        var temp = recoveryPath + "." + Guid.NewGuid().ToString("N");
        lock (sync)
        {
            try
            {
                using (var copy = Connection(temp))
                {
                    copy.Open();
                    db.BackupDatabase(copy);
                    Verify(copy);
                }
                File.Move(temp, recoveryPath, true);
            }
            finally { File.Delete(temp); }
        }
    }

    // Never launch older pending operations as a side effect of reading a recovery point.
    public static IReadOnlyList<Stored<T>> RecoverDrafts<T>(string path) where T : class
    {
        using var copy = Connection(Path.GetFullPath(path) + ".lastgood", create: false);
        copy.Open();
        Verify(copy);
        return Read<T>(copy, Section.Draft, null);
    }

    public void Commit(params StoreEdit[] changes)
    {
        if (changes.Length == 0) return;
        if (changes.Any(c => c.Id == Guid.Empty || c.ExpectedRevision < 0 || !Enum.IsDefined(c.Section) ||
                c is { ExpectedRevision: 0, Value: null }) ||
            changes.DistinctBy(c => (c.Section, c.Id)).Count() != changes.Length)
            throw new ArgumentException("Invalid batch", nameof(changes));

        // No serialization, DPAPI, application callback or network access inside the SQL transaction.
        var prepared = changes.Select(c => (Edit: c, Payload: c.Value == null ? null : Protect(c))).ToArray();
        lock (sync)
        {
            using var transaction = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            foreach (var (edit, payload) in prepared)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$section", (int)edit.Section);
                cmd.Parameters.AddWithValue("$id", edit.Id.ToByteArray());
                if (payload != null) cmd.Parameters.AddWithValue("$content", payload);
                if (edit.ExpectedRevision == 0)
                    cmd.CommandText = """
                        INSERT INTO documents (section, id, revision, content)
                        VALUES ($section, $id, 1, $content) ON CONFLICT(section,id) DO NOTHING
                        """;
                else
                {
                    cmd.Parameters.AddWithValue("$revision", edit.ExpectedRevision);
                    const string selector = " WHERE section=$section AND id=$id AND revision=$revision";
                    cmd.CommandText = (payload == null ? "DELETE FROM documents" :
                        "UPDATE documents SET content=$content, revision=revision+1") + selector;
                }
                if (cmd.ExecuteNonQuery() != 1) throw new RevisionConflict();
            }
            transaction.Commit();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            try { db.Dispose(); }
            finally { gate.Dispose(); }
        }
    }
}
