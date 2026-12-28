using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

// The demo has a separate encrypted, local-only archive. Its blocks are not
// interchangeable with iCloud's versioned document and must never target it.
internal sealed class DemoNotesAutomation(NotesStore store, Func<bool> editing)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true
    };

    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString() : null;

    internal object Prepare(string name, JsonElement args, AutomationFiles files)
    {
        string? expected = Text(args, "ifVersion");
        int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
        if (offset > 0 && expected == null) throw new ChangeRejected("INVALID_INPUT");
        if (expected != null && expected != store.Version) throw new ChangeRejected("CONFLICT");
        if (name == "demo_note_list") return List(args, offset);
        var id = Text(args, "id");
        if (name == "demo_note_export") return Export(id!, offset, files);
        if (name != "demo_note_change") throw new ChangeRejected("INVALID_INPUT");
        var action = Text(args, "action")!;
        var folderId = Text(args, "folderId");
        var label = Text(args, "name")?.Trim();
        var prior = store.Find(id);
        var folder = store.Folders.FirstOrDefault(f => f.Id == id);
        var destination = store.Folders.FirstOrDefault(f => f.Id == (folderId ?? NotesStore.Inbox));
        long bytes = 0;
        NotesBody? body = null;
        if (action is "create" or "update")
        {
            bool document = args.TryGetProperty("documentUploadIds", out var uploads);
            var plain = Text(args, "text");
            if (document == (plain != null)) throw new ChangeRejected("INVALID_INPUT");
            if (!document && prior != null && !IsPlain(prior.Body)) throw new ChangeRejected("READ_ONLY");
            if (document) (body, bytes) = Document(uploads, files);
            else { body = NotesBody.Plain(plain!); bytes = plain!.Length * 2L; }
        }
        bool pin = args.TryGetProperty("pinned", out var pinned) && pinned.GetBoolean();
        void Check()
        {
            if (expected != store.Version) throw new ChangeRejected("CONFLICT");
            if (editing()) throw new ChangeRejected("BUSY");
            if (action == "recover")
            {
                if (!store.CanRecover || store.Available) throw new ChangeRejected("TARGET_REQUIRED");
                return;
            }
            if (!store.Available) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            if (action is "renameFolder" or "removeFolder")
            {
                if (folder == null) throw new ChangeRejected("NOT_FOUND");
                if (id == NotesStore.Inbox) throw new ChangeRejected("READ_ONLY");
            }
            else if (id != null && (prior == null || (prior.Deleted != null) != (action is "restore" or "erase")))
                throw new ChangeRejected("NOT_FOUND");
            if (destination == null) throw new ChangeRejected("TARGET_REQUIRED");
            if (label != null && (label.Length is 0 or > 64 || label.Any(char.IsControl) ||
                store.Folders.Any(f => f.Id != id && f.Name.Equals(label, StringComparison.CurrentCultureIgnoreCase))))
                throw new ChangeRejected("INVALID_INPUT");
        }
        Check();
        string verb = action switch
        {
            "create" => "新建", "update" => "修改", "pin" => pin ? "置顶" : "取消置顶",
            "trash" => "移到最近删除", "restore" => "恢复", "move" => "移动", "erase" => "永久删除",
            "createFolder" => "新建文件夹", "renameFolder" => "重命名文件夹",
            "removeFolder" => "移除文件夹并保留其中笔记", "recover" => "恢复上一份本机存档",
            _ => throw new ChangeRejected("INVALID_INPUT")
        };
        var title = NotesAutomation.Label(prior?.Title ?? folder?.Name ?? label ?? body?.Text.Split('\n', 2)[0] ?? "演示备忘录", 180);
        string details = action switch
        {
            "move" => $"移到「{destination!.Name}」",
            "create" or "update" => (action == "create" ? $"「{destination!.Name}」\n" : "") +
                $"文档共 {body!.Blocks.Length} 段，{bytes} 字节。\n{NotesAutomation.Label(body.Text, 650)}",
            "renameFolder" => $"新名称「{label}」",
            "removeFolder" => "其中的笔记移回默认文件夹。",
            "erase" => "永久清除后，无法从最近删除恢复。",
            _ => "只操作当前离线演示的本机存档。"
        };
        return new AppMutation($"{verb}「{title}」", details, [action], Check, ct =>
        {
            ct.ThrowIfCancellationRequested();
            Check();
            string? changed = id;
            switch (action)
            {
                case "create": changed = store.Create(body!, destination!.Id).Id; break;
                case "update": store.Update(prior!, body!); break;
                case "pin": if (pin != prior!.Pinned) store.Pin(prior); break;
                case "trash" or "restore": store.TrashOrRestore(prior!); break;
                case "move": store.Move(prior!, destination!.Id); break;
                case "erase": store.Erase(prior!); break;
                case "createFolder" or "renameFolder": changed = store.SetFolder(label!, id).Id; break;
                case "removeFolder": store.RemoveFolder(id!); break;
                case "recover": store.Recover(); break;
            }
            CloudConfirmation? receipt = changed == null ? null : new(changed, store.Version);
            return Task.FromResult(receipt);
        }, Manual: action is "erase" or "removeFolder" or "recover", Delete: action is "trash" or "erase" or "removeFolder",
            StagedBytes: bytes);
    }

    private static bool IsPlain(NotesBody data)
    {
        var plain = NotesBody.Plain(data.Text);
        return data.Blocks.Length == plain.Blocks.Length && data.Blocks.Select((b, i) =>
            b.Line is { Checked: null, Indent: 0 } p && p.Style == plain.Blocks[i].Line!.Style &&
            p.Runs.All(r => r.Photo == null && r.File == null && r.Marks == (i == 0 ? NotesMarks.Bold : NotesMarks.None))).All(v => v);
    }

    private static (NotesBody, long) Document(JsonElement uploads, AutomationFiles files)
    {
        using var data = new MemoryStream();
        foreach (var part in uploads.EnumerateArray())
        {
            var segment = files.Read("demo_notes", part.GetString()!);
            if (data.Length + segment.Bytes.Length > 64 * 1024 * 1024) throw new ChangeRejected("INVALID_INPUT");
            data.Write(segment.Bytes);
        }
        try
        {
            var body = JsonSerializer.Deserialize<NotesBody>(data.GetBuffer().AsSpan(0, (int)data.Length), Json)
                ?? throw new InvalidDataException();
            body.Validate();
            return (body, data.Length);
        }
        catch (Exception e) when (NotesStore.IsFileError(e)) { throw new ChangeRejected("INVALID_INPUT"); }
    }

    private object List(JsonElement args, int offset)
    {
        int limit = args.TryGetProperty("limit", out var size) ? size.GetInt32() : 40;
        var query = Text(args, "query") ?? "";
        var folder = Text(args, "folderId");
        var tag = Text(args, "tag")?.TrimStart('#');
        bool trash = args.TryGetProperty("trash", out var deleted) && deleted.GetBoolean();
        string? smart = Text(args, "smart") switch
        {
            "pinned" => "置顶", "checklist" => "核对清单", "attachments" => "附件", _ => null
        };
        IEnumerable<object> results;
        if (Text(args, "section") == "folders")
        {
            if (folder != null || tag != null || smart != null || trash) throw new ChangeRejected("INVALID_INPUT");
            results = store.Folders.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(f => (object)new { id = f.Id, title = f.Name });
        }
        else
        {
            if (trash && (smart != null || folder != null) || tag == "") throw new ChangeRejected("INVALID_INPUT");
            if (folder != null && !store.Folders.Any(f => f.Id == folder)) throw new ChangeRejected("NOT_FOUND");
            results = store.Visible(trash ? NotesStore.Trash : folder, query)
                .Where(n => smart == null || NotesWindow.SmartMatch(n, smart))
                .Where(n => tag == null || n.Tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase))
                .Select(n => (object)new { id = n.Id, folderId = n.FolderId, title = NotesAutomation.Label(n.Title, 240),
                    pinned = n.Pinned, trash = n.Deleted != null, modified = n.Modified });
        }
        var page = results.Skip(offset).Take(limit + 1).ToArray();
        return new
        {
            kind = "demoNotes", version = store.Version, available = store.Available, canRecover = store.CanRecover,
            items = page.Take(limit), nextOffset = page.Length > limit ? (int?)(offset + limit) : null
        };
    }

    private object Export(string id, int offset, AutomationFiles files)
    {
        var note = store.Find(id) ?? throw new ChangeRejected("NOT_FOUND");
        var bytes = files.DemoDocument(id, store.Version, () => JsonSerializer.SerializeToUtf8Bytes(note.Body, Json));
        if (offset >= bytes.Length) throw new ChangeRejected("INVALID_INPUT");
        int count = Math.Min(24 * 1024, bytes.Length - offset);
        return new
        {
            kind = "demoDocument", id, version = store.Version, size = bytes.Length, offset,
            base64 = Convert.ToBase64String(bytes, offset, count),
            nextOffset = offset + count < bytes.Length ? (int?)(offset + count) : null
        };
    }
}
