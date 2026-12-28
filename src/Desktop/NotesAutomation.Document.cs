using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class NotesAutomation
{
    private static readonly JsonSerializerOptions PaperJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string FileName(CloudPiece item) => item.Name is { } name && EventFile.ValidName(name) ? name :
        item.Kind == "image" ? "图片" : "附件";
    private static bool Downloadable(CloudPiece item, CloudNote note) => note.Version != null &&
        item.Kind is "image" or "file" && item.Version != null && item.Size <= EventFiles.MaxBytes;

    private static string EditSummary(CloudPaper paper, CloudPaper? old, HashSet<string> fields)
    {
        var parts = new List<string>();
        if (fields.Contains("checklist"))
            parts.Add($"清单已勾选 {paper.Lines.Count(l => l.Done)}/{paper.Lines.Count(l => l.Kind == 103)} 项");
        if (fields.Contains("table")) parts.Add($"表格 {paper.Objects.Count(p => p.Kind == "table")} 张");
        if (fields.Contains("format") || fields.Contains("paragraph")) parts.Add("文字格式");
        if (fields.Contains("attachments"))
        {
            foreach (var item in paper.Objects.Where(p => p.Data != null)) parts.Add("添加 " + FileName(item));
            foreach (var item in (old?.Objects ?? []).Where(p => p.Kind != "table" && paper.Objects.All(n => n.Key != p.Key)))
                parts.Add("移除 " + FileName(item));
        }
        return string.Join(" · ", parts);
    }

    private static int End(string text, int offset)
    {
        if (offset < 0 || offset > text.Length || offset < text.Length && char.IsLowSurrogate(text[offset]))
            throw new ChangeRejected("INVALID_INPUT");
        int end = Math.Min(offset + 4096, text.Length);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        return end;
    }

    private static object Detail(AccessSource source, CloudNote note, int offset, bool canWrite, bool media, int fileStart)
    {
        var text = note.Body!;
        int end = End(text, offset);
        var data = new Dictionary<string, object?>
        {
            ["kind"] = "note", ["sourceId"] = source.Id, ["id"] = note.Id, ["title"] = Label(note.Title, 512),
            ["folderId"] = note.Folder, ["modified"] = note.Modified, ["version"] = Version(note),
            ["pinned"] = note.Pinned, ["trash"] = note.Trash, ["syncedAt"] = note.SyncedAt,
            ["movable"] = canWrite && source.CanWrite && note.CanRelocate, ["issue"] = note.Issue,
            ["structured"] = note.Paper != null,
            ["writable"] = canWrite && source.CanWrite && !note.Trash && note.Editable && note.Version != null && note.Folder != null,
            ["body"] = text[offset..end], ["nextOffset"] = end == text.Length ? null : end
        };
        if (!media) return data;
        var objects = (note.Paper?.Objects ?? []).Where(o => o.Kind != "table").ToArray();
        if (fileStart < 0 || fileStart > objects.Length) throw new ChangeRejected("INVALID_INPUT");
        data["attachments"] = objects.Skip(fileStart).Take(20).Select(item => new
        {
            id = item.Key, name = FileName(item), mediaType = EventFile.TypeFor(FileName(item)),
            size = item.Size > int.MaxValue ? (long?)null : item.Size, downloadable = Downloadable(item, note)
        }).ToArray();
        data["nextAttachmentOffset"] = fileStart + 20 < objects.Length ? fileStart + 20 : null;
        return data;
    }

    private static object Document(AccessSource source, CloudNote note, int offset, bool media)
    {
        var original = note.Paper ?? throw new ChangeRejected("READ_ONLY");
        // Only display fields. In particular, never serialize Data, Preview,
        // Version or any provider's attachment lookup information.
        var document = new
        {
            lines = original.Lines,
            objects = original.Objects.Select(o => new
            {
                key = o.Key, kind = o.Kind, readOnly = o.ReadOnly, cells = o.Cells, cellStyles = o.CellStyles,
                name = media && o.Kind != "table" ? FileName(o) : null,
                size = media ? (long?)o.Size : null, width = media ? (int?)o.Width : null,
                height = media ? (int?)o.Height : null, downloadable = media && Downloadable(o, note)
            })
        };
        var json = JsonSerializer.Serialize(document, PaperJson);
        var version = Version(note);
        if (offset == 0 && Encoding.UTF8.GetByteCount(json) <= 24576)
            return new { kind = "noteDocument", id = note.Id, sourceId = source.Id, version,
                paper = JsonSerializer.Deserialize<JsonElement>(json), nextOffset = (int?)null };
        if (json.Length > 33_554_432) throw new ChangeRejected("READ_ONLY");
        int end = End(json, offset);
        return new { kind = "noteDocument", id = note.Id, sourceId = source.Id, version,
            json = json[offset..end], nextOffset = end == json.Length ? (int?)null : end };
    }
}
