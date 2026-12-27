using System.IO;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class NotesArchive
{
    // Id is local until a create is acknowledged. Key identifies one immutable
    // submission, including when a later edit is already waiting for that Id.
    internal sealed record Change(string Key, string Id, string Action, CloudNote? Original, string? Folder,
        string Title, string Body, DateTimeOffset Modified, bool Sent = false, CloudPaper? Paper = null, string? Replica = null)
    {
        internal bool Valid => Guid.TryParseExact(Key, "N", out _) && Guid.TryParseExact(Id, "N", out _) &&
            Action is "create" or "update" or "move" or "trash" or "restore" or "createFolder" &&
            (Original == null ? Action is "create" or "createFolder" : Original.Id == Id && !Original.Locked) &&
            (Folder == null || Guid.TryParseExact(Folder, "N", out _)) && Title != null && Body != null &&
            (Replica == null || Guid.TryParseExact(Replica, "N", out _)) &&
            (Paper == null || Text && Paper.Valid(Body, true));

        internal bool Text => Action is "create" or "update";

        internal NotesQuery Query(string handle) => new(Action, handle, Original?.Id, Original?.Version,
            Action is "create" or "restore" or "move" ? Folder : null, Text || Action == "createFolder" ? Title : null,
            Text ? Paper == null ? NotesCloudText.ForWrite(Body) : Body : null,
            Structured: Paper != null || Action is "move" or "trash" or "restore", Paper: Paper?.WithoutPreviews(),
            Replica: Paper != null ? Replica : null);

        internal CloudNote Display(CloudNote? previous)
        {
            var note = previous ?? Original ?? new CloudNote(Id, Folder, Title, "", Modified, false, false,
                Body, null, Editable: true, IsPrivate: true);
            if (!Text) return note with { Folder = Folder, Trash = Action == "trash" };
            string preview = Paper?.Readable() ?? Body;
            var snippet = preview.Length > 300 ? preview[..300] : preview;
            return note with { Modified = Modified, Title = Title, Body = Body, Paper = Paper,
                Snippet = snippet.ReplaceLineEndings(" ") };
        }

        public override string ToString() => Action;
    }

    internal static CloudNote Row(CloudNote note) => note with
    { Body = null, Paper = null, Issue = null, Version = null, SyncedAt = null, Editable = false, Movable = false, InlineEdit = false };

    // Never overwrite a confirmed version with its optimistic projection. This
    // keeps a pull, a delayed acknowledgement and a restart interchangeable.
    internal Snapshot Preview(string owner)
    {
        var current = Load(owner);
        if (current.Outbox.Length == 0) return current;
        var folders = current.Folders.ToList();
        var rows = current.Rows.ToDictionary(n => n.Id);
        var opened = current.Opened.ToDictionary(n => n.Id);
        foreach (var change in current.Outbox)
        {
            if (change.Action == "createFolder")
            {
                folders.Add(new(change.Id, change.Title, null, false, IsPrivate: true));
                continue;
            }
            if (rows.GetValueOrDefault(change.Id)?.Locked == true) continue;
            var view = change.Display(opened.GetValueOrDefault(change.Id));
            // Pin changes do not bump the note version. A delayed edit cannot undo one.
            if (rows.TryGetValue(view.Id, out var row)) view = view with { Pinned = row.Pinned };
            rows[view.Id] = Row(view);
            if (view.Body != null) opened[view.Id] = view;
        }
        return current with { Folders = [.. folders], Rows = [.. rows.Values], Opened = [.. opened.Values] };
    }

    internal Change Enqueue(string owner, string action, CloudNote? original, string? destination,
        string title, string body, string? draft, CloudPaper? paper = null)
    {
        var old = Load(owner);
        string key = Guid.NewGuid().ToString("N");
        var item = new Change(key, original?.Id ?? key, action, original, destination, title, body, DateTimeOffset.Now,
            Paper: paper, Replica: old.Replica);
        var changes = old.Outbox.ToList();
        int previous = changes.FindLastIndex(c => c.Id == item.Id);
        if (previous >= 0 && changes[previous] is { Text: true, Sent: false } edit && item.Text)
        {
            item = edit with { Title = title, Body = body, Paper = paper, Replica = old.Replica, Modified = item.Modified };
            changes[previous] = item;
        }
        else changes.Add(item);
        if (!item.Valid || directory != null && original is { IsPrivate: false }) throw new InvalidDataException();
        Save(old with { Outbox = [.. changes], Drafts = old.Drafts.Where(d => d.Key != draft).ToArray() });
        return item;
    }

    internal void MarkSent(string owner, Change change, bool sent)
    {
        var old = Load(owner);
        Save(old with { Outbox = old.Outbox.Select(c => c.Key == change.Key ? c with { Sent = sent } : c).ToArray() });
    }

    internal void Acknowledge(string owner, Change change, CloudNotesResult result)
    {
        var old = Load(owner);
        var rest = old.Outbox.Where(c => c.Key != change.Key);
        if (change.Action == "createFolder")
        {
            var folder = result.CreatedFolder!;
            Save(old with
            {
                Folders = result.Folders.Where(f => f.IsPrivate || directory == null).ToArray(),
                Rows = result.Rows.Where(r => r.IsPrivate || directory == null).ToArray(),
                Opened = old.Opened.Where(n => result.Rows.Any(r => SameVersion(n, r))).ToArray(),
                Checked = DateTimeOffset.Now,
                Outbox = rest.Select(c => c.Folder == change.Id ? c with { Folder = folder } : c).ToArray()
            });
            return;
        }

        var saved = result.Selected! with
        {
            Pinned = old.Rows.FirstOrDefault(n => n.Id == change.Id)?.Pinned == true,
            Paper = result.Selected!.Paper?.WithCachedPreviews(
                old.Opened.FirstOrDefault(n => n.Id == change.Id)?.Paper ?? change.Original?.Paper),
            SyncedAt = DateTimeOffset.Now
        };
        var retained = old.Opened.Where(n => n.Id != saved.Id).Prepend(saved);
        Save(old with
        {
            Rows = old.Rows.Where(n => n.Id != saved.Id).Prepend(Row(saved)).ToArray(),
            Opened = Retain(retained),
            Outbox = rest.Select(c => c.Id != change.Id ? c : c with
            {
                Id = saved.Id, Original = saved, Paper = c.Paper?.Rebase(change.Paper, saved.Paper)
            }).ToArray()
        });
    }

    // On a real conflict, preserve the most recent input separately. The
    // confirmed item becomes visible again, including after a failed trash.
    internal Draft? Withdraw(string owner, Change change, bool uncertain, bool undo = false)
    {
        var old = Load(owner);
        bool Affected(Change c) => undo ? c.Key == change.Key : c.Id == change.Id ||
            change.Action == "createFolder" && c.Folder == change.Id;
        var copies = old.Outbox.Where(c => Affected(c) && c.Text)
            .GroupBy(c => c.Id).Select(g =>
            {
                var first = g.First();
                var last = g.Last();
                return new Draft(first.Key, first.Original, first.Action == "create" ? first.Folder : null,
                    last.Title, last.Body, uncertain, last.Modified, last.Paper);
            }).ToArray();
        var keep = old.Outbox.Where(c => !Affected(c)).ToList();
        if (undo && change.Action == "trash" && change.Original is { } original)
        {
            // The user may already have chosen Restore in the optimistic trash.
            // Once trash is withdrawn, either no transfer or a normal move remains.
            int next = keep.FindIndex(c => c.Id == change.Id && c.Action == "restore" && !c.Sent &&
                c.Modified >= change.Modified);
            if (next >= 0)
            {
                if (keep[next].Folder == original.Folder) keep.RemoveAt(next);
                else keep[next] = keep[next] with { Action = "move", Original = original };
            }
        }
        Save(old with
        {
            Outbox = [.. keep],
            Drafts = [.. copies, .. old.Drafts]
        });
        return copies.FirstOrDefault();
    }
}
