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

    internal static string? Problem(string title, string body)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 512 || title.Any(c =>
            char.IsControl(c) || c is '\u2028' or '\u2029' or '\uFFFC') ||
            body.Any(c => c < ' ' && c is not ('\t' or '\n') || c is '\u007F' or '\uFFFC'))
            return "请使用单行标题和纯文本正文，移除控制字符或附件占位符。";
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
