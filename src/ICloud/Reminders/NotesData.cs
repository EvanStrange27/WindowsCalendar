using System.Text.Json.Serialization;

namespace WindowsCalendar.ICloud.Reminders;

// Opaque identifiers are scoped to the verified account. Handle is an encrypted,
// in-memory lookup table. Neither field is a URL or a CloudKit record name.
public sealed record CloudFolder(string Id, string Name, string? Parent, bool Trash, bool IsDefault = false, bool IsPrivate = false)
{
    public override string ToString() => Name;
}

public sealed record CloudNote(string Id, string? Folder, string Title, string Snippet,
    DateTimeOffset? Modified, bool Locked, bool Trash, string? Body = null, string? Version = null, bool Editable = false,
    string? Revision = null, bool IsPrivate = false)
{
    public override string ToString() => nameof(CloudNote);
}

public sealed record NotesQuery(string Action, string? Handle = null, string? Id = null,
    string? Version = null, string? Folder = null, string? Title = null, string? Body = null)
{
    [JsonIgnore] public bool Mutation => Action is "create" or "update" or "move" or "trash" or "restore";
    public override string ToString() => nameof(NotesQuery);

    internal void Validate()
    {
        bool text = Action is "create" or "update";
        bool target = Action is "create" or "move" or "restore";
        if (!Mutation && Action is not ("browse" or "open") ||
            (Action == "browse" ? Handle != null : Handle is not { Length: > 0 and < 800000 }) ||
            (Action is "browse" or "create" ? Id != null : !Key(Id)) ||
            (Mutation && Action != "create" ? !Key(Version) : Version != null) ||
            (target ? !Key(Folder) : Folder != null) ||
            (text ? string.IsNullOrWhiteSpace(Title) || Title.Length > 512 || Title.Any(char.IsControl) ||
                Body == null || Body.Length > 250000 || Body.IndexOfAny(['\0', '\r']) >= 0 : Title != null || Body != null))
            throw new ReminderException("input");
    }

    internal static bool Key(string? key) => Guid.TryParseExact(key, "N", out _);
}

public sealed class CloudNotesResult
{
    public required string Account { get; init; }
    public required string Handle { get; init; }
    public CloudFolder[] Folders { get; init; } = [];
    public CloudNote[] Rows { get; init; } = [];
    public CloudNote? Selected { get; init; }

    internal void Validate(string account, NotesQuery query)
    {
        static bool Bad(CloudNote row) => row == null || !NotesQuery.Key(row.Id) ||
            row.Folder != null && !NotesQuery.Key(row.Folder) || row.Title is not { Length: <= 16384 } ||
            row.Snippet is not { Length: <= 1200 } ||
            row.Revision != null && !NotesQuery.Key(row.Revision) ||
            row.Locked && (row.Title.Length != 0 || row.Snippet.Length != 0 || row.Body != null || row.Revision != null);
        if (!NotesQuery.Key(Account) || Account != account || Handle is not { Length: > 0 and < 800000 } ||
            Rows == null || Folders == null || Rows.Length > 4000 || Folders.Length > 1000 ||
            Rows.Any(r => Bad(r) || r.Body != null || r.Editable || r.Version != null) ||
            Folders.Any(f => f == null || !NotesQuery.Key(f.Id) || string.IsNullOrWhiteSpace(f.Name) ||
                f.Parent != null && !NotesQuery.Key(f.Parent) || f.Trash && f.IsDefault) ||
            Folders.Count(f => f.IsDefault) > 1 ||
            Folders.DistinctBy(f => f.Id).Count() != Folders.Length ||
            Rows.DistinctBy(r => r.Id).Count() != Rows.Length ||
            (query.Action == "browse" ? Selected != null :
                Rows.Length + Folders.Length != 0 || Selected is not { Locked: false, Body.Length: <= 2000000 } row ||
                Bad(row) || (row.Editable ? !NotesQuery.Key(row.Version) ||
                    row.Revision != null && row.Version != row.Revision : row.Version != null) ||
                query.Id != null && row.Id != query.Id || query.Folder != null && row.Folder != query.Folder ||
                query.Mutation && (row.Trash != (query.Action == "trash") || row.Version != null && row.Version == query.Version ||
                    query.Title != null && (row.Title != query.Title || row.Body !=
                        (query.Body!.EndsWith('\n') ? query.Body[..^1] : query.Body)))))
            throw new ReminderException(query.Mutation ? "uncertain" : "incomplete");
    }
}

public interface INotesClient
{
    Task<CloudNotesResult> RunNotesAsync(string region, string account, string session,
        NotesQuery query, CancellationToken token);
}
