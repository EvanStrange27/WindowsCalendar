using System.Text;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal static class NotesCloudText
{
    // Show the same ancestry on the desktop and in automation approvals.
    // Two identically named siblings need a visible way to tell them apart.
    internal static string FolderPath(CloudFolder folder, IReadOnlyDictionary<string, CloudFolder> folders)
    {
        var seen = new HashSet<string>();
        var names = new Stack<string>();
        while (seen.Add(folder.Id))
        {
            bool duplicate = folders.Values.Any(f => f.Id != folder.Id && f.Parent == folder.Parent &&
                f.Name.Equals(folder.Name, StringComparison.OrdinalIgnoreCase));
            names.Push(duplicate ? $"{folder.Name}〔{folder.Id[..8]}〕" : folder.Name);
            if (folder.Parent == null || !folders.TryGetValue(folder.Parent, out var parent)) break;
            folder = parent;
        }
        return string.Join(" / ", names);
    }

    internal static string? Problem(string title, string body, CloudPaper? paper = null)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 512 || title.Any(c =>
            char.IsControl(c) || c is '\u2028' or '\u2029' or '\uFFFC') ||
            body.Any(c => c < ' ' && c is not ('\t' or '\n') || c == '\u007F' || c == '\uFFFC' && paper == null))
            return "请使用单行标题，移除正文中的无效字符。";
        if (paper != null && paper.Objects.Any(o => o.Cells != null &&
                o.Cells.SelectMany(row => row).Sum(cell => (long)Encoding.UTF8.GetByteCount(cell)) > 64 * 1024))
            return "单张表格的文字超过 64 KiB，请精简或拆分表格。";
        if (paper != null && paper.Objects.Where(o => o.Version == null).Sum(o => o.Kind == "table" ? 1 : 2) > 100)
            return "本次新增的附件过多，请分批插入。";
        if (paper != null && !paper.Valid(body, true))
            return paper.MediaBytes > CloudPaper.MaxBytes ? "本次新增的附件总计不能超过 8 MiB。" : "附件或表格不完整，已保留当前输入。";
        // The private plain-text format includes a title, a blank separator
        // and a terminating line feed. The SDK limits the full UTF-8 document.
        int size = Encoding.UTF8.GetByteCount(title) + 1;
        if (body.Length > 0) size += Encoding.UTF8.GetByteCount(body) + 2;
        return size > 64 * 1024 ? "标题和正文超过 64 KiB，请缩短内容或分成多条备忘录。" : null;
    }

    // The SDK treats the last LF as a document terminator. Preserve any LF
    // explicitly entered by the author, including a trailing blank paragraph.
    internal static string ForWrite(string body) => body.EndsWith('\n') ? body + "\n" : body;
}
