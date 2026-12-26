namespace WindowsCalendar.Core;

// Only random local keys and revisions appear in the clear. Never use a provider ID as a key.
public enum Section { Entry = 1, Operation, Draft, Source, Settings, Cursor, Conflict, Request }
public sealed record Stored<T>(Guid Id, long Revision, T Value);
public sealed record StoreEdit(Section Section, Guid Id, long ExpectedRevision, object? Value);
public sealed class RevisionConflict : Exception;

public interface IWorkspaceStore : IDisposable
{
    Stored<T>? Get<T>(Section section, Guid id) where T : class;
    IReadOnlyList<Stored<T>> List<T>(Section section) where T : class;
    // Expected revision zero means create only. A null value removes an existing revision.
    void Commit(params StoreEdit[] changes);
}
