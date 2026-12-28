using System.Text.Json.Serialization;

namespace WindowsCalendar.ICloud.Reminders;

// Only display properties cross this boundary. The worker keeps CloudKit names,
// paragraph identities, opaque styles and the character history in the original document.
public sealed record CloudRun(string Text, int Marks = 0, string? Link = null, string? Color = null,
    string? Font = null, float Points = 0, int Shift = 0, int Highlight = 0, string? Piece = null)
{
    public override string ToString() => nameof(CloudRun);
}

public sealed record CloudLine(CloudRun[] Runs, int Kind = 3, bool Done = false, int Indent = 0,
    int Align = 0, bool Quote = false, int Start = 0)
{
    [JsonIgnore] public string Text => string.Concat(Runs.Select(r => r.Text));
    public override string ToString() => nameof(CloudLine);
}

public sealed record CloudPiece(string Key, string Kind, string? Name = null, string? Version = null,
    string[][]? Cells = null, byte[]? Preview = null, byte[]? Data = null, int Width = 0, int Height = 0, long Size = 0,
    CloudRun[][][]? CellStyles = null, bool ReadOnly = false)
{
    public override string ToString() => nameof(CloudPiece);

    // This literal identifies the placeholder persisted by earlier releases.
    [JsonIgnore] public bool TablePreview => Kind == "preview" && Name == "表格（仅预览）" && Version != null;

    internal bool ResolvedBy(CloudPiece other) => TablePreview && other.Kind == "table" &&
        other.Key == Key && other.Version == Version && other.Cells != null;

    internal bool Valid(bool writing)
    {
        if (!NotesQuery.Key(Key) || Version != null && !NotesQuery.Key(Version) ||
            Name is { Length: > 256 } || Size < 0 || !writing && (Data != null || Version == null)) return false;
        if (Kind == "table")
            return Data == null && (CellStyles == null || CellStyles.Length <= 32 &&
                CellStyles.All(r => r is { Length: <= 32 } && r.All(cell => cell != null &&
                    cell.All(run => run is { Piece: null, Text: not null, Marks: >= 0 and <= 15 } && float.IsFinite(run.Points))))) &&
                Cells is { Length: > 0 and <= 32 } && Cells[0] is { Length: > 0 and <= 32 } &&
                Cells.All(row => row != null && row.Length == Cells[0].Length &&
                    row.All(v => v != null && v.Length <= 65536 && !v.Contains('\uFFFC')));
        if (CellStyles != null || ReadOnly || Cells != null || Kind is not ("image" or "file" or "preview")) return false;
        if (Version != null) return Data == null;
        return writing && Kind != "preview" && Name is { Length: > 0 and <= 255 } &&
            Data is { Length: > 0 and <= CloudPaper.MaxBytes } &&
            (Kind != "image" || Width is > 0 and <= 32768 && Height is > 0 and <= 32768);
    }
}

public sealed record CloudPaper(CloudLine[] Lines, CloudPiece[] Objects)
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public const string Marker = "\uFFFC";
    [JsonIgnore] public string Text => string.Join('\n', Lines.Select(l => l.Text));
    [JsonIgnore] public long MediaBytes => Objects.Sum(o => (o.Preview?.LongLength ?? 0) + (o.Data?.LongLength ?? 0));
    [JsonIgnore] public bool Plain => Objects.Length == 0 && Lines.All(l =>
        l.Kind == 3 && !l.Quote && l.Indent == 0 && l.Align is 0 or 4 && l.Start == 0 &&
        l.Runs.All(r => r == new CloudRun(r.Text)));

    public static CloudPaper FromText(string text) => new(text.ReplaceLineEndings("\n").Split('\n').Select(s =>
        new CloudLine(s.Length == 0 ? [] : [new CloudRun(s)])).ToArray(), []);

    public CloudPaper WithoutPreviews() => this with { Objects = Objects.Select(o => o with { Preview = null, CellStyles = null }).ToArray() };

    public CloudPaper ResolveTables(CloudPaper verified) => this with
    {
        Objects = Objects.Select(o => o.TablePreview ? verified.Objects.FirstOrDefault(o.ResolvedBy) ?? o : o).ToArray()
    };

    // Relocation replies deliberately skip image transfers. Only carry over
    // the cache for the same verified attachment and exact child version.
    public CloudPaper WithCachedPreviews(CloudPaper? previous)
    {
        if (previous == null || Objects.Length == 0) return this;
        long budget = MaxBytes - MediaBytes;
        return this with
        {
            Objects = Objects.Select(o =>
            {
                if (o.Preview == null && o.Version != null &&
                    previous.Objects.FirstOrDefault(p => p.Key == o.Key && p.Kind == o.Kind && p.Version == o.Version)
                        ?.Preview is { } preview && preview.Length <= budget)
                {
                    budget -= preview.Length;
                    return o with { Preview = preview };
                }
                return o;
            }).ToArray()
        };
    }

    public bool Valid(string body, bool writing)
    {
        if (Lines is not { Length: > 0 and <= 65536 } || Objects is not { Length: <= 128 } ||
            Objects.Any(o => o == null || !o.Valid(writing)) ||
            Objects.DistinctBy(o => o.Key).Count() != Objects.Length ||
            Objects.Sum(o => o.Preview?.LongLength ?? 0) > MaxBytes || Objects.Sum(o => o.Data?.LongLength ?? 0) > MaxBytes) return false;
        int slot = 0;
        foreach (var line in Lines)
        {
            if (line == null || line.Runs == null || line.Kind is not (0 or 1 or 2 or 3 or 4 or 100 or 101 or 102 or 103) ||
                line.Kind != 103 && line.Done || line.Indent < 0 || line.Align is < 0 or > 4) return false;
            foreach (var run in line.Runs)
            {
                if (run == null || run.Text == null || run.Text.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                    run.Marks is < 0 or > 15 || run.Link is { Length: > 8192 } || run.Font is { Length: > 8192 } ||
                    !float.IsFinite(run.Points)) return false;
                if (run.Piece == null)
                {
                    if (run.Text.Contains(Marker)) return false;
                }
                else if (run.Text != Marker || slot >= Objects.Length || Objects[slot++].Key != run.Piece) return false;
            }
        }
        return slot == Objects.Length && Text == body;
    }

    // A response replaces local upload IDs with account-scoped IDs. Rebase only
    // the echoed objects, keeping edits made while the write was outstanding.
    public CloudPaper Rebase(CloudPaper? submitted, CloudPaper? saved)
    {
        if (submitted == null || saved == null || submitted.Objects.Length == 0 ||
            submitted.Objects.Length != saved.Objects.Length) return this;
        var map = submitted.Objects.Zip(saved.Objects).ToDictionary(p => p.First.Key, p => p.Second);
        return new(Lines.Select(l => l with
        {
            Runs = l.Runs.Select(r => r.Piece != null && map.TryGetValue(r.Piece, out var actual)
                ? r with { Piece = actual.Key } : r).ToArray()
        }).ToArray(), Objects.Select(o =>
        {
            if (!map.TryGetValue(o.Key, out var actual)) return o;
            if (o.ResolvedBy(actual)) return actual;
            return actual with { Cells = o.Cells, Preview = actual.Preview ?? o.Preview ?? (o.Kind == "image" ? o.Data : null) };
        }).ToArray());
    }

    public bool Same(CloudPaper? other, bool receipt = false)
    {
        if (other == null || Lines.Length != other.Lines.Length || Objects.Length != other.Objects.Length) return false;
        var left = receipt ? Rebase(this, other) : this;
        for (int i = 0; i < Lines.Length; i++)
        {
            var a = left.Lines[i];
            var b = other.Lines[i];
            if (a with { Runs = b.Runs } != b || !a.Runs.SequenceEqual(b.Runs)) return false;
        }
        for (int i = 0; i < Objects.Length; i++)
        {
            var a = Objects[i];
            var b = other.Objects[i];
            if (receipt && a.ResolvedBy(b)) continue;
            if (a.Kind != b.Kind || (!receipt || a.Version != null) && a.Key != b.Key ||
                a.Kind != "table" && (a.Name != b.Name || a.Version != null && a.Version != b.Version) ||
                receipt && a.Data != null && a.Data.LongLength != b.Size ||
                a.Cells is { } cells && (b.Cells == null || b.Cells.Length != cells.Length ||
                    !cells.Zip(b.Cells).All(p => p.First.SequenceEqual(p.Second)))) return false;
        }
        return true;
    }

    public string Readable()
    {
        var items = Objects.ToDictionary(o => o.Key);
        int number = 0;
        return string.Join('\n', Lines.Select(line =>
        {
            number = line.Kind == 102 ? line.Start > 0 ? line.Start : number + 1 : 0;
            var prefix = line.Kind switch
            {
                100 => "• ", 101 => "– ", 102 => $"{number}. ", 103 => line.Done ? "☑ " : "☐ ", _ => ""
            };
            return prefix + string.Concat(line.Runs.Select(r =>
            {
                if (r.Piece == null || !items.TryGetValue(r.Piece, out var item)) return r.Text;
                if (item.Cells is { } cells) return string.Join('\n', cells.Select(row => string.Join('\t', row)));
                return $"〔{item.Name ?? "附件"}〕";
            }));
        }));
    }

    public override string ToString() => nameof(CloudPaper);
}
