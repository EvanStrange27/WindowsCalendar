using System.IO;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public sealed partial class CloudEditor
{
    private InlineUIContainer Container(CloudPiece item, CloudRun run)
    {
        var view = new CloudObjectView(this, item, run);
        view.Fit(ActualWidth > 0 ? ActualWidth - 28 : 360);
        return new(view) { BaselineAlignment = BaselineAlignment.Center };
    }

    internal IEnumerable<CloudObjectView> Blocks() => Paragraphs().SelectMany(p => Elements(p.Inlines))
        .OfType<InlineUIContainer>().Select(i => i.Child).OfType<CloudObjectView>();

    private void FitObjects()
    {
        if (ActualWidth <= 0) return;
        foreach (var view in Blocks()) view.Fit(ActualWidth - 28);
    }

    internal bool ContainsObject(CloudObjectView view) => Blocks().Contains(view);
    internal void ObjectEdited(CloudObjectView view) { if (!IsReadOnly && ContainsObject(view)) Changed(); }
    internal void SaveObject(CloudObjectView view) { if (ContainsObject(view)) SaveRequested?.Invoke(view.Item); }

    internal void Rebase(CloudPaper? before, CloudPaper? after)
    {
        if (before == null || after == null || before.Objects.Length == 0) return;
        var rebased = Capture().Rebase(before, after);
        foreach (var pair in Blocks().Zip(rebased.Objects))
            pair.First.Rebase(pair.Second);
        cached = null;
    }

    internal void RemoveObject(CloudObjectView view)
    {
        if (IsReadOnly || !ContainsObject(view)) return;
        Focus();
        // WPF tries to serialize the entire embedded control when recording
        // deletion for undo. It owns editor callbacks and cannot round-trip as XAML.
        var undo = IsUndoEnabled;
        try
        {
            IsUndoEnabled = false;
            using var changes = DeclareChangeBlock();
            foreach (var p in Paragraphs())
            {
                var inline = Elements(p.Inlines).OfType<InlineUIContainer>().FirstOrDefault(b => b.Child == view);
                if (inline == null) continue;
                CaretPosition = inline.ElementStart;
                (inline.Parent is Span span ? span.Inlines : p.Inlines).Remove(inline);
                break;
            }
        }
        finally { IsUndoEnabled = undo; }
        Changed();
    }

    internal void InsertTable(int columns = 2)
    {
        if (columns is < 1 or > 32) return;
        var rows = new[] { Enumerable.Repeat("", columns).ToArray(), Enumerable.Repeat("", columns).ToArray() };
        AddObject(new(Guid.NewGuid().ToString("N"), "table", "表格", Cells: rows))?.FocusCell();
    }

    internal CloudObjectView? AddObject(CloudPiece item)
    {
        if (IsReadOnly) return null;
        if (Capture().Objects.Length >= 128 ||
            Capture().Objects.Sum(o => o.Data?.LongLength ?? 0) + (item.Data?.LongLength ?? 0) > CloudPaper.MaxBytes)
        {
            Problem?.Invoke("本次新增的附件总计不能超过 8 MiB，单篇最多 128 个附件。");
            return null;
        }
        Focus();
        using (DeclareChangeBlock())
        {
            if (!Selection.IsEmpty) Selection.Text = "";
            var at = CaretPosition;
            if (at.Paragraph is not { } p) return null;
            bool blank = Offset(p.ContentEnd) == Offset(p.ContentStart) && FormatOf(p).Kind == 3;
            bool split = !blank && Offset(at) > Offset(p.ContentStart);
            if (split) at = at.InsertParagraphBreak();
            if (at.Paragraph is not { } line) return null;
            var old = FormatOf(line);
            var container = Container(item, new(CloudPaper.Marker, Piece: item.Key));
            if (line.Inlines.FirstInline is { } first) line.Inlines.InsertBefore(first, container);
            else line.Inlines.Add(container);
            var after = container.ElementEnd.InsertParagraphBreak();
            StyleLine(line, new([]));
            if (after.Paragraph is { } following)
                StyleLine(following, blank ? new([]) : split ? old with { Done = false, Start = 0 } : old);
            Renumber();
            CaretPosition = after;
            return (CloudObjectView)container.Child;
        }
    }

    internal void AddFile(string path)
    {
        if (IsReadOnly) return;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > CloudPaper.MaxBytes)
            {
                Problem?.Invoke("请选择不超过 8 MiB 的非空文件。");
                return;
            }
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            AddBytes(Path.GetFileName(path), bytes);
        }
        catch (Exception ex) when (NotesPhoto.Invalid(ex) || ex is NotSupportedException)
        { Problem?.Invoke("无法读取文件，请检查文件内容和权限。"); }
    }

    private void FileDrag(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (IsReadOnly || !e.AllowedEffects.HasFlag(DragDropEffects.Copy)) return;
        try
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop, false)) e.Effects = DragDropEffects.Copy;
        }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void FileDrop(object sender, DragEventArgs e)
    {
        FileDrag(sender, e);
        if (e.Effects != DragDropEffects.Copy) return;
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop, false) is not string[] files) return;
            var position = GetPositionFromPoint(e.GetPosition(this), true);
            if (position != null) Selection.Select(position, position);
            AddFiles(files);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            e.Effects = DragDropEffects.None;
            Problem?.Invoke("无法读取拖入的文件。");
        }
    }

    internal void AddFiles(string[] files)
    {
        if (IsReadOnly || files.Length == 0) return;
        if (files.Length > 50 || files.Length + Capture().Objects.Length > 128)
        {
            Problem?.Invoke("一次最多插入 50 个文件，单篇最多 128 个附件。");
            return;
        }
        foreach (var file in files) AddFile(file);
    }

    internal void AddBytes(string name, byte[] bytes)
    {
        if (IsReadOnly) return;
        AddObject(FilePiece(name, bytes));
    }

    internal static CloudPiece FilePiece(string name, byte[] bytes)
    {
        if (bytes.Length is 0 or > CloudPaper.MaxBytes || !EventFile.ValidName(name)) throw new InvalidDataException();
        int width = 0, height = 0;
        bool image = NotesPhoto.CloudSupported(bytes);
        if (image)
        {
            using var stream = new MemoryStream(bytes, false);
            var source = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
            var frame = source.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            if (width is <= 0 or > 16000 || height is <= 0 or > 16000 || (long)width * height > 64_000_000)
                throw new InvalidDataException();
        }
        return new(Guid.NewGuid().ToString("N"), image ? "image" : "file", name,
            Data: bytes, Width: width, Height: height, Size: bytes.Length);
    }

    private void Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.OriginalSource is TextBox || IsReadOnly) return;
        var data = e.SourceDataObject;
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop, false) && data.GetData(DataFormats.FileDrop) is string[] files)
            {
                e.CancelCommand();
                AddFiles(files);
            }
            else if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            {
                e.CancelCommand();
                if ((long)bitmap.PixelWidth * bitmap.PixelHeight > 64_000_000) throw new InvalidDataException();
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream();
                png.Save(stream);
                AddBytes("粘贴的图片.png", stream.ToArray());
            }
            else if (data.GetDataPresent(DataFormats.UnicodeText) && data.GetData(DataFormats.UnicodeText) is string text)
            {
                if (text.Contains(CloudPaper.Marker) || text.Length + Text.Length - SelectionLength > MaxLength)
                {
                    e.CancelCommand();
                    Problem?.Invoke("无法粘贴这段内容，请分段或使用附件按钮插入文件。");
                }
                else e.FormatToApply = DataFormats.UnicodeText;
            }
            else e.CancelCommand();
        }
        catch (Exception ex) when (NotesPhoto.Invalid(ex) || ex is NotSupportedException or System.Runtime.InteropServices.ExternalException)
        {
            e.CancelCommand();
            Problem?.Invoke("无法粘贴此图片或文件。");
        }
    }
}
