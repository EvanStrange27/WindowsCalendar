using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderActions
{
    private readonly ReminderManager manager;
    private readonly SemaphoreSlim changes;
    private readonly Func<CancellationToken> interaction;
    private readonly Func<string, CancellationToken, Task<bool>> waitForUndo;
    private readonly Action redraw;
    private readonly Func<bool> isDark;
    private ReminderEditor? editor;
    private ContextMenu? popup;
    private Window? sectionWindow;
    private bool suspended;
    internal string? Pending { get; private set; }

    internal ReminderActions(ReminderManager manager, SemaphoreSlim changes, Func<CancellationToken> interaction,
        Func<string, CancellationToken, Task<bool>> waitForUndo, Action redraw, Func<bool>? isDark = null)
    {
        this.manager = manager;
        this.changes = changes;
        this.interaction = interaction;
        this.waitForUndo = waitForUndo;
        this.redraw = redraw;
        this.isDark = isDark ?? (() => Palette.SystemDark);
        manager.Changed += () =>
        {
            if (manager.Active && !suspended) editor?.CheckSource();
        };
    }

    internal bool CanAcceptSeed => editor == null && CanCreate;
    internal bool CanCreate => manager.Targets.Any(t => t.Writable);
    internal bool CanEdit(ReminderItem item) => manager.Active && item.Editable &&
        manager.Target(item.SourceId)?.Writable == true && Pending == null;

    internal void SetActive(bool enabled)
    {
        if (!enabled)
        {
            clip = null;
            if (popup != null) popup.IsOpen = false;
            sectionWindow?.Close();
            editor?.Suspend();
            suspended = true;
        }
        else if (suspended)
        {
            suspended = false;
            editor?.Show();
        }
    }

    internal bool CanExit()
    {
        if (editor == null) return true;
        if (editor.SavingChanges || !editor.IsVisible && editor.Dirty)
        {
            MessageBox.Show("提醒事项有尚未保存的更改，请恢复读取后先检查详情。", "WindowsCalendar");
            return false;
        }
        editor.Close();
        return editor == null;
    }

    internal void Open(ReminderItem item, string? field = null)
    {
        if (!manager.Active || manager.Item(item.Id) is not { } latest ||
            manager.Target(latest.SourceId) is not { } list) return;
        Show(list, latest, field);
    }

    internal bool OpenDraft(ReminderItem item, string? field, string title, string notes)
    {
        if (editor != null) { editor.Activate(); return false; }
        if (suspended || manager.Item(item.Id) is not { } latest || latest.Version != item.Version ||
            latest.SourceId != item.SourceId || !CanEdit(latest) || manager.Target(item.SourceId) is not { } list)
            return false;
        Show(list, latest, field, draft: (title, notes));
        return editor != null;
    }

    private void Show(ReminderTarget target, ReminderItem? item, string? field = null, TaskFilter filter = TaskFilter.All,
        ReminderItem? copy = null, ReminderSeed? seed = null, (string Title, string Notes)? draft = null)
    {
        if (!manager.Active || suspended) return;
        if (editor != null)
        {
            editor.WindowState = WindowState.Normal;
            editor.Activate();
            return;
        }
        if (item == null && !target.Writable) return;
        var window = new ReminderEditor(manager, target, item, WriteAsync, filter, copy, isDark());
        if (seed != null) window.Prefill(seed);
        if (draft is { } text)
        {
            // Keep the server version and original fields as the edit baseline.
            window.TitleInput.Text = text.Title;
            window.NotesInput.Text = text.Notes;
        }
        editor = window;
        window.Closed += (_, _) => editor = null;
        window.Show();
        window.Activate();
        if (field != null) window.Dispatcher.BeginInvoke(() => { if (window.IsVisible) window.FocusOn(field); });
    }

    private void DisplayMenu(ContextMenu menu, FrameworkElement? host)
    {
        if (!manager.Active || suspended) return;
        if (popup != null) popup.IsOpen = false;
        popup = menu;
        menu.PlacementTarget = host;
        menu.Placement = host == null ? PlacementMode.MousePoint : PlacementMode.Bottom;
        menu.Closed += (_, _) => { if (popup == menu) popup = null; };
        menu.IsOpen = true;
    }

    internal void Create(FrameworkElement? host, string? selected, TaskFilter filter, Action? outlook, ReminderSeed? seed = null)
    {
        var choices = manager.Targets.Where(t => t.Writable).ToArray();
        if (choices.Length == 0) { outlook?.Invoke(); return; }
        if (selected != null && choices.FirstOrDefault(t => t.List.Id == selected) is { } target)
        {
            if (!CanPaste(target))
            {
                Show(target, null, filter: filter, seed: seed);
                return;
            }
            choices = [target];
            outlook = null;
        }
        if (outlook == null && choices.Length == 1 && clip == null) { Show(choices[0], null, filter: filter, seed: seed); return; }
        var menu = new AppMenu { FontSize = 14, FontFamily = WidgetFonts.Text };
        if (outlook != null)
        {
            var tasks = new MenuItem { Header = "新建 Outlook 待办", MinHeight = 32 };
            tasks.Click += (_, _) => { if (manager.Active) outlook(); };
            menu.Items.Add(tasks);
            menu.Items.Add(new Separator());
        }
        var header = new MenuItem { Header = "新建提醒事项", IsEnabled = false };
        menu.Items.Add(header);
        foreach (var choice in choices)
        {
            var entry = new MenuItem { Header = choice.Label, MinHeight = 32 };
            entry.Click += (_, _) => Show(choice, null, filter: filter, seed: seed);
            menu.Items.Add(entry);
        }
        foreach (var choice in choices.Where(c => seed == null && CanPaste(c)))
        {
            var paste = new MenuItem { Header = "粘贴到 " + choice.Label, MinHeight = 32 };
            paste.Click += (_, _) => Paste(choice);
            menu.Items.Add(paste);
        }
        DisplayMenu(menu, host);
    }

    internal void Complete(ReminderItem item) => Change(item, new() { ["completed"] = !item.Completed });

    private void Change(ReminderItem item, Dictionary<string, object?> patch) =>
        Quick(item, ReminderChange.Edit(item, patch));

    private async Task<ReminderBatch> WriteAsync(ReminderChange change, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, interaction());
        await changes.WaitAsync(linked.Token);
        try { return await manager.SaveAsync(change, linked.Token); }
        finally { changes.Release(); }
    }

    private async void Quick(ReminderItem item, ReminderChange change)
    {
        if (!CanEdit(item) || Pending != null || suspended) return;
        if (editor != null) { editor.Activate(); return; }
        var token = interaction();
        Pending = item.Id;
        await Dispatcher.Yield(DispatcherPriority.Background);
        try
        {
            token.ThrowIfCancellationRequested();
            if (change.Action == "delete")
            {
                var label = manager.Target(item.SourceId)?.Label + "  ·  " + item.Title;
                if (MessageBox.Show($"从 iCloud 删除「{label}」？", "提醒事项", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes ||
                    token.IsCancellationRequested || !await waitForUndo(label, token)) return;
            }
            redraw();
            await WriteAsync(change, token);
        }
        catch (OperationCanceledException) { }
        catch (ReminderException e)
        {
            if (!token.IsCancellationRequested && manager.Active)
                MessageBox.Show(ReminderInfo.Message(e.Code), "iCloud 提醒事项");
        }
        finally
        {
            Pending = null;
            if (manager.Active) redraw();
        }
    }
}
