using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WindowsCalendar.Desktop;

internal partial class EventSheet
{
    private EventFiles? attachments;
    internal Func<string, EventFile, CancellationToken, Task<byte[]>>? BrowseFile { get; init; }
    private readonly CancellationTokenSource fileLifetime = new();
    private bool choosingFiles;

    private void ConfigureFiles()
    {
        Closed += (_, _) => { fileLifetime.Cancel(); fileLifetime.Dispose(); };
        AddFile.Click += async (_, _) => await ChooseFilesAsync();
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = CanAttach ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        PreviewDrop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            e.Handled = true;
            if (CanAttach) await AttachFilesAsync(paths);
        };
    }

    private bool CanAttach => canEdit && editing && !Busy && !choosingFiles && !suspended && !closing &&
        !fileLifetime.IsCancellationRequested;

    private async Task ChooseFilesAsync(EventFile? replacing = null)
    {
        if (!CanAttach) return;
        var dialog = new OpenFileDialog
        {
            Title = replacing == null ? "添加日程附件" : "替换日程附件",
            CheckFileExists = true, Multiselect = replacing == null,
            Filter = "所有文件|*.*", AddToRecent = false, DereferenceLinks = false
        };
        if (dialog.ShowDialog(this) == true && CanAttach) await AttachFilesAsync(dialog.FileNames, replacing);
    }

    internal async Task AttachFilesAsync(string[] paths, EventFile? replacing = null)
    {
        if (!CanAttach || paths.Length == 0 || replacing != null && paths.Length != 1) return;
        var files = (attachments?.Items ?? []).ToList();
        var source = baseline;
        var snapshot = attachments;
        int index = replacing == null ? -1 : files.IndexOf(replacing);
        if (replacing != null && index < 0) return;
        if (files.Count + paths.Length - (replacing == null ? 0 : 1) > EventFiles.Limit)
        { Notice("一条日程最多可保留 20 个附件。"); return; }
        choosingFiles = true;
        AddFile.IsEnabled = false;
        Save.IsEnabled = false;
        try
        {
            long total = files.Where(f => f != replacing).Sum(f => f.Size ?? 0);
            foreach (var path in paths)
            {
                var name = Path.GetFileName(path);
                if (!EventFile.ValidName(name)) throw new InvalidDataException();
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (file.Length is <= 0 or >= EventFiles.MaxBytes || (total += file.Length) >= EventFiles.MaxBytes)
                    throw new InvalidDataException();
                var bytes = new byte[file.Length];
                await file.ReadExactlyAsync(bytes, fileLifetime.Token);
                var upload = EventFile.Upload(name, bytes, replace: replacing);
                if (index < 0) files.Add(upload);
                else files[index] = upload;
            }
            if (closing || suspended || !editing || baseline != source || attachments != snapshot ||
                fileLifetime.IsCancellationRequested) return;
            if (session?.Local != true && !EventFiles.CanStage(baseline.Files, files))
            {
                Notice("替换时要先核对新附件，当前空间不足。请分两次移除旧附件并添加新附件。");
                return;
            }
            attachments = EventFiles.From(files);
            Notice("");
            RenderFiles();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or
            NotSupportedException or InvalidDataException or ChangeRejected)
        {
            Notice("未添加文件。请选择可读取、文件名有效且非空的文件，日程和附件合计须小于 20 MB。");
        }
        finally
        {
            choosingFiles = false;
            AddFile.IsEnabled = (attachments?.Items.Count ?? 0) < EventFiles.Limit;
            if (!fileLifetime.IsCancellationRequested) Change();
        }
    }

    internal void RemoveAttachment(EventFile file)
    {
        if (!CanAttach || attachments == null || !attachments.Items.Contains(file)) return;
        attachments = EventFiles.From(attachments.Items.Where(f => f != file));
        RenderFiles();
        Change();
    }

    private static string ByteSize(long? bytes) => bytes switch
    {
        null => "链接", < 1024 => $"{bytes} 字节", < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes / 1048576d:0.#} MB"
    };

    private void RenderFiles()
    {
        FileDetails.Children.Clear();
        FileItems.Children.Clear();
        var files = attachments?.Items ?? [];
        FileTotal.Text = files.Count > 0 ? $"{files.Count} 个 · {ByteSize(files.Sum(f => f.Size ?? 0))}" : "";
        AddFile.IsEnabled = files.Count < EventFiles.Limit;
        FilesCard.Visibility = Visible(!editing && files.Count > 0);
        var target = editing ? FileItems : FileDetails;
        foreach (var file in files)
        {
            if (target.Children.Count > 0) target.Children.Add(new Border { Style = (Style)FindResource("Line") });
            target.Children.Add(FileRow(file));
        }
        if (editing && files.Count > 0) target.Children.Add(new Border { Style = (Style)FindResource("Line") });
    }

    private FrameworkElement FileRow(EventFile file)
    {
        bool link = file.Kind == EventFileKind.Link;
        bool image = file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        bool preview = !link && (image || file.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase));
        var root = new StackPanel { Tag = file };
        var row = new DockPanel { MinHeight = 56 };
        var icon = AppMenu.Symbol(link ? "\uE71B" : image ? "\uEB9F" : "\uE8A5", 20);
        icon.SetResourceReference(ForegroundProperty, "CalendarAction");
        icon.Margin = new(0, 0, 12, 0);
        icon.Width = 28;
        icon.TextAlignment = TextAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        var view = new ContentControl { Visibility = Visibility.Collapsed };
        var menu = new AppMenu();
        bool reading = false;
        async Task Read(bool show)
        {
            if (reading || suspended || closing || fileLifetime.IsCancellationRequested ||
                attachments?.Items.Contains(file) != true) return;
            if (show && view.Visibility == Visibility.Visible)
            {
                view.Visibility = Visibility.Collapsed;
                view.Content = null;
                return;
            }
            bool Here() => !closing && !suspended && !fileLifetime.IsCancellationRequested && root.Parent != null &&
                attachments?.Items.Contains(file) == true;
            reading = true;
            try
            {
                if (link)
                {
                    if (file.Link == null || !SafeUrl(file.Link, out var url)) throw new InvalidDataException();
                    Process.Start(new ProcessStartInfo(url!.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                    return;
                }
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Interaction, fileLifetime.Token);
                var bytes = file.Kind is EventFileKind.Upload or EventFileKind.Inline ? file.Bytes() :
                    session == null ? BrowseFile != null && appointment != null && !isSubscription
                        ? await BrowseFile(appointment.Id, file, stop.Token) : throw new ChangeRejected("READ_ONLY") :
                    await session.GetEventFileAsync(original.ItemId, original.ExpectedRevision, file, stop.Token);
                if (!Here() || stop.IsCancellationRequested) return;
                if (show && NotesPhoto.CloudSupported(bytes))
                {
                    var photo = NotesPhoto.View(bytes, true, true);
                    AutomationProperties.SetName(photo, "日程图片 · " + file.Name);
                    photo.MaxWidth = 324;
                    photo.MaxHeight = 220;
                    view.Content = photo;
                }
                else if (show && !image)
                {
                    var sample = new UTF8Encoding(false, true).GetString(bytes);
                    view.Content = new TextBox { Text = sample.Length > 32768 ? sample[..32768] + "…" : sample,
                        MaxHeight = 174, FontSize = 14, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                        Background = Brushes.Transparent, BorderThickness = new(0), Foreground = (Brush)FindResource("MacText"),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(38, 0, 0, 10) };
                }
                else
                {
                    var save = new SaveFileDialog { FileName = file.Name, Title = "另存日程附件", Filter = "所有文件|*.*",
                        OverwritePrompt = true, AddToRecent = false };
                    if (save.ShowDialog(this) == true && Here()) await File.WriteAllBytesAsync(save.FileName, bytes);
                    return;
                }
                view.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (Here()) Notice(ex switch
                {
                    DecoderFallbackException => "无法按 UTF-8 预览。可用另存为保留原始文件。",
                    ChangeRejected { Code: "READ_ONLY" } => "此来源未提供可核实的附件下载地址。",
                    ChangeRejected { Code: "CONFLICT" } => "原日程或附件已经更新，请重新打开后再试。",
                    _ => "未能打开或保存附件。请核对网络、账户和文件位置。"
                });
            }
            finally { reading = false; }
        }
        Button ActionButton(string glyph, string label, Action click)
        {
            var button = new Button { Style = (Style)FindResource("Round"), Content = glyph,
                Background = (Brush)FindResource("RemClock"), Foreground = (Brush)FindResource("MacText"),
                Width = 31, Height = 31, FontSize = 14, Margin = new(7, 0, 0, 0), ToolTip = label };
            AutomationProperties.SetName(button, label + " · " + file.Name);
            button.Click += (_, _) => click();
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            return button;
        }
        if (editing)
        {
            ActionButton("\uE711", "移除附件", () => RemoveAttachment(file));
            ActionButton("\uE8AB", "替换附件", async () => await ChooseFilesAsync(file));
        }
        if (!link) ActionButton("\uE896", "另存为", async () => await Read(false));
        if (preview) menu.Add("预览", "\uE7B3", async () => await Read(true));
        menu.Add(link ? "打开链接" : "另存为…", link ? "\uE71B" : "\uE896", async () => await Read(false));
        if (editing)
        {
            menu.Divide();
            menu.Add("替换附件…", "\uE8AB", async () => await ChooseFilesAsync(file));
            menu.Add("移除附件", "\uE74D", () => RemoveAttachment(file), destructive: true);
        }
        root.ContextMenu = menu;
        root.Unloaded += (_, _) => menu.IsOpen = false;
        var caption = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = file.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 15 };
        title.SetResourceReference(ForegroundProperty, "MacText");
        caption.Children.Add(title);
        var hint = new TextBlock { Text = link ? new Uri(file.Link!).IdnHost : ByteSize(file.Size),
            FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        hint.SetResourceReference(ForegroundProperty, "MacMuted");
        caption.Children.Add(hint);
        var open = new Button { Style = (Style)FindResource("Block"), Content = caption, Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = link ? file.Link : file.Name };
        open.Click += async (_, _) => await Read(preview);
        AutomationProperties.SetName(open, (link ? "打开链接" : preview ? "预览" : "另存") + " · " + file.Name);
        row.Children.Add(open);
        root.Children.Add(row);
        root.Children.Add(view);
        return root;
    }
}
