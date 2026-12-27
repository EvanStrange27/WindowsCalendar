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
    private TextBox? notesBox, titleBox;
    private string notes = "", title = "";
    private bool saving, focusNotes, focusTitle;
    private int caret, selectionLength;
    private string? outlookNote;
    internal Func<Todo, Task<string?>>? ReadOutlookNote { get; set; }
    internal Func<Todo, string, Task<bool>>? SaveDemoNote { get; set; }
    internal bool NoteChanged => inline != null && (book.Demo || inline.IsReminder) &&
        (title != inline.Title || notes.ReplaceLineEndings("\n") != (inline.Notes ?? "").ReplaceLineEndings("\n"));
    internal bool IsExpanded(string id) => inline?.Id == id;

    private void RememberFocus()
    {
        var current = titleBox?.IsKeyboardFocusWithin == true ? titleBox : notesBox;
        if (current?.IsKeyboardFocusWithin == true && !state.Privacy && (!state.Paused || book.Demo))
        {
            caret = current.SelectionStart;
            selectionLength = current.SelectionLength;
            focusTitle = current == titleBox;
            focusNotes = !focusTitle;
        }
        notesBox = titleBox = null;
    }

    private void RestoreFocus(FrameworkElement row)
    {
        if ((!focusNotes && !focusTitle) || (focusTitle ? titleBox : notesBox) is not { } box) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (box != notesBox && box != titleBox || !box.IsLoaded || state.Privacy || state.Paused && !book.Demo) return;
            focusNotes = focusTitle = false;
            box.Focus();
            int start = Math.Clamp(caret, 0, box.Text.Length);
            box.Select(start, Math.Clamp(selectionLength, 0, box.Text.Length - start));
            row.BringIntoView();
        });
    }

    internal bool CloseInline()
    {
        if (saving) return false;
        if (NoteChanged && MessageBox.Show("这条提醒事项有尚未保存的内容。要放弃更改吗？",
            "待办", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            (titleBox ?? notesBox)?.Focus();
            return false;
        }
        ResetInline();
        return true;
    }

    private void ResetInline()
    {
        inline = null;
        notes = title = "";
        focusNotes = focusTitle = false;
        selectionLength = 0;
        notesBox = titleBox = null;
        outlookNote = null;
    }

    private async void ToggleInline(Todo task, ReminderItem? item)
    {
        bool closing = inline?.Id == task.Id;
        if (state.Privacy || !book.Demo && state.Paused || !CloseInline()) return;
        if (!closing)
        {
            inline = task;
            title = task.Title;
            notes = task.Notes ?? "";
            focusTitle = full && (book.Demo || item?.Editable == true);
            focusNotes = !focusTitle;
            caret = focusTitle ? title.Length : notes.Length;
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
        if (saving || state.Privacy || !book.Demo && state.Paused) return;
        if (full && item != null && NoteChanged)
        {
            if (inline?.ReminderVersion == item.Version && inline.SourceId == item.SourceId &&
                inline.Id == item.Id && accounts?.ReminderUI?.OpenDraft(item, field, title, notes) == true)
            {
                ResetInline();
                Render();
            }
            return;
        }
        if (!CloseInline()) return;
        Render();
        if (item != null) accounts?.ReminderUI?.Open(item, field);
        else Edit?.Invoke(new(Id: task.Id, Revision: task.Revision, Command: field == "date" ? ItemCommand.Due : ItemCommand.Details,
            PickDate: field == "date"));
    }

    internal async void SaveDraft()
    {
        if (inline is { } task && notesBox is { IsReadOnly: false })
            await SaveInlineAsync(task.IsReminder ? accounts?.Reminders?.Item(task.Id) : null);
    }

    private async Task SaveInlineAsync(ReminderItem? item)
    {
        if (inline is not { } task || saving || !NoteChanged || state.Privacy || !book.Demo && state.Paused) return;
        if (title != task.Title && (string.IsNullOrWhiteSpace(title) || title.Length > 256 || title.Any(char.IsControl)))
        {
            titleBox?.Focus();
            return;
        }
        if (item != null && (task.ReminderVersion != item.Version || item.SourceId != task.SourceId))
        {
            MessageBox.Show("提醒事项已在其他位置修改。请先复制当前内容，再重新打开核对。", "待办");
            return;
        }
        saving = true;
        if (notesBox != null) notesBox.IsReadOnly = true;
        if (titleBox != null) titleBox.IsReadOnly = true;
        try
        {
            var done = item != null && accounts?.ReminderUI is { } ui ? await ui.SaveTextAsync(item, title, notes)
                : book.Demo && SaveDemoNote != null && await SaveDemoNote(task with
                    { Title = title == task.Title ? title : title.Trim() }, notes);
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
            title = task.Title;
            notes = task.Notes ?? "";
            conflict = false;
        }
        var secondary = (Brush)Resources["Secondary"];
        var blue = (Brush)Resources["DayAccent"];
        if (full && !outlook)
        {
            var heading = titleBox = new TextBox
            {
                Text = title, IsReadOnly = !canEdit || conflict || saving, MaxLength = 256, TextWrapping = TextWrapping.Wrap,
                Background = Brushes.Transparent, Foreground = Foreground, BorderThickness = new(0), Padding = new(0),
                FontSize = 15, CaretBrush = blue, Margin = new(1, 6, 2, 2), MinHeight = 24,
                ToolTip = "编辑标题，按 Enter 转到备注，Ctrl+Enter 保存"
            };
            AutomationProperties.SetName(heading, "标题");
            body.Children.Add(heading);
        }
        var box = notesBox = new TextBox
        {
            Text = outlook ? outlookNote ?? (accounts?.CanOpenTasks == true ? "正在读取备注…" : "请连接清单以读取备注") : notes,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 22,
            MaxHeight = full ? 300 : small ? 39 : 135, IsReadOnly = !canEdit || conflict || saving,
            MaxLength = 4096, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent,
            BorderThickness = new(0), Padding = new(0), FontSize = full ? 14 : 13.5, Foreground = secondary,
            CaretBrush = blue
        };
        AutomationProperties.SetName(box, "备注");
        var field = new Grid { Margin = new(1, -1, 0, 0) };
        field.Children.Add(box);
        var placeholder = new TextBlock { Foreground = secondary, Text = "备注", Margin = new(2, 1, 0, 0), IsHitTestVisible = false };
        field.Children.Add(placeholder);
        body.Children.Add(field);
        if (ListStyle && (!full || CurrentList == null))
            body.Children.Add(new TextBlock { Text = source, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = secondary,
                FontSize = full ? 14 : 13, Margin = new(3, 1, 0, 3) });
        if (conflict) body.Children.Add(new TextBlock { Text = "原项目已变化，请复制内容后重新打开。", Foreground = Palette.Color("#FF453A"), FontSize = 12 });
        var bar = new DockPanel { Margin = new(1, 4, 0, 2) };
        Panel rail = full ? new WrapPanel() : new StackPanel { Orientation = Orientation.Horizontal };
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
            if (full) button.Margin = new(0, 0, 6, 5);
            AutomationProperties.SetName(button, title);
            ToolTipService.SetShowOnDisabled(button, true);
            button.Click += (_, _) => click();
            return button;
        }
        var save = Tool(full ? "保存更改 · Ctrl+Enter" : "保存备注 · Ctrl+Enter", "\uE73E", async () => await SaveInlineAsync(item), true);
        var cancel = Tool(full ? "放弃更改 · Esc" : "放弃备注 · Esc", "\uE711", () => { if (!saving) { ResetInline(); Render(); } });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top,
            Children = { cancel, save } };
        void Changed()
        {
            placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            actions.Visibility = NoteChanged ? Visibility.Visible : Visibility.Collapsed;
            save.IsEnabled = canEdit && !conflict && !saving && !string.IsNullOrWhiteSpace(title);
            if (titleBox != null && !titleBox.IsReadOnly)
                titleBox.Background = string.IsNullOrWhiteSpace(title) ? Palette.Color("#22FF3B30") : Brushes.Transparent;
            cancel.IsEnabled = !saving;
        }
        box.TextChanged += (_, _) => { if (!outlook && box == notesBox) notes = box.Text.ReplaceLineEndings("\n"); Changed(); };
        async void HandleKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !saving) { e.Handled = true; ResetInline(); Render(); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                await SaveInlineAsync(item);
            }
            else if (sender == titleBox && e.Key == Key.Enter)
            {
                e.Handled = true;
                box.Focus();
            }
        }
        if (titleBox is { } input)
        {
            input.TextChanged += (_, _) => { if (input == titleBox) { title = input.Text; Changed(); } };
            input.PreviewKeyDown += HandleKey;
        }
        box.PreviewKeyDown += HandleKey;
        Changed();
        void Open(string key) => OpenTool(task, item, key);
        var date = Tool("日期", "\uE787", () => Open("date"), task.DueDate != null,
            (canEdit && item?.CanSchedule != false || outlook && accounts?.CanOpenTasks == true) && !saving);
        if (task.DueDate is { } due)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(3, 0, 3, 0) };
            label.Children.Add(AppMenu.Symbol("\uE787", 14));
            label.Children.Add(new TextBlock { Text = due.ToString(full && due.Year == DateTime.Today.Year ? " M月d日" : " yyyy/M/d"),
                FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            date.Content = label;
        }
        rail.Children.Add(date);
        rail.Children.Add(Tool("时间", "\uE823", () => Open("time"), task.RemindAt != null, canEdit || outlook && accounts?.CanOpenTasks == true));
        if (cloud)
        {
            rail.Children.Add(Tool("紧急", "alarm", () => Open("urgent"), task.Urgent == true, canEdit && item!.CanUrgent));
            rail.Children.Add(Tool("重复", "\uE8EE", () => Open("repeat"), item!.Recurring, canEdit && !task.Completed && item.CanSchedule));
            rail.Children.Add(Tool("位置", "\uE707", () => Open("place"), item.Location != null, canEdit && item.CanLocation));
            rail.Children.Add(Tool("标签", "#", () => Open("tags"), item.Tags.Length > 0, canEdit && item.CanTags));
            rail.Children.Add(Tool("旗标", "\uE7C1", () => Open("flag"), item.Flagged == true, canEdit && item.Flagged != null));
            rail.Children.Add(Tool("添加图像", "\uE722", () => Open("image"), item.ImageCount != 0, canEdit));
        }
        else rail.Children.Add(Tool("优先级", "\uE7BA", () => Open("priority"), task.Priority == TaskPriority.High, canEdit || outlook && accounts?.CanOpenTasks == true));
        if (full)
        {
            rail.Children.Add(actions);
            bar.Children.Add(rail);
        }
        else
        {
            DockPanel.SetDock(actions, Dock.Right);
            bar.Children.Add(actions);
            var scroll = new ScrollViewer { Content = rail, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, PanningMode = PanningMode.HorizontalOnly };
            scroll.PreviewMouseWheel += (_, e) =>
            {
                if (scroll.ScrollableWidth <= 0) return;
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - Math.Sign(e.Delta) * 72);
                e.Handled = true;
            };
            bar.Children.Add(scroll);
        }
        body.Children.Add(bar);
    }
}
