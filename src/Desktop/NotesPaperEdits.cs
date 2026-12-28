using System.IO;
using System.Text.Json;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

// Apply typed edits to a copy of the exact version opened by the desktop.
// A client never supplies a provider identifier, child revision or raw style.
internal sealed class NotesPaperEdits
{
    private readonly List<CloudLine> lines;
    private readonly Dictionary<string, CloudPiece> objects;
    private readonly AutomationFiles? files;
    private readonly string source;
    private long bytes;
    private readonly HashSet<string> fields = [];
    internal IEnumerable<string> Fields => fields.Order();

    internal NotesPaperEdits(CloudPaper original, string source, AutomationFiles? files)
    {
        lines = [.. original.Lines];
        objects = original.Objects.ToDictionary(o => o.Key);
        this.files = files;
        this.source = source;
    }

    private static ChangeRejected Invalid() => new("INVALID_INPUT");
    private static int Number(JsonElement item, string name, int fallback = 0) =>
        item.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;
    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static bool Flag(JsonElement item, string name, bool fallback) =>
        item.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;
    private static void Boundary(string text, int position)
    {
        if (position < 0 || position > text.Length || position < text.Length && char.IsLowSurrogate(text[position]))
            throw Invalid();
    }
    private static CloudRun[] Join(IEnumerable<CloudRun> runs)
    {
        var result = new List<CloudRun>();
        foreach (var run in runs.Where(r => r.Text.Length > 0))
        {
            if (run.Piece == null && result.Count != 0 && (result[^1] with { Text = run.Text }) == run)
                result[^1] = run with { Text = result[^1].Text + run.Text };
            else result.Add(run);
        }
        return result.ToArray();
    }

    private static IEnumerable<CloudRun> Slice(CloudLine line, int start, int end)
    {
        int offset = 0;
        foreach (var r in line.Runs)
        {
            if (offset >= end) break;
            int a = Math.Max(0, start - offset), b = Math.Min(r.Text.Length, end - offset);
            if (a < b) yield return a == 0 && b == r.Text.Length ? r : r with { Text = r.Text[a..b] };
            offset += r.Text.Length;
        }
    }

    private static CloudLine Splice(CloudLine line, int at, int count, string text, string? piece = null,
        Func<CloudRun, CloudRun>? format = null)
    {
        var old = line.Text;
        Boundary(old, at);
        Boundary(old, at + count);
        if (old.AsSpan(at, count).Contains('\uFFFC') || piece == null && text.Contains(CloudPaper.Marker) ||
            text.IndexOfAny(['\r', '\n', '\0']) >= 0) throw Invalid();
        var before = Slice(line, 0, at).ToList();
        var range = Slice(line, at, at + count);
        var after = Slice(line, at + count, old.Length);
        if (format != null) before.AddRange(range.Select(format));
        else if (text.Length > 0)
        {
            var inherit = range.FirstOrDefault() ?? before.LastOrDefault(r => r.Piece == null)
                ?? after.FirstOrDefault(r => r.Piece == null);
            before.Add(piece != null || inherit == null ? new(text, Piece: piece) : inherit with { Text = text });
        }
        return line with { Runs = Join(before.Concat(after)) };
    }

    private static CloudRun Format(CloudRun run, JsonElement change)
    {
        var link = change.TryGetProperty("link", out var field) ? field.GetString() : run.Link;
        if (link != run.Link && link != null && (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http" or "mailto") || link.Any(char.IsControl) ||
            uri.Scheme != "mailto" && uri.UserInfo.Length != 0)) throw Invalid();
        return run with
        {
            Link = link, Marks = Number(change, "marks", run.Marks),
            Color = change.TryGetProperty("color", out var color) ? color.GetString()?.ToUpperInvariant() : run.Color
        };
    }

    private static CloudLine Paragraph(CloudLine line, JsonElement change, bool check)
    {
        int kind = check ? 103 : String(change, "style") switch
        {
            null => line.Kind, "title" => 0, "heading" => 1, "subheading" => 2, "body" => 3, "mono" => 4,
            "bullet" => 100, "dash" => 101, "numbered" => 102, "checklist" => 103, _ => throw Invalid()
        };
        if (kind != 103 && change.TryGetProperty("done", out _) || kind != 102 && change.TryGetProperty("start", out _))
            throw Invalid();
        return line with
        {
            Kind = kind, Done = kind == 103 && Flag(change, "done", line.Done),
            Indent = Number(change, "indent", line.Indent), Align = Number(change, "align", line.Align),
            Quote = Flag(change, "quote", line.Quote), Start = Number(change, "start", kind == line.Kind ? line.Start : 0)
        };
    }

    // A full-body text client can replace text without erasing an embedded
    // object. Object deletion always requires a separate explicit operation.
    internal void SetBody(string body)
    {
        var replacement = body.ReplaceLineEndings("\n").Split('\n');
        if (replacement.Length > 65536) throw Invalid();
        int prefix = 0, tail = 0;
        while (prefix < Math.Min(lines.Count, replacement.Length) && lines[prefix].Text == replacement[prefix]) prefix++;
        while (prefix + tail < Math.Min(lines.Count, replacement.Length) &&
            lines[^(1 + tail)].Text == replacement[^(1 + tail)]) tail++;
        int oldCount = lines.Count - prefix - tail, newCount = replacement.Length - prefix - tail;
        var values = new List<CloudLine>();
        for (int i = 0; i < Math.Max(oldCount, newCount); i++)
        {
            var line = i < oldCount ? lines[prefix + i] : new CloudLine([]);
            if (i >= newCount)
            {
                if (line.Runs.Any(r => r.Piece != null)) throw Invalid();
                continue;
            }
            values.Add(ReplaceLine(line, replacement[prefix + i]));
        }
        lines.RemoveRange(prefix, oldCount);
        lines.InsertRange(prefix, values);
    }

    // Keep existing run boundaries on both sides of *each* changed span.
    // Anchors are whole, unchanged styled runs, plus every object marker.
    // Ambiguous replacements are rejected instead of guessing object order.
    private static CloudLine ReplaceLine(CloudLine line, string text)
    {
        var old = line.Text;
        if (old == text) return line;
        if (text.Count(c => c == '\uFFFC') != old.Count(c => c == '\uFFFC')) throw Invalid();
        if (old.Length == 0) return Splice(line, 0, 0, text);

        var spans = new List<(int Start, int Count, string Value)>();
        void Replace(int start, int end, int left, int right)
        {
            while (start < end && left < right && old[start] == text[left]) { start++; left++; }
            if (start > 0 && char.IsHighSurrogate(old[start - 1])) { start--; left--; }
            while (start < end && left < right && old[end - 1] == text[right - 1]) { end--; right--; }
            if (end < old.Length && char.IsLowSurrogate(old[end])) { end++; right++; }
            if (start < end || left < right) spans.Add((start, end - start, text[left..right]));
        }
        int begin = 0, offset = 0, from = 0;
        int marker = text.IndexOf('\uFFFC');
        int budget = 4_000_000;
        foreach (var run in line.Runs)
        {
            int stop = marker < 0 ? text.Length : marker;
            int at = run.Piece != null ? marker : run.Text.Length == 0 || (budget -= stop - from) < 0 ?
                -1 : text.IndexOf(run.Text, from, stop - from, StringComparison.Ordinal);
            if (at >= 0)
            {
                Replace(begin, offset, from, at);
                begin = offset + run.Text.Length;
                from = at + run.Text.Length;
                if (run.Piece != null) marker = text.IndexOf('\uFFFC', from);
            }
            offset += run.Text.Length;
        }
        Replace(begin, old.Length, from, text.Length);
        // Avoid quadratic rebuilding on a malformed or adversarial style list.
        if (spans.Count > 1024 || (long)spans.Count * line.Runs.Length > 4_000_000) throw Invalid();
        foreach (var span in spans.AsEnumerable().Reverse())
            line = Splice(line, span.Start, span.Count, span.Value);
        return line;
    }

    private IEnumerable<string> Keys => lines.SelectMany(l => l.Runs).Select(r => r.Piece).OfType<string>();

    private void ObjectEdit(string action, JsonElement change)
    {
        var key = Keys.ElementAtOrDefault(Number(change, "object")) ?? throw Invalid();
        var piece = objects[key];
        if (action == "remove")
        {
            if (piece.Kind != "table" && files == null) throw new ChangeRejected("FORBIDDEN");
            int i = lines.FindIndex(l => l.Runs.Any(r => r.Piece == key));
            lines[i] = lines[i] with { Runs = Join(lines[i].Runs.Where(r => r.Piece != key)) };
            objects.Remove(key);
            fields.Add(piece.Kind == "table" ? "table" : "attachments");
            return;
        }
        if (piece.Cells is not { } cells || piece.ReadOnly) throw new ChangeRejected("READ_ONLY");
        int rows = Number(change, "rows", cells.Length), cols = Number(change, "columns", cells[0].Length);
        var updated = Enumerable.Range(0, rows).Select(i => Enumerable.Range(0, cols)
            .Select(j => i < cells.Length && j < cells[i].Length ? cells[i][j] : "").ToArray()).ToArray();
        if (action == "cell")
        {
            int row = Number(change, "row"), column = Number(change, "column");
            if (row >= rows || column >= cols) throw Invalid();
            updated[row][column] = String(change, "text")!.ReplaceLineEndings("\n");
        }
        objects[key] = piece with { Cells = updated };
        fields.Add("table");
    }

    private CloudPiece File(JsonElement item)
    {
        var file = (files ?? throw new ChangeRejected("FORBIDDEN")).Read(source, String(item, "uploadId")!);
        if ((bytes += file.Bytes.Length) > CloudPaper.MaxBytes) throw Invalid();
        try { return CloudEditor.FilePiece(file.Name, file.Bytes); }
        catch (Exception ex) when (NotesPhoto.Invalid(ex) || ex is InvalidDataException) { throw Invalid(); }
    }

    private void Apply(JsonElement change)
    {
        var op = String(change, "op")!;
        if (op is "remove" or "resize" or "cell") { ObjectEdit(op, change); return; }
        int index = Number(change, "line");
        if (op == "insert")
        {
            if (index > lines.Count || lines.Count == 65536) throw Invalid();
            var insert = new CloudLine(Join([new(String(change, "text")!)]));
            lines.Insert(index, Paragraph(insert, change, false));
            fields.Add("body");
            return;
        }
        if (index >= lines.Count) throw Invalid();
        var line = lines[index];
        int offset = Number(change, "offset", line.Text.Length), length = Number(change, "length");
        switch (op)
        {
            case "check" or "paragraph":
                lines[index] = Paragraph(line, change, op == "check");
                fields.Add(op == "check" ? "checklist" : "paragraph");
                break;
            case "deleteLine":
                if (line.Runs.Any(r => r.Piece != null)) throw Invalid();
                lines.RemoveAt(index);
                if (lines.Count == 0) lines.Add(new([]));
                fields.Add("body");
                break;
            case "text":
                lines[index] = Splice(line, offset, length, String(change, "text")!);
                fields.Add("body");
                break;
            case "format":
                lines[index] = Splice(line, offset, length, "", format: run => Format(run, change));
                fields.Add("format");
                break;
            case "file" or "table":
                if (objects.Count >= 128) throw Invalid();
                var piece = op == "file" ? File(change) : new CloudPiece(Guid.NewGuid().ToString("N"), "table",
                    Cells: change.GetProperty("cells").Deserialize<string[][]>());
                objects.Add(piece.Key, piece);
                lines[index] = Splice(line, offset, 0, CloudPaper.Marker, piece.Key);
                fields.Add(op == "file" ? "attachments" : "table");
                break;
            default: throw Invalid();
        }
    }

    internal CloudPaper Build(JsonElement patch)
    {
        bool inline = patch.TryGetProperty("edits", out var edits);
        if (String(patch, "editsUploadId") is { } upload)
        {
            if (inline) throw Invalid();
            var blob = (files ?? throw new ChangeRejected("FORBIDDEN")).Read(source, upload);
            if (blob.Bytes.Length > CloudPaper.MaxBytes) throw Invalid();
            using var doc = JsonDocument.Parse(blob.Bytes, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            if (!ReadTools.ValidField("note_create", "edits", doc.RootElement)) throw Invalid();
            edits = doc.RootElement.Clone();
            inline = true;
        }
        if (inline) foreach (var edit in edits.EnumerateArray()) Apply(edit);
        var result = new CloudPaper(lines.ToArray(), Keys.Select(k => objects[k]).ToArray());
        return result.WithoutPreviews();
    }
}
