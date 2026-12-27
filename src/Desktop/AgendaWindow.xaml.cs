using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed record EditorRequest(string? Id = null, DateTime? Day = null, bool NewTask = false,
    bool NewEvent = false, bool? Completed = null, long? Revision = null, bool Partial = false,
    ItemCommand Command = ItemCommand.Details, DateOnly? Due = null, bool PickDate = false,
    TaskPriority? Priority = null, string? Destination = null, TimeOnly? Clock = null, bool AllDay = false, string? SeedTitle = null, string? SeedNotes = null,
    TimeSpan? Duration = null, DateTime? Occurrence = null, bool StartEditing = false, Rect? Anchor = null)
{
    internal bool Direct => Id != null && (Command != ItemCommand.Details || Completed != null);
}

internal partial class AgendaWindow : Window
{
    internal CalendarVisibility? CalendarDisplay
    {
        get;
        init
        {
            field = value;
            if (value == null) return;
            value.Changed += RefreshCalendars;
            Closed += (_, _) => value.Changed -= RefreshCalendars;
        }
    }

    private bool Listed(ItemData data) => workspace.Visible(data.SourceId) &&
        (data.When == null || CalendarDisplay?.Visible(data.SourceId) != false);

    private void RefreshCalendars()
    {
        // Never discard an unsaved form when the user changes a display preference.
        if (!dirty && !Busy && current?.Data.When != null && !Listed(current.Data)) ClearForm();
        RefreshList();
    }

    private readonly EditorSession workspace;
    private readonly Action backup;
    private readonly Func<EditReview, ReviewAction> decide;
    private readonly Func<ItemChange, bool> confirm;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;
    internal bool Busy { get; private set; }
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly DispatcherTimer undoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private ItemChange? current;
    private string[] sourceIds = [];
    private DateTime? filter;
    private Guid? undoId;
    private CancellationTokenSource? deleteDelay;
    private bool loading, dirty;
    private string Hint => workspace.Local ? "仅保存在本机演示区。草稿自动保存，按 Ctrl+S 提交修改。" :
        "表单修改先存草稿，点保存时确认。条目右键快捷操作直接生效。";

    internal AgendaWindow(DemoWorkspace workspace, Action backup, Func<EditReview, ReviewAction>? decide = null)
        : this(new EditorSession(workspace), backup, decide) { }

    internal AgendaWindow(EditorSession workspace, Action backup, Func<EditReview, ReviewAction>? decide = null,
        Func<ItemChange, bool>? confirm = null)
    {
        this.workspace = workspace;
        this.backup = backup;
        this.decide = decide ?? Ask;
        this.confirm = confirm ?? Confirm;
        InitializeComponent();
        Mode.Text = workspace.Provider;
        if (!workspace.Local)
        {
            Reload.Visibility = Visibility.Visible;
            NewEvent.Visibility = workspace.WritableCalendars.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            NewTask.Visibility = workspace.TaskLists.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            NewEvent.Margin = new Thickness(8, 0, 0, 0);
            Save.Content = "核对并保存";
            if (workspace.TaskLists.Length > 0)
            {
                TaskHelp.Visibility = Visibility.Visible;
                Subject.MaxLength = 255;
                Notes.IsReadOnly = true;
            }
        }
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        Message.Text = Hint;
        Search.TextChanged += (_, _) => RefreshList();
        // Ignore template controls (date display, popup toggle) that change when first rendered.
        foreach (var text in new[] { Subject, Place, StartTime, EndTime, AlarmClock })
            text.TextChanged += (_, _) => Edited();
        Notes.TextChanged += (_, _) => { if (!Notes.IsReadOnly) Edited(); };
        Priority.SelectionChanged += (_, _) => Edited();
        foreach (var box in new[] { AllDay, Point, HasDue, HasAlarm, Done })
        {
            box.Checked += (_, _) => Edited();
            box.Unchecked += (_, _) => Edited();
        }
        Source.SelectionChanged += (_, _) =>
        {
            if (loading || current == null || Source.SelectedIndex < 0) return;
            if (current.Data.SourceId.Length != 0)
            {
                SourceHint.Text = "";
                Edited();
                return;
            }
            // Without a default, choose a destination before starting a draft.
            current = current with { Data = current.Data with { SourceId = sourceIds[Source.SelectedIndex] } };
            SourceHint.Text = "";
            Fields.IsEnabled = Save.IsEnabled = workspace.CanEdit(current);
            Message.Text = Fields.IsEnabled ? Hint : "来源已变化，请重新核对。";
            if (Fields.IsEnabled) Dispatcher.BeginInvoke(() => Subject.Focus());
        };
        foreach (var picker in new[] { StartDate, EndDate, Due, AlarmDate })
            picker.SelectedDateChanged += (_, _) => Edited();
        saveTimer.Tick += (_, _) => FlushChanges();
        undoTimer.Tick += (_, _) => UpdateUndo();
        Closing += (_, e) => { if (!FlushChanges()) e.Cancel = true; };
        Closed += (_, _) => { closed = true; lifetime.Cancel(); saveTimer.Stop(); undoTimer.Stop(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && current != null && Save.IsEnabled)
            {
                e.Handled = true;
                FocusManager.SetFocusedElement(this, Save);
                SaveClick(Save, e);
            }
        };
        UpdateUndo();
    }

    private ReviewAction Ask(EditReview review)
    {
        var dialog = new ReviewWindow(review) { Owner = this };
        dialog.ShowDialog();
        return dialog.Action;
    }

    internal void HidePrivate()
    {
        deleteDelay?.Cancel();
        ItemMenus.ClearCut();
        foreach (var dialog in OwnedWindows.OfType<Window>().Where(w => w is ReviewWindow or ConfirmWindow).ToArray())
            dialog.Close();
        Hide();
    }

    private void Edited()
    {
        if (loading || current == null) return;
        dirty = true;
        Hints();
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void Hints()
    {
        TitleHint.Visibility = Subject.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        FromClock.Visibility = UntilClock.Visibility = AllDay.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        Point.Visibility = AllDay.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        EndRow.Visibility = AllDay.IsChecked != true && Point.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        EndLabel.Text = AllDay.IsChecked == true ? "最后一天" : "结束";
        if (!workspace.Local && current is { ExpectedRevision: > 0 } item && Source.SelectedIndex >= 0 &&
            workspace.Pending(item.ItemId) == null)
            Save.Content = sourceIds[Source.SelectedIndex] != item.Data.SourceId ? "核对并移动" : "核对并保存";
    }

    internal void Open(EditorRequest request)
    {
        if (!FlushChanges()) return;
        Search.Clear();
        filter = request.Day?.Date;
        if (request.NewTask || request.NewEvent) New(request.NewEvent, request);
        else if (request.Id is { } id)
        {
            SelectItem(id);
            if (!request.Direct) return;
            if (current == null || current.ItemId.ToString("N") != id || current.ExpectedRevision != request.Revision ||
                !Fields.IsEnabled || workspace.Queue.Drafts.Any(d => d.ItemId == current.ItemId))
            {
                Message.Text = "条目已变化或已有草稿。请先核对当前内容。";
                return;
            }
            if (request.Command == ItemCommand.Duplicate && current.Data.When != null)
            {
                LoadForm(new(Guid.NewGuid(), Guid.NewGuid(), 0, current.Data));
                dirty = true;
                Message.Text = "这是新日程的草稿，原日程不变。";
                return;
            }
            if (request.Command == ItemCommand.Delete)
            {
                var expected = current;
                Dispatcher.BeginInvoke(() =>
                {
                    if (IsVisible && !closed && current == expected && !dirty && !Busy)
                        DeleteClick(Delete, new RoutedEventArgs());
                });
                return;
            }
            if (request.Command == ItemCommand.Move)
            {
                if (!Source.IsEnabled) { Message.Text = "没有其他可用目标。"; return; }
                if (request.Destination != null)
                {
                    int index = Array.IndexOf(sourceIds, request.Destination);
                    if (index < 0) { Message.Text = "目标不可用，请核对来源和写入权限。"; return; }
                    Source.SelectedIndex = index;
                }
                else Dispatcher.BeginInvoke(() => { if (!closed && IsVisible) Source.IsDropDownOpen = true; });
                return;
            }
            if (current.Data.When != null) return;
            if (request.Completed is { } done) Done.IsChecked = done;
            if (request.Command == ItemCommand.Priority && request.Priority is { } level) Priority.SelectedIndex = (int)level;
            if (request.Command == ItemCommand.Due)
            {
                if (request.PickDate)
                {
                    HasDue.IsChecked = true;
                    Dispatcher.BeginInvoke(() => { if (!closed && IsVisible) Due.IsDropDownOpen = true; });
                }
                else
                {
                    HasDue.IsChecked = request.Due.HasValue;
                    if (request.Due != null) Due.SelectedDate = request.Due.Value.ToDateTime(TimeOnly.MinValue);
                }
            }
            Message.Text = workspace.Local ? "请核对后保存。" : "这只是待办预览。点「核对并保存」并确认后才会写入 Outlook。";
        }
        else
        {
            ClearForm();
            RefreshList();
            if (filter != null)
            {
                if (request.Partial)
                {
                    Message.Text = "本次只显示部分日程。请在 iCloud 核对当天安排。";
                    return;
                }
                Message.Text = workspace.Local ? "点选记录查看详情，或在这一天新增日程与待办。" :
                    workspace.WritableCalendars.Length == 0 ? "点选记录查看详情。当前没有可写日历。" :
                    "点选日程查看详情，或在这一天新增日程。";
                if (workspace.Calendar != null && !VisibleItems().Any()) New(true);
            }
        }
    }

    private IEnumerable<Stored<LocalItem>> VisibleItems()
    {
        bool OnDate(ItemData item)
        {
            if (filter == null) return true;
            if (item.When is not { } span) return item.DueDate == DateOnly.FromDateTime(filter.Value);
            var first = span.AllDay ? span.Start.Date : span.Start.LocalDateTime;
            var after = span.AllDay ? span.End.Date : span.End.LocalDateTime;
            return first < filter.Value.AddDays(1) && (span.IsPoint ? first >= filter.Value : after > filter.Value);
        }
        return workspace.Queue.Items.Where(r => !r.Value.Deleted && r.Value.Link?.Missing != true &&
            Listed(r.Value.Data) && OnDate(r.Value.Data) &&
            r.Value.Data.Title.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase));
    }

    internal void RefreshList()
    {
        if (loading) return;
        Items.Children.Clear();
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Day.Content = filter?.ToString("M月d日 ddd", Dates.Chinese) ?? "今天";
        var drafts = workspace.Queue.Drafts.Where(d => Listed(d.Data) &&
            d.Data.Title.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();
        var items = VisibleItems().ToArray();
        void Group(string name, IEnumerable<ItemChange> rows, bool draft = false)
        {
            var list = rows.ToArray();
            if (list.Length == 0) return;
            Items.Children.Add(new TextBlock { Text = $"{name}  {list.Length}", FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = Palette.Color("#66666E"), Margin = new Thickness(6, 8, 0, 6) });
            foreach (var change in list.Take(250)) AddRow(change, draft);
            if (list.Length > 250)
                Items.Children.Add(new TextBlock { Text = "仅显示前 250 条，请缩小搜索范围。", FontSize = 12 });
        }
        ItemChange Change(Stored<LocalItem> row) => workspace.Edit(row.Id.ToString("N"));
        Group("草稿", drafts, true);
        Group("日程", items.Where(r => r.Value.Data.When != null).OrderBy(r => r.Value.Data.When!.Start).Select(Change));
        Group("待办", items.Where(r => r.Value.Data.When == null).OrderBy(r => r.Value.Data.Completed)
            .ThenBy(r => r.Value.Data.DueDate ?? DateOnly.MaxValue).Select(Change));
        if (Items.Children.Count == 0)
            Items.Children.Add(new TextBlock { Text = "没有匹配的记录", Foreground = Brushes.Gray, Margin = new Thickness(6, 20, 0, 0) });
        UpdateUndo();
    }

    private void AddRow(ItemChange change, bool draft)
    {
        var data = change.Data;
        bool selected = current?.ItemId == change.ItemId;
        var wrap = new DockPanel();
        var color = workspace.CalendarColors?.GetValueOrDefault(data.SourceId) ?? data.SourceId switch
        {
            DemoWorkspace.Work => "#2489DC", DemoWorkspace.Life => "#E12648", _ => "#FF8B25"
        };
        wrap.Children.Add(new Border { Background = Palette.Color(color), Width = 3, CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 2, 9, 2) });
        var title = string.IsNullOrWhiteSpace(data.Title) ? "未命名草稿" : data.Title;
        bool recurring = IsRecurring(change);
        var label = new TextBlock { Text = recurring ? "↻ " + title : title, TextTrimming = TextTrimming.CharacterEllipsis };
        if (data.Completed) label.TextDecorations = TextDecorations.Strikethrough;
        var details = data.When is { } w ? w.AllDay ? $"{w.Start:M/d}  全天" :
            w.IsPoint ? $"{w.Start.LocalDateTime:M/d  HH:mm}" : $"{w.Start.LocalDateTime:M/d  HH:mm} – {w.End.LocalDateTime:HH:mm}"
            : data.Completed ? "已完成" : data.DueDate?.ToString("M/d 截止") ?? "无日期";
        if (data.Priority != null) details += "  ·  " + ReminderText.Priority(data.Priority);
        var content = new StackPanel();
        content.Children.Add(label);
        var status = workspace.Pending(change.ItemId);
        var suffix = status != null ? "  ·  " + StateText(status.State)
            : recurring ? workspace.CanEdit(change) ? "  ·  重复 · 仅此一次" : "  ·  重复 · 只读" : !draft && !workspace.CanEdit(change) ? "  ·  只读" : "";
        content.Children.Add(new TextBlock { Text = details + "  ·  " + workspace.Name(data.SourceId) + suffix,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Palette.Color("#66666E"), FontSize = 12, Margin = new Thickness(0, 3, 0, 0) });
        wrap.Children.Add(content);
        var button = new Button { Content = wrap, Foreground = Brushes.Black, Margin = new Thickness(0, 0, 6, 5),
            Padding = new Thickness(10, 8, 8, 8), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = selected ? Palette.Color("#DDEBFC") : Brushes.White };
        AutomationProperties.SetName(button, (draft ? "草稿 " : recurring ? "查看重复日程 " : "打开 ") + title);
        button.Click += (_, _) =>
        {
            if (!closed && !Busy && Items.Children.Contains(button) && Listed(data)) SelectItem(change.ItemId.ToString("N"));
        };
        if (!draft)
        {
            bool writable = workspace.CanEdit(change);
            ItemMenus.Attach(button, change.ItemId.ToString("N"), change.ExpectedRevision, title, data.SourceId,
                data.When != null, writable, writable && (workspace.Local || workspace.Deletable.Contains(data.SourceId)),
                writable && workspace.Destinations(change).Length > 1, MenuAction, data.Completed, data.DueDate,
                data.Priority, () => !Busy && !closed && Listed(data));
        }
        Items.Children.Add(button);
    }

    private async void MenuAction(EditorRequest request)
    {
        if (closed || Busy) return;
        if (!request.Direct || request.Command == ItemCommand.Delete) { Open(request); return; }
        if (!FlushChanges()) return;
        SetBusy(true);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (closed || !IsVisible) return;
            var edit = workspace.QuickTarget(request);
            if (request.PickDate || request.Command == ItemCommand.Move && request.Destination == null)
            {
                if (await App.PickQuick(this, workspace, edit, request, lifetime.Token) is not { } selected) return;
                request = selected;
            }
            if (closed || !IsVisible) return;
            var result = await workspace.QuickAsync(request, lifetime.Token);
            if (closed || result == null) return;
            SelectItem(result.Change.ItemId.ToString("N"));
            Message.Text = result.State switch
            {
                DispatchState.Confirmed => "已保存并读回。",
                DispatchState.LocalOnly => "已保存在本机演示区。",
                DispatchState.Failed => "未能保存，请检查来源及权限。",
                _ => StateText(result.State)
            };
            Protect(backup);
        }
        catch (OperationCanceledException) { }
        catch (ChangeRejected) { if (!closed) Message.Text = "记录已变化或已有草稿，请先核对。"; }
        catch (Exception) { if (!closed) Message.Text = "写入结果待核对，请勿重复操作。"; }
        finally { SetBusy(false); }
    }

    private void SelectItem(string id)
    {
        if (!FlushChanges()) return;
        var draft = workspace.Queue.Drafts.SingleOrDefault(d => d.ItemId.ToString("N") == id &&
            workspace.Visible(d.Data.SourceId));
        try
        {
            var item = draft ?? workspace.Edit(id);
            if (workspace.Pending(item.ItemId) is { State: DispatchState.Conflict } conflict &&
                workspace.Queue.Item(item.ItemId)?.Value.Link?.Observed is { CanEditHere: true })
                item = workspace.ReopenConflict(conflict);
            LoadForm(item);
        }
        catch (ChangeRejected) { Message.Text = "这条记录已改变，请重新选择。"; RefreshList(); }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Message.Text = "无法恢复冲突草稿。请检查磁盘空间后重新核对。";
        }
    }

    private void New(bool calendar, EditorRequest? request = null)
    {
        if (!FlushChanges()) return;
        var target = calendar ? workspace.Calendar : workspace.TaskList;
        if (request?.Destination is { } destination)
            target = (calendar ? workspace.WritableCalendars : workspace.TaskLists).Contains(destination) ? destination : null;
        if ((calendar ? workspace.WritableCalendars : workspace.TaskLists).Length == 0)
        {
            Message.Text = calendar ? "请在 iCloud 窗口勾选可写日历并读取。" : "请先勾选 Outlook 清单并读取。";
            RefreshList();
            return;
        }
        var day = filter ?? DateTime.Today;
        var start = day.Date + (request?.Clock ?? new TimeOnly(9, 0)).ToTimeSpan();
        var data = calendar
            ? new ItemData(target ?? "", "", When: new(start, start.AddHours(1), DemoWorkspace.Zone))
            : new ItemData(target ?? "", request?.SeedTitle ?? "", workspace.Local ? request?.SeedNotes : null,
                DueDate: filter == null ? null : DateOnly.FromDateTime(day), Priority: TaskPriority.Normal,
                RemindAt: request?.Clock == null || filter == null ? null : new DateTimeOffset(start));
        LoadForm(new(Guid.NewGuid(), Guid.NewGuid(), 0, data));
        Dispatcher.BeginInvoke(() => target == null ? Source.Focus() : Subject.Focus());
    }

    private bool IsRecurring(ItemChange item) =>
        workspace.Queue.Item(item.ItemId)?.Value.Link?.Base.Recurring == true;

    private void LoadForm(ItemChange item)
    {
        loading = true;
        current = item;
        dirty = false;
        var data = item.Data;
        bool calendar = data.When != null;
        bool newItem = item.ExpectedRevision == 0;
        Heading.Text = IsRecurring(item) ? workspace.CanEdit(item) ? "编辑此次日程" : "查看重复日程" : (newItem ? "新建" : "编辑") + (calendar ? "日程" : "待办");
        bool choosing = newItem && data.SourceId.Length == 0;
        sourceIds = newItem ? calendar ? workspace.WritableCalendars : workspace.TaskLists : workspace.Destinations(item);
        if (!choosing && !sourceIds.Contains(data.SourceId)) sourceIds = [data.SourceId];
        Source.ItemsSource = sourceIds.Select(workspace.Name).ToArray();
        Source.SelectedIndex = Array.IndexOf(sourceIds, item.MoveTo ?? data.SourceId);
        SourceHint.Text = choosing ? calendar ? "请选择日历" : "请选择清单" : "";
        var pending = workspace.Pending(item.ItemId);
        Fields.IsEnabled = workspace.CanEdit(item);
        Source.IsEnabled = choosing || Fields.IsEnabled && (sourceIds.Length > 1 || item.MoveTo != null);
        if (item.MoveTo != null && Source.SelectedIndex < 0) SourceHint.Text = "原目标不可用，请重新选择";
        Save.IsEnabled = Fields.IsEnabled || pending?.State == DispatchState.Queued;
        if (!workspace.Local) Save.Content = pending?.State == DispatchState.Queued ? "确认重试" : "核对并保存";
        Done.IsEnabled = workspace.Local || !newItem;
        Empty.Visibility = Visibility.Collapsed;
        Form.Visibility = Visibility.Visible;
        Delete.Visibility = newItem || !workspace.Local ? Visibility.Collapsed : Visibility.Visible;
        EventFields.Visibility = calendar ? Visibility.Visible : Visibility.Collapsed;
        TaskFields.Visibility = calendar ? Visibility.Collapsed : Visibility.Visible;
        Subject.Text = data.Title;
        Place.Text = data.Location ?? "";
        ReminderInfo.Text = data.Options?.First != null
            ? string.Join(" · ", data.Alarms().Select(m => ReminderText.Describe(m, false)))
            : ReminderText.Describe(data.ReminderMinutes, data.UnresolvedReminder);
        ReminderInfo.Visibility = ReminderInfo.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        bool outlook = !calendar && !workspace.Local;
        Notes.IsReadOnly = outlook || !Fields.IsEnabled;
        NoteArea.Visibility = outlook && (newItem || workspace.LoadTaskNotes == null) ? Visibility.Collapsed : Visibility.Visible;
        NoteFrame.Visibility = outlook ? Visibility.Collapsed : Visibility.Visible;
        ReadNotes.Visibility = outlook ? Visibility.Visible : Visibility.Collapsed;
        ReadNotes.IsEnabled = true;
        ReadNotes.Content = "查看 Outlook 备注";
        Notes.Text = outlook ? "" : data.Notes ?? "";
        Done.IsChecked = data.Completed;
        HasDue.IsChecked = data.DueDate.HasValue;
        TaskReminder.Text = ReminderText.Task(data.RemindAt, data.UnresolvedReminder);
        TaskReminder.Visibility = data.UnresolvedReminder ? Visibility.Visible : Visibility.Collapsed;
        HasAlarm.IsChecked = data.RemindAt.HasValue;
        var alarm = data.RemindAt?.LocalDateTime;
        AlarmDate.SelectedDate = alarm?.Date ?? data.DueDate?.ToDateTime(TimeOnly.MinValue) ?? filter ?? DateTime.Today;
        AlarmClock.Text = alarm?.ToString(alarm.Value.Second == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture) ?? "09:00";
        Priority.SelectedIndex = data.Priority is { } priority ? (int)priority : -1;
        Due.SelectedDate = data.DueDate?.ToDateTime(TimeOnly.MinValue) ?? filter ?? DateTime.Today;
        if (data.When is { } w)
        {
            AllDay.IsChecked = w.AllDay;
            Point.IsChecked = w.IsPoint;
            StartDate.SelectedDate = w.AllDay ? w.Start.Date : w.Start.LocalDateTime.Date;
            var end = w.IsPoint && w.Start <= DateTimeOffset.MaxValue.AddHours(-1) ? w.Start.AddHours(1) : w.End;
            EndDate.SelectedDate = w.AllDay ? end.Date.AddDays(-1) : end.LocalDateTime.Date;
            StartTime.Text = w.AllDay ? "09:00" : w.Start.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            EndTime.Text = w.AllDay ? "10:00" : end.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        Message.Text = choosing ? "请先选择要保存到的" + (calendar ? "日历。" : "清单。") :
            pending != null ? StateText(pending.State) : Fields.IsEnabled ? Hint :
            IsRecurring(item) ? "重复日程仅供查看，请在原日历中修改。" : "此项暂不支持编辑。";
        Hints();
        loading = false;
        RefreshList();
    }

    private void ClearForm()
    {
        dirty = false;
        saveTimer.Stop();
        current = null;
        if (Notes.IsReadOnly) Notes.Clear();
        Form.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
    }

    private async void ReadNotesClick(object sender, RoutedEventArgs e)
    {
        if (closed || current is not { ExpectedRevision: > 0 } item || workspace.LoadTaskNotes == null) return;
        ReadNotes.IsEnabled = false;
        try
        {
            var text = await workspace.LoadTaskNotes(item.ItemId, lifetime.Token);
            if (closed || current?.ItemId != item.ItemId || !ReadNotes.IsVisible) return;
            Notes.Text = text;
            NoteFrame.Visibility = Visibility.Visible;
            ReadNotes.Content = text.Length == 0 ? "无备注" : "只读";
        }
        catch (Exception)
        {
            if (!closed && current?.ItemId == item.ItemId)
            {
                ReadNotes.Content = "无法核对，重新读取";
                ReadNotes.IsEnabled = true;
            }
        }
    }

    private static DateTimeOffset Instant(DateTime? day, string clock)
    {
        if (day == null || !TimeOnly.TryParseExact(clock.Trim(), ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
            throw new FormatException("请填写有效的日期和时间，例如 09:30。");
        var local = DateOnly.FromDateTime(day.Value).ToDateTime(time);
        if (TimeZoneInfo.Local.IsAmbiguousTime(local) || TimeZoneInfo.Local.IsInvalidTime(local))
            throw new FormatException("当地夏令时切换导致这一时间不明确，请换一个时间。");
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private ItemChange ReadForm()
    {
        var old = current!.Data;
        var nextNotes = Notes.IsReadOnly ? "" : workspace.Local ? Notes.Text : Notes.Text.ReplaceLineEndings("\n");
        var data = old with { Title = Subject.Text == old.Title ? old.Title : Subject.Text.Trim(),
            Notes = Notes.IsReadOnly || nextNotes == (old.Notes ?? "") ? old.Notes : string.IsNullOrWhiteSpace(nextNotes) ? null : nextNotes };
        if (data.When != null)
        {
            bool full = AllDay.IsChecked == true;
            var from = Instant(StartDate.SelectedDate, full ? "00:00" : StartTime.Text);
            bool point = !full && Point.IsChecked == true;
            var until = point ? from : Instant(full ? EndDate.SelectedDate?.AddDays(1) : EndDate.SelectedDate,
                full ? "00:00" : EndTime.Text);
            if (!point && until <= from) throw new FormatException("结束时间需晚于开始时间。");
            if (Source.SelectedIndex < 0) throw new ChangeRejected("TARGET_REQUIRED");
            if (full != old.When!.AllDay && old.Alarms().Length > 0)
                throw new FormatException("切换全天前，请在日程详情中先核对提醒。");
            var zone = DemoWorkspace.Zone;
            if (!workspace.Local && !full)
            {
                var prior = data.When;
                zone = current.ExpectedRevision == 0 || prior.AllDay ? "UTC" : prior.Zone;
                var original = TimeZoneInfo.FindSystemTimeZoneById(zone);
                DateTimeOffset ConvertTime(DateTimeOffset edited, DateTimeOffset saved)
                {
                    if (!prior.AllDay && saved.LocalDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) ==
                        edited.LocalDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture))
                        return TimeZoneInfo.ConvertTime(saved, original);
                    return TimeZoneInfo.ConvertTime(edited, original);
                }
                from = ConvertTime(from, prior.Start);
                until = point ? from : ConvertTime(until, prior.End);
                if (!point && until <= from) throw new FormatException("结束时间需晚于开始时间。");
            }
            data = data with { SourceId = sourceIds[Source.SelectedIndex],
                Location = Place.Text == (old.Location ?? "") ? old.Location :
                    string.IsNullOrWhiteSpace(Place.Text) ? null : Place.Text.Trim(),
                When = new(from, until, zone, full) };
        }
        else
        {
            if (HasDue.IsChecked == true && Due.SelectedDate == null) throw new FormatException("请选择截止日期。");
            if (Source.SelectedIndex < 0) throw new ChangeRejected("TARGET_REQUIRED");
            data = data with { SourceId = sourceIds[Source.SelectedIndex], Completed = Done.IsChecked == true,
                DueDate = HasDue.IsChecked == true ? DateOnly.FromDateTime(Due.SelectedDate!.Value) : null,
                RemindAt = HasAlarm.IsChecked == true ? Instant(AlarmDate.SelectedDate, AlarmClock.Text) : null,
                Priority = Priority.SelectedIndex is >= 0 and <= 2 ? (TaskPriority)Priority.SelectedIndex : old.Priority };
        }
        if (current.ExpectedRevision > 0 && data.SourceId != old.SourceId)
            return current with { MoveTo = data.SourceId, Data = data with { SourceId = old.SourceId } };
        return current with { Data = data, MoveTo = null };
    }

    private bool Protect(Action work)
    {
        try { work(); return true; }
        catch (FormatException error) { Message.Text = error.Message; }
        catch (ArgumentOutOfRangeException) { Message.Text = "请检查输入日期和时间。"; }
        catch (ChangeRejected error)
        {
            Message.Text = error.Code switch
            {
                "INVALID_INPUT" => "请检查标题和时间。",
                "FORBIDDEN" => "当前没有可用的写入授权，请保留草稿并重新核对。",
                _ => "记录已经变化，请保留草稿并重新核对。"
            };
        }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Message.Text = "本机保存未完成，请检查磁盘空间与数据目录。";
        }
        return false;
    }

    internal bool FlushChanges()
    {
        saveTimer.Stop();
        if (!dirty || current == null) return true;
        return Protect(() =>
        {
            var draft = ReadForm();
            if (Unchanged(draft)) return;
            if (draft == current) { dirty = false; return; }
            workspace.Queue.SaveDraft(draft);
            dirty = false;
            current = draft;
            RefreshList();
            Message.Text = "草稿已保存。";
            if (!Protect(backup)) Message.Text = "草稿已保存，恢复副本更新失败。";
        });
    }

    private bool Unchanged(ItemChange edit)
    {
        var row = workspace.Queue.Item(edit.ItemId);
        if (edit.MoveTo != null || row == null || row.Value.Deleted || row.Revision != edit.ExpectedRevision ||
            row.Value.Data != edit.Data) return false;
        if (workspace.Queue.Drafts.Any(d => d.ItemId == edit.ItemId && d.RequestId == edit.RequestId))
        {
            workspace.Queue.DiscardDraft(edit.ItemId);
            RefreshList();
        }
        current = edit;
        dirty = false;
        saveTimer.Stop();
        Message.Text = "内容未改变。";
        return true;
    }

    private bool Confirm(ItemChange change)
    {
        string target = workspace.Name(change.Data.SourceId);
        if (change.MoveTo is { } to) target += "  →  " + workspace.Name(to);
        var preview = new ConfirmWindow(workspace.Provider, target, change) { Owner = this };
        return preview.ShowDialog() == true;
    }

    private static string StateText(DispatchState state) => state switch
    {
        DispatchState.Queued => "已保存到本机，尚未发出",
        DispatchState.Sending => "正在提交",
        DispatchState.NeedsReview => "结果待核对，请勿重复新建",
        DispatchState.Conflict => "版本冲突，请重新核对",
        _ => "已保存"
    };

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (Busy || closed || !Save.IsEnabled || current == null) return;
        Operation? operation = null;
        if (!Protect(() =>
        {
            if (workspace.Pending(current.ItemId) is { State: DispatchState.Queued } pending)
            {
                if (pending.NotBefore > DateTimeOffset.UtcNow) { Message.Text = "请稍后再核对并重试。"; return; }
                if (confirm(pending.Change)) operation = pending;
            }
            else SaveForm(op => operation = op);
        }) || operation == null || workspace.Local || closed) return;

        SetBusy(true);
        Message.Text = "已保存到本机，正在核对并提交…";
        try
        {
            var result = await workspace.DeliverAsync(operation, lifetime.Token);
            if (closed) return;
            var id = operation.Change.ItemId;
            if (operation.Change.MoveTo != null)
            {
                SelectItem(id.ToString("N"));
                Message.Text = result.State switch
                {
                    DispatchState.Confirmed when workspace.Queue.Drafts.Any(d => d.ItemId == id) =>
                        "已移动。其他修改仍在草稿中，请核对后保存。",
                    DispatchState.Confirmed => "已移动并核对原位置和新位置。",
                    DispatchState.Failed => "未能移动，请重新核对来源、权限和服务器支持情况。已保留草稿。",
                    _ => "移动结果待核对。请检查原位置和目标位置，可能同时保留两份，请勿重复移动。"
                };
                Protect(backup);
            }
            else if (result.State == DispatchState.Conflict && workspace.Queue.Item(id)?.Value.Link?.Observed is { CanEditHere: true })
            {
                LoadForm(workspace.ReopenConflict(result));
                Message.Text = "版本冲突。已保留草稿，再次保存时可核对差异。";
            }
            else
            {
                LoadForm(workspace.Edit(id.ToString("N")));
                Message.Text = result.State == DispatchState.Confirmed
                    ? workspace.TaskLists.Length > 0 ? "已写入 Outlook 并读回。手机同步状态请在手机核对。" : "iCloud 已确认。"
                    : StateText(result.State);
            }
        }
        catch (Exception)
        {
            if (!closed) Message.Text = "本机已保存，远端结果待核对。请勿重新新建。";
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        Busy = value;
        if (!closed) ContentArea.IsEnabled = !value;
    }

    private async void ReloadClick(object sender, RoutedEventArgs e)
    {
        if (Busy || closed || workspace.Local || !FlushChanges()) return;
        SetBusy(true);
        var id = current?.ItemId.ToString("N");
        Message.Text = "正在核对来源…";
        try
        {
            await workspace.RefreshAsync(lifetime.Token);
            if (closed) return;
            ClearForm();
            RefreshList();
            Message.Text = "已从原来源重新读取。";
            if (id != null) SelectItem(id);
        }
        catch (Exception)
        {
            if (closed) return;
            Fields.IsEnabled = Save.IsEnabled = Source.IsEnabled = false;
            Message.Text = "无法完整核对来源，已暂停写入。请检查连接后重新核对。";
        }
        finally { SetBusy(false); }
    }

    private void SaveForm(Action<Operation> submitted)
    {
        if (current == null) return;
        var change = ReadForm();
        if (string.IsNullOrWhiteSpace(change.Data.Title)) throw new FormatException("请填写标题。");
        var review = workspace.Queue.Review(change);
        if (review != null)
        {
            saveTimer.Stop();
            workspace.Queue.SaveDraft(change);
            dirty = false;
            current = change;
            RefreshList();
            Protect(backup);
            ConflictChoice? choice = null;
            if (review.Comparison.HasConflict || review.Comparison.Latest == null)
            {
                switch (decide(review))
                {
                    case ReviewAction.Copy:
                        LoadForm(workspace.Queue.CopyDeletedDraft(review));
                        Protect(backup);
                        Message.Text = "已另存为新草稿。核对后点保存。";
                        return;
                    case ReviewAction.Local: choice = ConflictChoice.Local; break;
                    case ReviewAction.Latest: choice = ConflictChoice.Latest; break;
                    default: Message.Text = "草稿已保留。"; return;
                }
            }
            change = workspace.Queue.Resolve(review, choice);
        }
        if (Unchanged(change))
        {
            if (review != null)
            {
                LoadForm(workspace.Edit(change.ItemId.ToString("N")));
                Message.Text = "已保留最新记录。";
            }
            return;
        }
        if (change.MoveTo is { } dest && !workspace.Destinations(change).Contains(dest))
            throw new ChangeRejected("TARGET_REQUIRED");
        if (!workspace.Local && !confirm(change))
        {
            if (FlushChanges()) Message.Text = "已取消写入，修改保留在本机。";
            return;
        }
        if (closed) return;
        submitted(workspace.Apply(change, DateTimeOffset.UtcNow));
        saveTimer.Stop();
        LoadForm(workspace.Edit(change.ItemId.ToString("N")));
        if (workspace.Local) Message.Text = review == null ? "已保存到本机演示区。" : "已合并并保存到本机演示区。";
    }

    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (Busy || !FlushChanges() || current is not { ExpectedRevision: > 0 } edit) return;
        if (workspace.Queue.Drafts.Any(d => d.ItemId == edit.ItemId))
        {
            Message.Text = "请先保存或放弃这条记录的草稿。";
            return;
        }
        if (workspace.Local) { DeleteDemo(); return; }
        if (!workspace.Deletable.Contains(edit.Data.SourceId) || !workspace.CanEdit(edit)) return;
        var deletion = edit with { Delete = true, StrictVersion = true, RequestId = Guid.NewGuid() };
        if (!confirm(deletion) || closed) return;
        Busy = true;
        Commands.IsEnabled = EditorBody.IsEnabled = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deleteDelay = stop;
        try
        {
            Message.Text = "确认删除后，关闭窗口或点撤销可取消本次删除。";
            Undo.Visibility = Visibility.Visible;
            for (int i = 10; i > 0; i--)
            {
                Undo.Content = $"撤销删除（{i} 秒）";
                await Task.Delay(1000, stop.Token);
            }
            stop.Token.ThrowIfCancellationRequested();
            if (closed || !IsVisible) return;
            Undo.Visibility = Visibility.Collapsed;
            deleteDelay = null;
            Message.Text = "正在核对原件并删除…";
            var result = await workspace.DeleteVerifiedAsync(deletion, lifetime.Token);
            if (closed) return;
            ClearForm();
            RefreshList();
            Message.Text = result.State switch
            {
                DispatchState.Confirmed => "已核对原位置，记录已删除。",
                DispatchState.NeedsReview => "删除结果待核对，请勿重复删除。",
                _ => "未能删除，请重新核对原记录和权限。"
            };
            Protect(backup);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (!closed) Message.Text = "已撤销，未发送删除请求。";
        }
        catch (Exception)
        {
            if (!closed) Message.Text = "请重新核对原记录和删除状态。";
        }
        finally
        {
            deleteDelay = null;
            Busy = false;
            if (!closed)
            {
                Undo.Visibility = Visibility.Collapsed;
                Commands.IsEnabled = EditorBody.IsEnabled = true;
            }
        }
    }

    private void DeleteDemo() => Protect(() =>
    {
        if (!workspace.Local || current == null || current.ExpectedRevision == 0) return;
        if (MessageBox.Show(this, "从演示区删除这条记录？10 秒内可以撤销。", "删除记录",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var item = workspace.Edit(current.ItemId.ToString("N"));
        if (item.ExpectedRevision != current.ExpectedRevision) throw new ChangeRejected("CONFLICT");
        workspace.Apply(item with { RequestId = current.RequestId, Delete = true }, DateTimeOffset.UtcNow);
        ClearForm();
        RefreshList();
        Message.Text = "已删除。";
    });

    private void UpdateUndo()
    {
        if (!workspace.Local) return;
        var now = DateTimeOffset.UtcNow;
        var op = workspace.Queue.Undoable(now).FirstOrDefault();
        undoId = op?.Change.RequestId;
        Undo.Visibility = op == null ? Visibility.Collapsed : Visibility.Visible;
        if (op == null) { undoTimer.Stop(); return; }
        Undo.Content = $"撤销删除（{Math.Ceiling((op.NotBefore - now).TotalSeconds)} 秒）";
        if (!undoTimer.IsEnabled) undoTimer.Start();
    }

    private void UndoClick(object sender, RoutedEventArgs e) => Protect(() =>
    {
        if (deleteDelay != null) { deleteDelay.Cancel(); return; }
        if (undoId == null) return;
        workspace.Undo(undoId.Value, DateTimeOffset.UtcNow);
        RefreshList();
        Message.Text = "记录已恢复。";
    });

    private void CancelClick(object sender, RoutedEventArgs e) => Protect(() =>
    {
        if (current != null) workspace.Queue.DiscardDraft(current.ItemId);
        ClearForm();
        RefreshList();
        Message.Text = Hint;
    });

    private void NewTaskClick(object sender, RoutedEventArgs e) => New(false);
    private void NewEventClick(object sender, RoutedEventArgs e) => New(true);
    private void AllClick(object sender, RoutedEventArgs e) => Open(new());
    private void TodayClick(object sender, RoutedEventArgs e) => Open(new(Day: DateTime.Today));
    private void NextClick(object sender, RoutedEventArgs e) => Open(new(Day: (filter ?? DateTime.Today).AddDays(1)));
    private void PreviousClick(object sender, RoutedEventArgs e) => Open(new(Day: (filter ?? DateTime.Today).AddDays(-1)));
}
