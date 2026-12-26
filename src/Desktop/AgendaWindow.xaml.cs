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
    bool NewEvent = false, bool? Completed = null, long? Revision = null, bool Partial = false);

internal partial class AgendaWindow : Window
{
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
    private bool loading, dirty;
    private string Hint => workspace.Local ? "仅保存在本机演示区。草稿自动保存，按 Ctrl+S 提交修改。" :
        "草稿仅保存在本机。每次写入前会单独确认。";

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
                HasDue.IsEnabled = Notes.IsEnabled = false;
            }
        }
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        Message.Text = Hint;
        Search.TextChanged += (_, _) => RefreshList();
        // Ignore template controls (date display, popup toggle) that change when first rendered.
        foreach (var text in new[] { Subject, Notes, Place, StartTime, EndTime })
            text.TextChanged += (_, _) => Edited();
        foreach (var box in new[] { AllDay, HasDue, Done })
        {
            box.Checked += (_, _) => Edited();
            box.Unchecked += (_, _) => Edited();
        }
        Source.SelectionChanged += (_, _) =>
        {
            if (loading || current == null || Source.SelectedIndex < 0) return;
            if (current.Data.SourceId.Length != 0) { Edited(); return; }
            // Without a default, choose a destination before starting a draft.
            current = current with { Data = current.Data with { SourceId = sourceIds[Source.SelectedIndex] } };
            SourceHint.Text = "";
            Fields.IsEnabled = Save.IsEnabled = workspace.CanEdit(current);
            Message.Text = Fields.IsEnabled ? Hint : "来源已变化，请重新核对。";
            if (Fields.IsEnabled) Dispatcher.BeginInvoke(() => Subject.Focus());
        };
        foreach (var picker in new[] { StartDate, EndDate, Due })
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
        EndLabel.Text = AllDay.IsChecked == true ? "最后一天" : "结束";
    }

    internal void Open(EditorRequest request)
    {
        if (!FlushChanges()) return;
        Search.Clear();
        filter = request.Day?.Date;
        if (request.NewTask || request.NewEvent) New(request.NewEvent);
        else if (request.Id is { } id)
        {
            SelectItem(id);
            if (request.Completed is not { } done || workspace.Local) return;
            if (current == null || current.ItemId.ToString("N") != id || current.ExpectedRevision != request.Revision ||
                current.Data.When != null || !Fields.IsEnabled || workspace.Queue.Drafts.Any(d => d.ItemId == current.ItemId))
            {
                Message.Text = "条目已变化或已有草稿。请先核对当前内容。";
                return;
            }
            Done.IsChecked = done;
            Message.Text = "这只是待办预览。点「核对并保存」并确认后才会写入 Outlook。";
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
            return first < filter.Value.AddDays(1) && after > filter.Value;
        }
        return workspace.Queue.Items.Where(r => !r.Value.Deleted && r.Value.Link?.Missing != true &&
            workspace.Visible(r.Value.Data.SourceId) && OnDate(r.Value.Data) &&
            r.Value.Data.Title.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase));
    }

    internal void RefreshList()
    {
        if (loading) return;
        Items.Children.Clear();
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Day.Content = filter?.ToString("M月d日 ddd", Dates.Chinese) ?? "今天";
        var drafts = workspace.Queue.Drafts.Where(d => workspace.Visible(d.Data.SourceId) &&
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
        var details = data.When is { } w ? w.AllDay ? $"{w.Start:M/d}  全天" : $"{w.Start.LocalDateTime:M/d  HH:mm} – {w.End.LocalDateTime:HH:mm}"
            : data.Completed ? "已完成" : data.DueDate?.ToString("M/d 截止") ?? "无日期";
        var content = new StackPanel();
        content.Children.Add(label);
        var status = workspace.Pending(change.ItemId);
        var suffix = status != null ? "  ·  " + StateText(status.State)
            : recurring ? "  ·  重复 · 只读" : !draft && !workspace.CanEdit(change) ? "  ·  只读" : "";
        content.Children.Add(new TextBlock { Text = details + "  ·  " + workspace.Name(data.SourceId) + suffix,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Palette.Color("#66666E"), FontSize = 12, Margin = new Thickness(0, 3, 0, 0) });
        wrap.Children.Add(content);
        var button = new Button { Content = wrap, Foreground = Brushes.Black, Margin = new Thickness(0, 0, 6, 5),
            Padding = new Thickness(10, 8, 8, 8), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = selected ? Palette.Color("#DDEBFC") : Brushes.White };
        AutomationProperties.SetName(button, (draft ? "草稿 " : recurring ? "查看重复日程 " : "打开 ") + title);
        button.Click += (_, _) => SelectItem(change.ItemId.ToString("N"));
        Items.Children.Add(button);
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
                workspace.Queue.Item(item.ItemId)?.Value.Link?.Observed is { Editable: true })
                item = workspace.ReopenConflict(conflict);
            LoadForm(item);
        }
        catch (ChangeRejected) { Message.Text = "这条记录已改变，请重新选择。"; RefreshList(); }
        catch (Exception error) when (App.IsStorageError(error))
        {
            Message.Text = "无法恢复冲突草稿。请检查磁盘空间后重新核对。";
        }
    }

    private void New(bool calendar)
    {
        if (!FlushChanges()) return;
        var target = calendar ? workspace.Calendar : workspace.TaskList;
        if ((calendar ? workspace.WritableCalendars : workspace.TaskLists).Length == 0)
        {
            Message.Text = calendar ? "请在 iCloud 窗口勾选可写日历并读取。" : "请先勾选 Outlook 清单并读取。";
            RefreshList();
            return;
        }
        var day = filter ?? DateTime.Today;
        var start = day.AddHours(9);
        var data = calendar
            ? new ItemData(target ?? "", "", When: new(start, start.AddHours(1), DemoWorkspace.Zone))
            : new ItemData(target ?? "", "", DueDate: !workspace.Local || filter == null ? null : DateOnly.FromDateTime(day));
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
        Heading.Text = IsRecurring(item) ? "查看重复日程" : (newItem ? "新建" : "编辑") + (calendar ? "日程" : "待办");
        bool choosing = newItem && data.SourceId.Length == 0;
        sourceIds = newItem ? calendar ? workspace.WritableCalendars : workspace.TaskLists : [data.SourceId];
        if (!choosing && !sourceIds.Contains(data.SourceId)) sourceIds = [data.SourceId];
        Source.ItemsSource = sourceIds.Select(workspace.Name).ToArray();
        Source.SelectedIndex = Array.IndexOf(sourceIds, data.SourceId);
        SourceHint.Text = choosing ? calendar ? "请选择日历" : "请选择清单" : "";
        var pending = workspace.Pending(item.ItemId);
        Fields.IsEnabled = workspace.CanEdit(item);
        Source.IsEnabled = choosing || newItem && Fields.IsEnabled && sourceIds.Length > 1;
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
        ReminderInfo.Text = ReminderText.Describe(data.ReminderMinutes, data.UnresolvedReminder);
        ReminderInfo.Visibility = ReminderInfo.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Notes.Text = data.Notes ?? "";
        Done.IsChecked = data.Completed;
        HasDue.IsChecked = data.DueDate.HasValue;
        TaskReminder.Text = ReminderText.Task(data.RemindAt, data.UnresolvedReminder);
        TaskReminder.Visibility = TaskReminder.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Due.SelectedDate = data.DueDate?.ToDateTime(TimeOnly.MinValue) ?? filter ?? DateTime.Today;
        if (data.When is { } w)
        {
            AllDay.IsChecked = w.AllDay;
            StartDate.SelectedDate = w.AllDay ? w.Start.Date : w.Start.LocalDateTime.Date;
            EndDate.SelectedDate = w.AllDay ? w.End.Date.AddDays(-1) : w.End.LocalDateTime.Date;
            StartTime.Text = w.AllDay ? "09:00" : w.Start.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            EndTime.Text = w.AllDay ? "10:00" : w.End.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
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
        Form.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Visible;
    }

    private static DateTimeOffset Instant(DateTime? day, string clock)
    {
        if (day == null || !TimeOnly.TryParseExact(clock.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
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
        var nextNotes = workspace.Local ? Notes.Text : Notes.Text.ReplaceLineEndings("\n");
        var data = old with { Title = Subject.Text == old.Title ? old.Title : Subject.Text.Trim(),
            Notes = nextNotes == (old.Notes ?? "") ? old.Notes : string.IsNullOrWhiteSpace(nextNotes) ? null : nextNotes };
        if (data.When != null)
        {
            bool full = AllDay.IsChecked == true;
            var from = Instant(StartDate.SelectedDate, full ? "00:00" : StartTime.Text);
            var until = Instant(full ? EndDate.SelectedDate?.AddDays(1) : EndDate.SelectedDate,
                full ? "00:00" : EndTime.Text);
            if (until <= from) throw new FormatException("结束时间需晚于开始时间。");
            if (Source.SelectedIndex < 0) throw new ChangeRejected("TARGET_REQUIRED");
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
                until = ConvertTime(until, prior.End);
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
                DueDate = HasDue.IsChecked == true ? DateOnly.FromDateTime(Due.SelectedDate!.Value) : null };
        }
        return current with { Data = data };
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
        if (row == null || row.Value.Deleted || row.Revision != edit.ExpectedRevision ||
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
        var preview = new ConfirmWindow(workspace.Provider, workspace.Name(change.Data.SourceId), change) { Owner = this };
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
            if (result.State == DispatchState.Conflict && workspace.Queue.Item(id)?.Value.Link?.Observed is { Editable: true })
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

    private void DeleteClick(object sender, RoutedEventArgs e) => Protect(() =>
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
