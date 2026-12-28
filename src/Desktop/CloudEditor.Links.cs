using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public sealed partial class CloudEditor
{
    internal sealed record LinkRange(int Start, int Length, string Address);
    internal Action<Uri> LaunchLink { get; set; } = uri =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    // Treat cloud data as untrusted, including links that arrived on styled labels.
    internal static Uri? WebAddress(string text) =>
        text.Length is > 0 and <= 4096 && !text.Any(char.IsControl) && !text.Contains('\\') &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri : null;

    private static string? Address(Run? run) => (run?.Tag as CloudRun)?.Link;

    // The same link can cross bold, color and other run boundaries.
    internal LinkRange? LinkAt(int offset)
    {
        if (offset < 0) return null;
        LinkRange? current = null;
        int index = 0;
        foreach (var (start, _, count) in Segments())
        {
            var link = Address(start.Parent as Run);
            if (current != null && current.Address != link)
            {
                if (offset < index) return current;
                current = null;
            }
            if (link != null)
                current = current == null ? new(index, count, link) : current with { Length = current.Length + count };
            index += count;
            if (current == null && offset < index) return null;
        }
        return offset < index ? current : null;
    }

    private LinkRange? Hit(Point point)
    {
        var at = GetPositionFromPoint(point, false);
        if (at?.Parent is not Run run || Address(run) == null || run.Text.Length == 0) return null;
        return LinkAt(Offset(run.ContentStart));
    }

    private (Point Start, LinkRange Link, FlowDocument Page)? pressed;

    internal void StartLink(Point point, bool singleClick) =>
        pressed = singleClick && Hit(point) is { } link ? (point, link, Document) : null;

    internal void TrackLink(Point point, bool held)
    {
        if (pressed is not { } down) return;
        var delta = point - down.Start;
        if (!held || Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance) pressed = null;
    }

    internal void EndLink(Point point)
    {
        TrackLink(point, true);
        var down = pressed;
        pressed = null;
        if (down is { } hit && Document == hit.Page && Selection.IsEmpty && hit.Link == Hit(point))
            OpenLink(hit.Link);
    }

    private void ConfigureLinks()
    {
        PreviewMouseLeftButtonDown += (_, e) => StartLink(e.GetPosition(this),
            e.ClickCount == 1 && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control);
        PreviewMouseMove += (_, e) => TrackLink(e.GetPosition(this), e.LeftButton == MouseButtonState.Pressed);
        // Let RichTextBox handle the press and drag normally. A release over the
        // same link opens it only if the user did not make a text selection.
        AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) => EndLink(e.GetPosition(this))), true);
        PreviewMouseRightButtonUp += (_, e) =>
        {
            if (Hit(e.GetPosition(this)) is not { } link) return;
            e.Handled = true;
            LinkMenu(link, true).IsOpen = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (!IsKeyboardFocused || e.Handled) return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.K && !IsReadOnly)
            {
                e.Handled = true;
                EditLink();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && LinkAt(CaretIndex) is { } link)
            {
                e.Handled = true;
                OpenLink(link);
            }
            else if ((e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) &&
                LinkAt(CaretIndex) is { } context)
            {
                e.Handled = true;
                LinkMenu(context, false).IsOpen = true;
            }
        };
    }

    internal void OpenLink(LinkRange link)
    {
        if (LinkAt(link.Start) != link) return;
        if (WebAddress(link.Address) is not { } uri)
        {
            Problem?.Invoke("仅能直接打开 HTTP 或 HTTPS 网页。右键可复制链接。");
            return;
        }
        try { LaunchLink(uri); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.IOException)
        { Problem?.Invoke("无法启动浏览器，请右键复制链接。"); }
    }

    // An assistant may point out a link in the exact authorized version.
    // Only a local user gesture may launch the browser.
    internal bool ShowLink(int line, int offset, Func<bool> current)
    {
        var lines = Capture().Lines;
        if (!current() || line < 0 || line >= lines.Length || offset < 0 || offset >= lines[line].Text.Length ||
            LinkAt(lines.Take(line).Sum(l => l.Text.Length + 1) + offset) is not { } link) return false;
        Select(link.Start, link.Length);
        ScrollToCaret();
        LinkMenu(link, false, current).IsOpen = true;
        return true;
    }

    internal AppMenu LinkMenu(LinkRange link, bool mouse, Func<bool>? current = null)
    {
        var page = Document;
        bool Live() => Document == page && (current == null || current()) && LinkAt(link.Start) == link;
        var menu = new AppMenu { PlacementTarget = this, Placement = mouse ? PlacementMode.MousePoint : PlacementMode.Bottom };
        if (!mouse) menu.PlacementRectangle = At(link.Start).GetCharacterRect(LogicalDirection.Forward);
        var uri = WebAddress(link.Address);
        var address = new TextBlock { Text = uri?.AbsoluteUri ?? link.Address, MaxWidth = 330,
            TextWrapping = TextWrapping.Wrap, MaxHeight = 84, ToolTip = link.Address, FontSize = 13 };
        menu.HeaderRow(address);
        menu.Add("打开链接", "\uE8A7", () => { if (Live()) OpenLink(link); }, uri != null).InputGestureText = "Ctrl+Enter";
        menu.Add("复制链接", "\uE8C8", () =>
        {
            if (!Live()) return;
            try { Clipboard.SetText(link.Address); }
            catch (System.Runtime.InteropServices.ExternalException) { Problem?.Invoke("剪贴板正忙。"); }
        });
        if (!IsReadOnly && current == null)
        {
            menu.Divide();
            menu.Add("编辑链接…", "\uE70F", () => { if (Live()) PromptLink(link.Start, link.Length, link.Address); })
                .InputGestureText = "Ctrl+K";
            menu.Add("移除链接", "\uE74D", () => { if (Live()) SetLink(link.Start, link.Length, null); });
        }
        return menu;
    }

    internal void EditLink()
    {
        int start = SelectionStart, length = SelectionLength;
        var link = LinkAt(start);
        if (link != null && start + length <= link.Start + link.Length) PromptLink(link.Start, link.Length, link.Address);
        else PromptLink(start, length, "");
    }

    private void PromptLink(int start, int length, string address)
    {
        if (IsReadOnly) return;
        var page = Document;
        var paper = Capture();
        var prompt = new NamePrompt(address.Length == 0 ? "添加链接" : "编辑链接",
            "输入或粘贴网页地址（https:// 或 http://）", address, maxLength: 4096, validate: s => WebAddress(s) != null)
        { Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 450 };
        AutomationProperties.SetName(prompt.Input, "网页地址");
        if (prompt.ShowDialog() != true || IsReadOnly || page != Document || !paper.Same(Capture())) return;
        if (length == 0) { Select(start, 0); InsertLink(prompt.Value); }
        else SetLink(start, length, prompt.Value);
    }

    internal void SetLink(int start, int length, string? address)
    {
        if (IsReadOnly || length <= 0 || address != null && WebAddress(address) == null) return;
        int index = 0;
        var affected = new List<(Run Run, int From, int End)>();
        foreach (var (position, _, size) in Segments())
        {
            int from = Math.Max(start - index, 0), end = Math.Min(start + length - index, size);
            if (from < end)
            {
                if (position.Parent is not Run run)
                {
                    Problem?.Invoke("请选择同一段落内的文字。");
                    return;
                }
                affected.Add((run, from, end));
            }
            index += size;
            if (index >= start + length) break;
        }
        if (affected.Count == 0 || index < start + length) return;
        using (DeclareChangeBlock())
        {
            foreach (var (run, from, end) in affected)
            {
                var text = run.Text;
                var paragraph = run.ContentStart.Paragraph!;
                var style = ReadRun(run, text, paragraph);
                var siblings = run.Parent is Span span ? span.Inlines : paragraph.Inlines;
                if (from > 0) siblings.InsertBefore(run, Render(style with { Text = text[..from] }));
                siblings.InsertBefore(run, Render(style with { Text = text[from..end], Link = address }));
                if (end < text.Length) siblings.InsertBefore(run, Render(style with { Text = text[end..] }));
                siblings.Remove(run);
            }
            Select(start, length);
        }
        Changed();
    }
}
