using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed record EditorRequest(string? Id = null, DateTime? Day = null, bool NewTask = false, bool NewEvent = false);

internal partial class AgendaWindow : Window
{
    private readonly DemoWorkspace workspace;
    private readonly Action backup;
    private readonly Func<EditReview, ReviewAction> decide;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly DispatcherTimer undoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private ItemChange? current;
    private DateTime? filter;
    private Guid? undoId;
    private bool loading, dirty;
    private const string Hint = "仅保存在本机演示区。草稿自动保存，按 Ctrl+S 提交修改。";

    internal AgendaWindow(DemoWorkspace workspace, Action backup, Func<EditReview, ReviewAction>? decide = null)
    {
        this.workspace = workspace;
        this.backup = backup;
        this.decide = decide ?? Ask;
        InitializeComponent();
        FontFamily = WidgetFonts.Text;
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
        Source.SelectionChanged += (_, _) => Edited();
        foreach (var picker in new[] { StartDate, EndDate, Due })
            picker.SelectedDateChanged += (_, _) => Edited();
        saveTimer.Tick += (_, _) => FlushChanges();
        undoTimer.Tick += (_, _) => UpdateUndo();
        Closing += (_, e) => { if (!FlushChanges()) e.Cancel = true; };
        Closed += (_, _) => { saveTimer.Stop(); undoTimer.Stop(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && current != null)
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
        foreach (var dialog in OwnedWindows.OfType<ReviewWindow>().ToArray()) dialog.Close();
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
        else if (request.Id is { } id) SelectItem(id);
        else
        {
            ClearForm();
            RefreshList();
            if (filter != null)
            {
                Message.Text = "点选记录查看详情，或在这一天新增日程与待办。";
                if (!VisibleItems().Any()) New(true);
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
        return workspace.Queue.Items.Where(r => !r.Value.Deleted && OnDate(r.Value.Data) &&
            r.Value.Data.Title.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase));
    }

    internal void RefreshList()
    {
        if (loading) return;
        Items.Children.Clear();
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Day.Content = filter?.ToString("M月d日 ddd", Dates.Chinese) ?? "今天";
        var drafts = workspace.Queue.Drafts.Where(d =>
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
        var color = data.SourceId switch
        {
            DemoWorkspace.Work => "#2489DC", DemoWorkspace.Life => "#E12648", _ => "#FF8B25"
        };
        wrap.Children.Add(new Border { Background = Palette.Color(color), Width = 3, CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 2, 9, 2) });
        var title = string.IsNullOrWhiteSpace(data.Title) ? "未命名草稿" : data.Title;
        var label = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis };
        if (data.Completed) label.TextDecorations = TextDecorations.Strikethrough;
        var details = data.When is { } w ? w.AllDay ? $"{w.Start:M/d}  全天" : $"{w.Start.LocalDateTime:M/d  HH:mm} – {w.End.LocalDateTime:HH:mm}"
            : data.Completed ? "已完成" : data.DueDate?.ToString("M/d 截止") ?? "无日期";
        var content = new StackPanel();
        content.Children.Add(label);
        content.Children.Add(new TextBlock { Text = details + "  ·  " + DemoWorkspace.SourceName(data.SourceId),
            Foreground = Palette.Color("#66666E"), FontSize = 12, Margin = new Thickness(0, 3, 0, 0) });
        wrap.Children.Add(content);
        var button = new Button { Content = wrap, Foreground = Brushes.Black, Margin = new Thickness(0, 0, 6, 5),
            Padding = new Thickness(10, 8, 8, 8), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = selected ? Palette.Color("#DDEBFC") : Brushes.White };
        AutomationProperties.SetName(button, (draft ? "草稿 " : "打开 ") + title);
        button.Click += (_, _) => SelectItem(change.ItemId.ToString("N"));
        Items.Children.Add(button);
    }

    private void SelectItem(string id)
    {
        if (!FlushChanges()) return;
        var draft = workspace.Queue.Drafts.SingleOrDefault(d => d.ItemId.ToString("N") == id);
        try { LoadForm(draft ?? workspace.Edit(id)); }
        catch (ChangeRejected) { Message.Text = "这条记录已改变，请重新选择。"; RefreshList(); }
    }

    private void New(bool calendar)
    {
        if (!FlushChanges()) return;
        var day = filter ?? DateTime.Today;
        var start = day.AddHours(9);
        var data = calendar
            ? new ItemData(DemoWorkspace.Work, "", When: new(start, start.AddHours(1), DemoWorkspace.Zone))
            : new ItemData(DemoWorkspace.TaskSource, "", DueDate: filter == null ? null : DateOnly.FromDateTime(day));
        LoadForm(new(Guid.NewGuid(), Guid.NewGuid(), 0, data));
        Dispatcher.BeginInvoke(() => Subject.Focus());
    }

    private void LoadForm(ItemChange item)
    {
        loading = true;
        current = item;
        dirty = false;
        var data = item.Data;
        bool calendar = data.When != null;
        bool newItem = item.ExpectedRevision == 0;
        Heading.Text = (newItem ? "新建" : "编辑") + (calendar ? "日程" : "待办");
        Source.ItemsSource = calendar ? new[] { "工作", "生活" } : new[] { "个人任务" };
        Source.SelectedIndex = data.SourceId == DemoWorkspace.Life ? 1 : 0;
        Source.IsEnabled = calendar && newItem;
        Empty.Visibility = Visibility.Collapsed;
        Form.Visibility = Visibility.Visible;
        Delete.Visibility = newItem ? Visibility.Collapsed : Visibility.Visible;
        EventFields.Visibility = calendar ? Visibility.Visible : Visibility.Collapsed;
        TaskFields.Visibility = calendar ? Visibility.Collapsed : Visibility.Visible;
        Subject.Text = data.Title;
        Place.Text = data.Location ?? "";
        Notes.Text = data.Notes ?? "";
        Done.IsChecked = data.Completed;
        HasDue.IsChecked = data.DueDate.HasValue;
        Due.SelectedDate = data.DueDate?.ToDateTime(TimeOnly.MinValue) ?? filter ?? DateTime.Today;
        if (data.When is { } w)
        {
            AllDay.IsChecked = w.AllDay;
            StartDate.SelectedDate = w.AllDay ? w.Start.Date : w.Start.LocalDateTime.Date;
            EndDate.SelectedDate = w.AllDay ? w.End.Date.AddDays(-1) : w.End.LocalDateTime.Date;
            StartTime.Text = w.AllDay ? "09:00" : w.Start.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            EndTime.Text = w.AllDay ? "10:00" : w.End.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        Message.Text = Hint;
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
        var data = current!.Data with { Title = Subject.Text.Trim(),
            Notes = string.IsNullOrWhiteSpace(Notes.Text) ? null : Notes.Text };
        if (data.When != null)
        {
            bool full = AllDay.IsChecked == true;
            var from = Instant(StartDate.SelectedDate, full ? "00:00" : StartTime.Text);
            var until = Instant(full ? EndDate.SelectedDate?.AddDays(1) : EndDate.SelectedDate,
                full ? "00:00" : EndTime.Text);
            if (until <= from) throw new FormatException("结束时间需晚于开始时间。");
            data = data with { SourceId = Source.SelectedIndex == 1 ? DemoWorkspace.Life : DemoWorkspace.Work,
                Location = string.IsNullOrWhiteSpace(Place.Text) ? null : Place.Text.Trim(),
                When = new(from, until, DemoWorkspace.Zone, full) };
        }
        else
        {
            if (HasDue.IsChecked == true && Due.SelectedDate == null) throw new FormatException("请选择截止日期。");
            data = data with { Completed = Done.IsChecked == true,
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
            Message.Text = error.Code == "INVALID_INPUT" ? "请检查标题和时间。" : "记录已经变化，请保留草稿并重新核对。";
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

    private void SaveClick(object sender, RoutedEventArgs e) => Protect(() =>
    {
        if (current == null) return;
        var change = ReadForm();
        if (string.IsNullOrWhiteSpace(change.Data.Title)) throw new FormatException("请填写标题。");
        var review = workspace.Review(change);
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
                        LoadForm(workspace.CopyDeletedDraft(review));
                        Protect(backup);
                        Message.Text = "已另存为新草稿。核对后点保存。";
                        return;
                    case ReviewAction.Local: choice = ConflictChoice.Local; break;
                    case ReviewAction.Latest: choice = ConflictChoice.Latest; break;
                    default: Message.Text = "草稿已保留。"; return;
                }
            }
            change = workspace.Resolve(review, choice);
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
        workspace.Apply(change, DateTimeOffset.UtcNow);
        saveTimer.Stop();
        LoadForm(workspace.Edit(change.ItemId.ToString("N")));
        Message.Text = review == null ? "已保存到本机演示区。" : "已合并并保存到本机演示区。";
    });

    private void DeleteClick(object sender, RoutedEventArgs e) => Protect(() =>
    {
        if (current == null || current.ExpectedRevision == 0) return;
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
