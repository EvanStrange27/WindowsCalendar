using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public partial class TaskCard
{
    private Todo? inline;
    private TextBox? notesBox;
    private string notes = "";
    private bool saving, focusNotes;
    private int caret;
    private string? outlookNote;
    internal Func<Todo, Task<string?>>? ReadOutlookNote { get; set; }
    internal Func<Todo, string, Task<bool>>? SaveDemoNote { get; set; }
    internal bool NoteChanged => inline != null && (book.Demo || inline.IsReminder) && notes.ReplaceLineEndings("\n") != (inline.Notes ?? "").ReplaceLineEndings("\n");
    internal bool IsExpanded(string id) => inline?.Id == id;

    private void RememberFocus()
    {
        if (notesBox?.IsKeyboardFocusWithin == true && !state.Privacy && !state.Paused)
        {
            caret = notesBox.CaretIndex;
            focusNotes = true;
        }
        notesBox = null;
    }

    private void RestoreFocus(FrameworkElement row)
    {
        if (!focusNotes || notesBox is not { } box) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (notesBox != box || !box.IsLoaded || state.Privacy || state.Paused && !book.Demo) return;
            focusNotes = false;
            box.Focus();
            box.CaretIndex = Math.Clamp(caret, 0, box.Text.Length);
            row.BringIntoView();
        });
    }

    internal bool CloseInline()
    {
        if (saving) return false;
        if (NoteChanged && MessageBox.Show("这条提醒事项有尚未保存的备注。要放弃更改吗？",
            "待办", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            notesBox?.Focus();
            return false;
        }
        ResetInline();
        return true;
    }

    private void ResetInline()
    {
        inline = null;
        notes = "";
        focusNotes = false;
        notesBox = null;
        outlookNote = null;
    }

    private async void ToggleInline(Todo task, ReminderItem? item)
    {
        bool closing = inline?.Id == task.Id;
        if (state.Privacy || !book.Demo && state.Paused || !CloseInline()) return;
        if (!closing)
        {
            inline = task;
            notes = task.Notes ?? "";
            caret = notes.Length;
            focusNotes = true;
        }
        Render();
        if (!closing && !task.IsReminder && !book.Demo && ReadOutlookNote is { } read && accounts?.CanOpenTasks == true)
        {
            var text = await read(task);
            if (inline == task && !state.Privacy && !state.Paused)
            {
                outlookNote = text;
                if (notesBox != null) notesBox.Text = text ?? "暂时无法读取备注";
            }
        }
    }

    private void OpenTool(Todo task, ReminderItem? item, string? field)
    {
        if (state.Privacy || !book.Demo && state.Paused || !CloseInline()) return;
        Render();
        if (item != null) accounts?.ReminderUI?.Open(item, field);
        else Edit?.Invoke(new(Id: task.Id, Revision: task.Revision, Command: field == "date" ? ItemCommand.Due : ItemCommand.Details,
            PickDate: field == "date"));
    }

    private async Task SaveInlineAsync(ReminderItem? item)
    {
        if (inline is not { } task || saving || !NoteChanged || state.Privacy || !book.Demo && state.Paused) return;
        if (item != null && task.ReminderVersion != item.Version)
        {
            MessageBox.Show("提醒事项已在其他位置修改。请先复制当前备注，再重新打开核对。", "待办");
            return;
        }
        saving = true;
        if (notesBox != null) notesBox.IsReadOnly = true;
        try
        {
            var done = item != null && accounts?.ReminderUI is { } ui ? await ui.SaveNotesAsync(item, notes)
                : book.Demo && SaveDemoNote != null && await SaveDemoNote(task, notes);
            if (done) ResetInline();
        }
        finally { saving = false; Render(); }
    }

    private void InlineBody(StackPanel body, Todo task, ReminderItem? item, string source)
    {
        bool outlook = !book.Demo && !task.IsReminder;
        bool small = !full && state.TaskSize == TaskCardSize.Medium;
        bool cloud = item != null && accounts?.Reminders?.Target(item.SourceId)?.Account.Batch?.Backend == "cloudkit";
        bool canEdit = book.Demo || item != null && accounts?.ReminderUI?.CanEdit(item) == true;
        bool conflict = task.ReminderVersion != inline!.ReminderVersion || task.Revision != inline.Revision;
        if (!NoteChanged && !saving && conflict)
        {
            inline = task;
            notes = task.Notes ?? "";
            conflict = false;
        }
        var secondary = (Brush)Resources["Secondary"];
        var blue = (Brush)Resources["DayAccent"];
        var box = notesBox = new TextBox
        {
            Text = outlook ? outlookNote ?? (accounts?.CanOpenTasks == true ? "正在读取备注…" : "请连接清单以读取备注") : notes,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 22,
            MaxHeight = full ? 300 : small ? 39 : 135, IsReadOnly = !canEdit || conflict || saving,
            MaxLength = 4096, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent,
            BorderThickness = new(0), Padding = new(0), FontSize = full ? 15 : 13.5, Foreground = secondary,
            CaretBrush = blue
        };
        AutomationProperties.SetName(box, "备注");
        var field = new Grid { Margin = new(1, -1, 0, 0) };
        field.Children.Add(box);
        var placeholder = new TextBlock { Foreground = secondary, Text = "备注", Margin = new(2, 1, 0, 0), IsHitTestVisible = false };
        field.Children.Add(placeholder);
        body.Children.Add(field);
        if (ListStyle)
            body.Children.Add(new TextBlock { Text = source, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = secondary,
                FontSize = full ? 14 : 13, Margin = new(3, 1, 0, 3) });
        if (conflict) body.Children.Add(new TextBlock { Text = "原项目已变化，请复制备注后重新打开。", Foreground = Palette.Color("#FF453A"), FontSize = 12 });
        var bar = new DockPanel { Margin = new(1, 4, 0, 2) };
        var rail = new StackPanel { Orientation = Orientation.Horizontal };
        var scroll = new ScrollViewer { Content = rail, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, PanningMode = PanningMode.HorizontalOnly };
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if (scroll.ScrollableWidth <= 0) return;
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - Math.Sign(e.Delta) * 72);
            e.Handled = true;
        };
        Button Tool(string title, string symbol, Action click, bool active = false, bool enabled = true)
        {
            var button = new Button { Style = (Style)FindResource("Tool"), ToolTip = title, IsEnabled = enabled,
                Content = symbol switch
                {
                    "alarm" => new AlarmIcon { Width = 18, Height = 18 },
                    "#" => new TextBlock { Text = "#", FontFamily = new FontFamily("Segoe UI"), FontSize = 17 },
                    _ => AppMenu.Symbol(symbol, 16)
                } };
            if (active) button.Foreground = blue;
            AutomationProperties.SetName(button, title);
            ToolTipService.SetShowOnDisabled(button, true);
            button.Click += (_, _) => click();
            return button;
        }
        var save = Tool("保存备注 · Ctrl+Enter", "\uE73E", async () => await SaveInlineAsync(item), true);
        DockPanel.SetDock(save, Dock.Right);
        bar.Children.Add(save);
        var cancel = Tool("放弃备注 · Esc", "\uE711", () => { if (!saving) { ResetInline(); Render(); } });
        DockPanel.SetDock(cancel, Dock.Right);
        bar.Children.Add(cancel);
        void Changed()
        {
            placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            save.Visibility = cancel.Visibility = NoteChanged ? Visibility.Visible : Visibility.Collapsed;
            save.IsEnabled = canEdit && !conflict && !saving;
            cancel.IsEnabled = !saving;
        }
        box.TextChanged += (_, _) => { if (!outlook && box == notesBox) notes = box.Text.ReplaceLineEndings("\n"); Changed(); };
        box.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape && !saving) { e.Handled = true; ResetInline(); Render(); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                await SaveInlineAsync(item);
            }
        };
        Changed();
        void Open(string key) => OpenTool(task, item, key);
        var date = Tool("日期", "\uE787", () => Open("date"), task.DueDate != null,
            (canEdit && item?.CanSchedule != false || outlook && accounts?.CanOpenTasks == true) && !saving);
        if (task.DueDate is { } due)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(3, 0, 3, 0) };
            label.Children.Add(AppMenu.Symbol("\uE787", 14));
            label.Children.Add(new TextBlock { Text = due.ToString(" M/d/yy"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            date.Content = label;
        }
        rail.Children.Add(date);
        rail.Children.Add(Tool("时间", "\uE823", () => Open("time"), task.RemindAt != null, canEdit || outlook && accounts?.CanOpenTasks == true));
        if (cloud)
        {
            rail.Children.Add(Tool("紧急", "alarm", () => Open("urgent"), task.Urgent == true, canEdit && item!.CanUrgent));
            rail.Children.Add(Tool("重复", "\uE8EE", () => Open("repeat"), item!.Recurring, canEdit && !task.Completed && item.CanSchedule));
            rail.Children.Add(Tool("位置", "\uE774", () => Open("place"), item.Location != null, canEdit && item.CanLocation));
            rail.Children.Add(Tool("标签", "#", () => Open("tags"), item.Tags.Length > 0, canEdit && item.CanTags));
            rail.Children.Add(Tool("旗标", "\uE7C1", () => Open("flag"), item.Flagged == true, canEdit && item.Flagged != null));
            rail.Children.Add(Tool("添加图像", "\uE722", () => Open("image"), item.ImageCount != 0, canEdit));
        }
        else rail.Children.Add(Tool("优先级", "\uE7BA", () => Open("priority"), task.Priority == TaskPriority.High, canEdit || outlook && accounts?.CanOpenTasks == true));
        bar.Children.Add(scroll);
        body.Children.Add(bar);
    }
}
