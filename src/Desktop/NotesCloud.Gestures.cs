using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private const string CloudDragFormat = "WindowsCalendar.CloudNotes";
    private CloudNote? cloudDragged;

    private void ConfigureCloudGestures()
    {
        static NoteRow? Row(ListBox list, object source) =>
            ItemsControl.ContainerFromElement(list, source as DependencyObject) is ListBoxItem { DataContext: NoteRow row }
                ? row : null;

        // ListBoxItem would otherwise select on right-button down and start a read.
        CloudList.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (Row(CloudList, e.OriginalSource) != null) e.Handled = true;
        };
        CloudList.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(CloudList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
            e.Handled = true;
            ShowCloudMenu(item, true);
        };
        CloudList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) ||
                CloudList.SelectedIndex < 0 ||
                CloudList.ItemContainerGenerator.ContainerFromIndex(CloudList.SelectedIndex) is not ListBoxItem item) return;
            e.Handled = true;
            ShowCloudMenu(item, false);
        };

        Point start = default;
        string? pressed = null;
        CloudList.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(CloudList);
            pressed = Row(CloudList, e.OriginalSource)?.Id;
        };
        CloudList.PreviewMouseLeftButtonUp += (_, _) => pressed = null;
        CloudList.PreviewMouseMove += (_, e) =>
        {
            if (pressed == null || e.LeftButton != MouseButtonState.Pressed || cloudDragged != null ||
                cloudNote is not { CanRelocate: true } note || pressed != note.Id || CloudList.SelectedValue as string != pressed ||
                !CloudAvailable) return;
            var delta = e.GetPosition(CloudList) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressed = null;
            CancelCloudRefresh();
            cloudDragged = note;
            // No title, account, identifier or text is transferred to other apps.
            try { DragDrop.DoDragDrop(CloudList, new DataObject(CloudDragFormat, "1"), DragDropEffects.Move); }
            catch (System.Runtime.InteropServices.ExternalException) { CloudStatus.Text = "无法拖动。请使用“移至文件夹”。"; }
            finally { cloudDragged = null; ResumeCloudSync(); }
        };
    }

    internal AppMenu? ShowCloudMenu(ListBoxItem target, bool mouse)
    {
        if (target.DataContext is not NoteRow row || CloudRowMenu(row.Id) is not { } menu) return null;
        CancelCloudRefresh();
        menu.PlacementTarget = target;
        menu.Placement = mouse ? PlacementMode.MousePoint : PlacementMode.Bottom;
        cloudMenu = menu;
        // An unopened row gets a temporary outline without selecting it or reading its body.
        target.Tag = "MenuTarget";
        // WPF restores keyboard focus as the popup closes. An offscreen focus owner
        // must not pull a mouse-opened menu back to a previously selected note.
        void KeepPosition(object sender, RequestBringIntoViewEventArgs e)
        {
            if (e.TargetObject is ListBoxItem) e.Handled = true;
        }
        if (mouse) CloudList.RequestBringIntoView += KeepPosition;
        var open = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(ContextMenu.IsOpenProperty, typeof(AppMenu));
        void OnOpenChanged(object? sender, EventArgs args)
        {
            if (menu.IsOpen) return;
            open.RemoveValueChanged(menu, OnOpenChanged);
            target.ClearValue(TagProperty);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (mouse) CloudList.RequestBringIntoView -= KeepPosition;
                if (cloudMenu == menu) cloudMenu = null;
                ResumeCloudSync();
            });
        }
        open.AddValueChanged(menu, OnOpenChanged);
        menu.IsOpen = true;
        return menu;
    }

    internal AppMenu? CloudRowMenu(string id)
    {
        if (!CloudVisible || !CanBrowse || CloudBusy ||
            cloudRows.Find(n => n.Id == id) is not { } row) return null;
        var menu = new AppMenu();
        var account = cloudAccount;
        var owner = cloudId;
        var selected = cloudNote;
        bool Current() => CloudVisible && CanBrowse && cloudAccount == account && cloudId == owner &&
            ReferenceEquals(selected, cloudNote) && !CloudBusy;
        if (row.Locked) menu.Add("已锁定，请在原设备查看", "\uE72E", enabled: false);
        else if (selected?.Id != id)
        {
            // A context click on an unopened row must not fetch its body.
            menu.Add("打开备忘录", "\uE8A5", async () => { if (Current()) await SelectCloudNoteAsync(id); });
            if (archive != null && owner != null && account != null && cloudSync != null &&
                row is { Trash: false, IsPrivate: true, Revision: not null } &&
                cloudFolders.FirstOrDefault(f => f.Trash) is { } trash)
            {
                menu.Divide();
                menu.Add("移至最近删除", "\uE74D", async () =>
                {
                    // Use the catalog revision only as a precondition. The
                    // worker still has to inspect the full original before moving.
                    if (!Current() || !cloudRows.Contains(row) || !cloudFolders.Contains(trash) ||
                        !CloudAvailable || !StageInput()) return;
                    try
                    {
                        CancelCloudRefresh();
                        var original = Snapshot()?.Opened.FirstOrDefault(n => n.Id == id) ?? row with { Version = row.Revision };
                        archive.Enqueue(owner, "trash", original, trash.Id, original.Title, original.Body ?? "", null);
                        LoadPreview();
                        await cloudSync.DrainAsync(account, owner);
                    }
                    catch (Exception ex) when (App.IsStorageError(ex)) { StorageFailure(); }
                }, destructive: true);
            }
        }
        else
        {
            menu.Add("专注模式", "\uE740", () => { if (Current()) FocusEditor(true); });
            if (archive == null) menu.Add("拷贝文字到本机", "\uE8C8", () => { if (Current()) CopyCloudNote(); }, CloudCopy.IsEnabled);
            var move = menu.Add(selected.Trash ? "恢复到文件夹" : "移至文件夹", "\uE8DE", enabled: CloudMove.IsEnabled);
            var directory = cloudFolders.ToDictionary(f => f.Id);
            foreach (var folder in CloudDestinations(false))
            {
                var target = new MenuItem { Header = NotesCloudText.FolderPath(folder, directory), Icon = AppMenu.Symbol("\uE8B7") };
                target.Click += async (_, _) => { if (Current()) await TransferCloudNoteAsync(folder); };
                move.Items.Add(target);
            }
            if (!selected.Trash)
            {
                menu.Divide();
                menu.Add("移至最近删除", "\uE74D", async () =>
                {
                    if (Current()) await WriteCloudAsync("trash");
                }, CloudTrash.IsEnabled, destructive: true);
            }
        }
        return menu;
    }

    private bool CanTransferCloudNote(CloudFolder folder) =>
        CloudAvailable && cloudNote is { CanRelocate: true } selected &&
        selected.Folder != folder.Id && cloudFolders.Contains(folder) &&
        (folder.Trash ? CloudTrash.IsEnabled : CloudMove.IsEnabled);

    internal Task TransferCloudNoteAsync(CloudFolder folder)
    {
        if (!CanTransferCloudNote(folder)) return Task.CompletedTask;
        return folder.Trash ? WriteCloudAsync("trash") :
            WriteCloudAsync(cloudNote!.Trash ? "restore" : "move", folder.Id);
    }

    private void CloudFolderDrop(Button target, CloudFolder folder)
    {
        target.AllowDrop = true;
        var account = cloudAccount;
        var owner = cloudId;
        bool Accept(DragEventArgs e) => cloudDragged != null && ReferenceEquals(cloudDragged, cloudNote) &&
            cloudAccount == account && cloudId == owner && CanTransferCloudNote(folder) &&
            e.Data.GetDataPresent(CloudDragFormat, false);
        void Reset()
        {
            if (cloudFolder == folder.Id) target.SetResourceReference(BackgroundProperty, "NotesFolderSelection");
            else target.ClearValue(BackgroundProperty);
        }
        target.DragOver += (_, e) =>
        {
            e.Effects = Accept(e) ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Move) target.SetResourceReference(BackgroundProperty, "NotesSelected");
            e.Handled = true;
        };
        target.DragLeave += (_, _) => Reset();
        target.Drop += async (_, e) =>
        {
            Reset();
            e.Handled = true;
            if (!Accept(e)) { e.Effects = DragDropEffects.None; return; }
            e.Effects = DragDropEffects.Move;
            await TransferCloudNoteAsync(folder);
        };
    }
}
