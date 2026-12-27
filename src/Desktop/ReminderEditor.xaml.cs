using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class ReminderEditor : Window
{
    private sealed record Level(int Key, string Value)
    {
        public override string ToString() => Value;
    }

    private readonly ReminderManager manager;
    private readonly Func<ReminderChange, CancellationToken, Task<ReminderBatch>> write;
    private readonly CancellationTokenSource closing = new();
    private ReminderTarget target;
    private ReminderItem? current;
    private ReminderItem? parent;
    private ReminderImage? image;
    private object?[] original = [];
    private string? back;
    private string originalTags = "";
    private bool loading, saving, issue, allowClose;
    private readonly RepeatPicker repeat;
    private bool Editable => target.Writable && current?.Editable != false;
    internal bool Dirty => !original.SequenceEqual(State());
    internal bool SavingChanges => saving;

    internal ReminderEditor(ReminderManager manager, ReminderTarget target, ReminderItem? item,
        Func<ReminderChange, CancellationToken, Task<ReminderBatch>> write, TaskFilter filter = TaskFilter.All,
        ReminderItem? copy = null, bool? dark = null)
    {
        this.manager = manager;
        this.target = target;
        this.write = write;
        InitializeComponent();
        MacFrame.EditorTheme(this, dark ?? Widgets.Palette.SystemDark);
        var wheel = new ClockWheel(time => { At.Text = time.ToString("HH:mm", CultureInfo.InvariantCulture); At.SelectAll(); });
        wheel.Bind(At, this, Scroll);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        Save.Click += async (_, _) => await SubmitAsync(true);
        Dismiss.Click += (_, _) => Cancel();
        ReadAgain.Click += async (_, _) => await ReloadAsync();
        Closing += (_, e) => { if (!allowClose && (saving || !Discard())) e.Cancel = true; };
        Closed += (_, _) => { closing.Cancel(); closing.Dispose(); };
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape && wheel.Dismiss()) { e.Handled = true; return; }
            if (e.Key == Key.Escape && !Due.IsDropDownOpen && !Lists.IsDropDownOpen && !Priority.IsDropDownOpen && !Repeat.IsDropDownOpen)
            {
                e.Handled = true;
                Cancel();
            }
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && Save.IsEnabled)
            {
                e.Handled = true;
                await SubmitAsync(true);
            }
        };
        Due.DateValidationError += (_, e) => { e.ThrowException = false; ShowProblem("date"); };
        foreach (var field in new[] { UseDate, UseTime, Urgent, UsePlace })
        {
            field.Checked += OptionsChanged;
            field.Unchecked += OptionsChanged;
        }
        PickTags.Click += (_, _) => SelectTags();
        Subtasks.Click += (_, _) => ExpandChildren(ChildArea.Visibility == Visibility.Collapsed);
        CreateSubtask.Click += async (_, _) => await NavigateAsync(null);
        Lists.SelectionChanged += (_, _) => SetListColor();
        repeat = new RepeatPicker(Repeat, true, () => (Due.SelectedDate ?? DateTime.Today, UseTime.IsChecked != true));
        repeat.Changed += () =>
        {
            if (loading || !Repeat.IsEnabled || repeat.Value == null) return;
            UseDate.IsChecked = true;
            if (repeat.Value.StartsWith("FREQ=HOURLY")) UseTime.IsChecked = true;
        };
        PickImage.Click += (_, _) => AddImage();
        RemoveImage.Click += (_, _) => SetImage(null, null);
        Populate(item, null, filter, copy);
        Loaded += (_, _) => { if (item == null) TitleInput.Focus(); };
    }

    private void Populate(ReminderItem? item, ReminderItem? parentItem, TaskFilter filter = TaskFilter.All,
        ReminderItem? copy = null)
    {
        loading = true;
        current = item;
        parent = parentItem;
        issue = false;
        var data = item ?? copy;
        var editing = Editable;
        var batch = target.Account.View!;
        bool cloud = batch.Backend == "cloudkit";
        bool changeSchedule = editing && (item?.CanSchedule ?? true) && (!cloud || item == null || item.Urgent != null);
        Headline.Text = item != null ? "详细信息" : parent != null ? "新建子任务" : "新建提醒事项";
        Dismiss.Content = back != null ? "\uE72B" : "\uE711";
        Dismiss.ToolTip = back != null ? "返回上级" : "取消";
        ParentTitle.Visibility = parent != null ? Visibility.Visible : Visibility.Collapsed;
        ParentTitle.Text = parent == null ? "" : "子任务  ·  " + parent.Title;
        Notice.Visibility = ReadAgain.Visibility = Visibility.Collapsed;
        Save.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        Save.IsEnabled = editing;
        TitleInput.IsReadOnly = NotesInput.IsReadOnly = !editing;
        TitleInput.Text = data?.Title ?? "";
        NotesInput.Text = data?.Notes ?? "";
        UrlInput.IsReadOnly = !editing || item?.CanUrl == false;
        UrlInput.Text = data?.Url ?? "";
        UrlInput.Tag = item?.CanUrl == false ? "请在 Apple 设备查看附件" : "URL";
        repeat.Set(data?.Repeat, item is { Recurring: true, Repeat: null });
        Repeat.IsEnabled = changeSchedule && cloud && item?.Completed != true && item is not { Recurring: true, Repeat: null };
        UseDate.IsEnabled = UseTime.IsEnabled = Due.IsEnabled = At.IsEnabled = changeSchedule;
        var date = data?.DueDate?.ToDateTime(TimeOnly.MinValue);
        var clock = ReminderFields.Clock(data);
        if (filter is TaskFilter.Today or TaskFilter.Scheduled) date ??= DateTime.Today;
        if (filter == TaskFilter.Urgent && batch.CanUrgent)
        {
            var next = ReminderFields.NextHour(DateTime.Now, null);
            date = next.Date;
            clock = TimeOnly.FromDateTime(next);
        }
        UseDate.IsChecked = date != null;
        Due.SelectedDate = date;
        UseTime.IsChecked = clock != null;
        At.Text = clock?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
        Urgent.IsChecked = item?.Urgent == true || filter == TaskFilter.Urgent && batch.CanUrgent;
        Urgent.IsEnabled = editing && (item?.CanUrgent ?? batch.CanUrgent)
            && (changeSchedule || item?.Time != null || item?.Urgent == true);
        UnknownUrgent.Visibility = cloud && item is { Urgent: null } ? Visibility.Visible : Visibility.Collapsed;
        UrgentHelp.Text = !cloud ? "旧版提醒事项不提供紧急闹钟。" :
            item is { Urgent: null } ? "未能确认原闹钟，已保留原有设置。请重新读取。" :
            !batch.CanUrgent ? ReminderInfo.Message("person") : "将此提醒事项标注为紧急以设定闹钟。";
        Flag.IsChecked = data?.Flagged == true || cloud && filter == TaskFilter.Flagged;
        Flag.IsEnabled = editing && cloud && (item == null || item.Flagged != null);
        var levels = new[] { 0, 9, 5, 1, data?.Priority ?? 0 }.Distinct().Select(p => new Level(p, ReminderInfo.Priority(p))).ToArray();
        Priority.ItemsSource = levels;
        Priority.SelectedValue = data?.Priority ?? 0;
        Priority.IsEnabled = editing;
        var choices = manager.Targets.Where(t => t.Account == target.Account &&
            (t.List.Id == target.List.Id || t.Writable)).ToArray();
        Lists.ItemsSource = choices;
        Lists.SelectedItem = choices.Single(t => t.List.Id == target.List.Id);
        Lists.IsEnabled = editing && (cloud || item == null) && choices.Length > 1 && parent == null && item?.ParentId == null && item?.HasChildren != true && item?.Recurring != true;
        TagsInput.IsReadOnly = !editing || !cloud || item?.CanTags == false;
        originalTags = TagsInput.Text = string.Join(" ", data?.Tags.Select(t => "#" + t) ?? []);
        PickTags.IsEnabled = !TagsInput.IsReadOnly;
        ExpandChildren(false);
        ChildItems.Children.Clear();
        var children = item == null ? [] : manager.Children(item);
        ChildCount.Text = children.Length.ToString(CultureInfo.CurrentCulture);
        Subtasks.IsEnabled = children.Length > 0 || editing && cloud && parent == null && item?.ParentId == null;
        CreateSubtask.Visibility = editing && cloud && parent == null && item?.ParentId == null ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in children)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = (child.Completed ? "✓  " : "○  ") + child.Title, TextTrimming = TextTrimming.CharacterEllipsis },
                Style = (Style)FindResource("TextAction"), HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            button.Click += async (_, _) => await NavigateAsync(child.Id);
            ChildItems.Children.Add(button);
        }
        UsePlace.IsChecked = item?.Location != null;
        UsePlace.IsEnabled = Place.IsEnabled = editing && cloud && (item?.CanLocation ?? true);
        PlaceName.Text = item?.Location?.Name ?? "";
        Latitude.Text = item?.Location?.Lat.ToString(CultureInfo.InvariantCulture) ?? "";
        Longitude.Text = item?.Location?.Lon.ToString(CultureInfo.InvariantCulture) ?? "";
        Radius.Text = (item?.Location?.Radius ?? 100).ToString(CultureInfo.InvariantCulture);
        Proximity.SelectedIndex = item?.Location?.Leaving == true ? 1 : 0;
        Messaging.IsChecked = item?.Messaging == true;
        PickImage.IsEnabled = editing && cloud;
        ImageLabel.Text = PickImage.IsEnabled ? "添加图像…" : "图像";
        ImageCount.Text = item?.ImageCount > 0 ? $"{item.ImageCount} 张" : "";
        SetImage(null, null);
        Footer.Text = target.Label + (editing ? "  ·  保存后同步到 iCloud" : "  ·  只读");
        if (!editing) ShowNotice(!target.Account.Live ? ReminderInfo.Message(target.Account.Error) :
            batch.Backend == "legacy" ? "可在「连接 iCloud 提醒事项」中为旧版清单启用编辑。" : item?.Recurring == true ? "重复提醒事项请在 Apple 设备上编辑。" :
            "包含暂不支持修改的设置，内容已保留。", !target.Account.Live);
        else if (item is { Recurring: true, Repeat: null })
            ShowNotice("此项目包含未识别的重复条件。可以编辑标题和备注，重复条件将保留。");
        else if (!changeSchedule) ShowNotice("包含其他闹钟或未确认的设置，日期与时间仅供查看。");
        UpdateOptions();
        Scroll.ScrollToHome();
        loading = false;
        original = State();
    }

    internal void Prefill(ReminderSeed seed)
    {
        loading = true;
        TitleInput.Text = seed.Title;
        NotesInput.Text = seed.Notes;
        UseDate.IsChecked = true;
        Due.SelectedDate = seed.Day;
        UseTime.IsChecked = seed.Time != null;
        if (seed.Time is { } time) At.Text = time.ToString("HH:mm", CultureInfo.InvariantCulture);
        UpdateOptions();
        loading = false;
    }

    private object?[] State() =>
        [TitleInput.Text, NotesInput.Text, UrlInput.Text, UseDate.IsChecked, Due.SelectedDate, UseTime.IsChecked,
         At.Text, Urgent.IsChecked, Flag.IsChecked, Priority.SelectedValue, Lists.SelectedItem, TagsInput.Text,
         UsePlace.IsChecked, PlaceName.Text, Latitude.Text, Longitude.Text, Radius.Text, Proximity.SelectedIndex, repeat.Value, image];

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        loading = true;
        if (sender == UseDate && UseDate.IsChecked != true)
        {
            UseTime.IsChecked = Urgent.IsChecked = false;
            if (Repeat.IsEnabled) repeat.Set(null);
        }
        if (sender == UseTime && UseTime.IsChecked != true) Urgent.IsChecked = false;
        if (Urgent.IsChecked == true) UseTime.IsChecked = true;
        if (UseTime.IsChecked == true)
        {
            var date = UseDate.IsChecked == true && Due.SelectedDate is { } d ? DateOnly.FromDateTime(d) : (DateOnly?)null;
            var next = ReminderFields.NextHour(DateTime.Now, date);
            if (At.Text.Length == 0 || sender == Urgent && TimeBox.Visibility == Visibility.Collapsed)
            {
                At.Text = next.ToString("HH:mm", CultureInfo.InvariantCulture);
                Due.SelectedDate = next.Date;
            }
            UseDate.IsChecked = true;
        }
        if (UseDate.IsChecked == true) Due.SelectedDate ??= DateTime.Today;
        UpdateOptions();
        loading = false;
    }

    private void UpdateOptions()
    {
        Due.Visibility = UseDate.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TimeBox.Visibility = UseTime.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Place.Visibility = UsePlace.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetListColor()
    {
        string? color = (Lists.SelectedItem as ReminderTarget)?.List.Color;
        ListColor.Background = Widgets.Palette.Color(color != null && SavedSubscription.ValidColor(color) ? color : "#FF9500");
    }

    private void ExpandChildren(bool expanded)
    {
        ChildArea.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ChildChevron.Text = expanded ? "\uE70D" : "\uE76C";
        if (expanded) ChildArea.BringIntoView();
    }

    private void SelectTags()
    {
        if (!Editable || target.Account.Batch == null) return;
        var menu = TagMenu();
        if (menu.Items.Count == 0) { TagsInput.Focus(); return; }
        PickTags.ContextMenu = menu;
        menu.IsOpen = true;
    }

    internal AppMenu TagMenu()
    {
        var menu = new AppMenu { PlacementTarget = PickTags, Placement = PlacementMode.Bottom, MaxHeight = 320 };
        var chosen = ReminderFields.SplitTags(TagsInput.Text).ToList();
        var names = (target.Account.Batch?.Tasks ?? []).Where(t => target.Account.Visible(t.SourceId))
            .SelectMany(t => t.Tags).Concat(chosen).Distinct(StringComparer.OrdinalIgnoreCase).Order();
        foreach (string name in names)
        {
            var entry = new MenuItem { Header = "#" + name, IsCheckable = true,
                IsChecked = chosen.Contains(name, StringComparer.OrdinalIgnoreCase), StaysOpenOnClick = true };
            entry.Click += (_, _) =>
            {
                if (entry.IsChecked) chosen.Add(name);
                else chosen.RemoveAll(t => t.Equals(name, StringComparison.OrdinalIgnoreCase));
                // Keep the original tag string intact as the source revision's baseline.
                TagsInput.Text = string.Join(" ", chosen.Select(t => "#" + t));
            };
            menu.Items.Add(entry);
        }
        return menu;
    }

    internal void FocusOn(string? field)
    {
        if (field == "tags") { TagsInput.BringIntoView(); TagsInput.Focus(); TagsInput.CaretIndex = TagsInput.Text.Length; }
        if (field == "date" && UseDate.IsEnabled)
        {
            UseDate.IsChecked = true;
            Due.BringIntoView();
            Due.IsDropDownOpen = true;
        }
        if (field == "children") ExpandChildren(true);
        if (field == "time" && UseTime.IsEnabled)
        {
            UseTime.IsChecked = true;
            At.BringIntoView(); At.Focus(); At.SelectAll();
        }
        if (field == "urgent" && Urgent.IsEnabled)
        {
            Urgent.IsChecked = Urgent.IsChecked != true;
            Urgent.BringIntoView(); Urgent.Focus();
        }
        if (field == "repeat" && Repeat.IsEnabled) { Repeat.BringIntoView(); Repeat.IsDropDownOpen = true; }
        if (field == "place" && UsePlace.IsEnabled)
        {
            UsePlace.IsChecked = true;
            PlaceName.BringIntoView(); PlaceName.Focus();
        }
        if (field == "flag" && Flag.IsEnabled)
        {
            Flag.IsChecked = Flag.IsChecked != true;
            Flag.BringIntoView(); Flag.Focus();
        }
        if (field == "priority" && Priority.IsEnabled) { Priority.BringIntoView(); Priority.IsDropDownOpen = true; }
        if (field == "image" && PickImage.IsEnabled) { PickImage.BringIntoView(); AddImage(); }
    }

    internal ReminderChange? BuildChange()
    {
        if (!Editable || issue) throw new ReminderException("readonly");
        DateOnly? date = null;
        TimeOnly? time = null;
        if (UseDate.IsChecked == true)
        {
            if (Due.SelectedDate is not { } selected) throw new ReminderException("date");
            date = DateOnly.FromDateTime(selected);
            if (UseTime.IsChecked == true)
            {
                if (!TimeOnly.TryParseExact(At.Text.Trim().Replace('：', ':'), ["HH:mm", "H:mm", "HHmm"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) throw new ReminderException("date");
                time = wall;
            }
        }
        static double Number(TextBox box) => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture,
            out double result) ? result : throw new ReminderException("location");
        var location = UsePlace.IsChecked == true ?
            new ReminderLocation(PlaceName.Text.Trim(), Number(Latitude), Number(Longitude),
                Number(Radius), Proximity.SelectedIndex == 1) : null;
        var selectedList = (ReminderTarget)Lists.SelectedItem;
        string notes = NotesInput.Text.ReplaceLineEndings("\n");
        if (current?.Notes.ReplaceLineEndings("\n") == notes) notes = current.Notes;
        var values = new ReminderFields(TitleInput.Text, notes, UrlInput.Text.Trim(), date, time,
            Urgent.IsChecked == true, Flag.IsChecked == true, (int)Priority.SelectedValue, selectedList.List.Id,
            TagsInput.Text == originalTags && current != null ? current.Tags : ReminderFields.SplitTags(TagsInput.Text),
            location, image);
        var changes = values.Changes(current);
        if (Repeat.IsEnabled && repeat.Value != null &&
            (date == null || repeat.Value.StartsWith("FREQ=HOURLY") && time == null))
            throw new ReminderException("date");
        if (Repeat.IsEnabled && repeat.Value != current?.Repeat) changes["repeat"] = repeat.Value;
        if (changes.Count == 0) return null;
        return current != null ? ReminderChange.Edit(current, changes) :
            ReminderChange.Create(selectedList.List.Id, changes, parent);
    }

    // Keep the draft visible when a connection is hidden or another device edits it.
    // Never bind a draft silently to a replacement account or a newer revision.
    internal void Advance(PendingReminder edit, ReminderBatch result)
    {
        if (closing.IsCancellationRequested || result.ChangedId is not { } id) return;
        if (edit.Change.Action == "createList" && edit.Key == target.List.Id &&
            result.Lists.SingleOrDefault(l => l.Id == id) is { } created)
        {
            target = new(target.Account, created);
            Lists.ItemsSource = null;
            Lists.ItemsSource = result.Lists.Where(l => target.Account.Visible(l.Id) && l.Writable)
                .Select(l => new ReminderTarget(target.Account, l)).ToArray();
            Lists.SelectedItem = target;
        }
        if (edit.Change.IsCatalog) return;
        var latest = result.Tasks.FirstOrDefault(t => t.Id == id);
        if (latest == null) return;
        if (parent?.Id == edit.ItemId && parent.Version == edit.Key) parent = latest;
        if (current?.Id == edit.ItemId && current.Version == edit.Key) current = latest;
        if (back == edit.ItemId) back = id;
    }

    internal void CheckSource()
    {
        if (saving || issue || !manager.Active || closing.IsCancellationRequested) return;
        var live = manager.Target(target.List.Id);
        if (live == null || !live.Account.CanStage)
        {
            Save.IsEnabled = Form.IsEnabled = false;
            ShowNotice(live == null ? "此清单已隐藏或断开。请恢复原连接再继续。" :
                ReminderInfo.Message(live.Account.Error), live != null);
            return;
        }
        if (current != null && manager.Item(current.Id)?.Version != current.Version ||
            parent != null && manager.Item(parent.Id)?.Version != parent.Version)
        {
            issue = true;
            Save.IsEnabled = false;
            ShowNotice(ReminderInfo.Message("conflict"), true);
            return;
        }
        if (!Form.IsEnabled)
        {
            Form.IsEnabled = true;
            Save.IsEnabled = Editable;
            if (Editable) Notice.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowNotice(string text, bool reload = false)
    {
        Feedback.Text = text;
        ReadAgain.Visibility = reload ? Visibility.Visible : Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
    }

    private void ShowProblem(string code)
    {
        if (code is "uncertain" or "conflict") issue = true;
        ShowNotice(ReminderInfo.Message(code), issue || !target.Account.Live);
    }

    private void Busy(bool value)
    {
        saving = value;
        Dismiss.IsEnabled = ReadAgain.IsEnabled = Form.IsEnabled = !value;
        Save.IsEnabled = !value && !issue && Editable;
    }

    internal async Task<bool> SubmitAsync(bool finish)
    {
        if (saving || !manager.Active || issue) return false;
        try
        {
            var change = BuildChange();
            if (change != null)
            {
                saving = true;
                var response = await write(change, closing.Token);
                if (!manager.Active || closing.IsCancellationRequested) return false;
                current = response.Tasks.Single(t => t.Id == response.ChangedId);
                target = manager.Target(current.SourceId) ?? throw new ReminderException("uncertain");
            }
            original = State();
            Busy(false);
            if (finish) ReturnOrClose();
            return true;
        }
        catch (OperationCanceledException) { if (!closing.IsCancellationRequested) ShowProblem("uncertain"); }
        catch (ReminderException ex) { ShowProblem(ex.Code); }
        finally { if (!closing.IsCancellationRequested) Busy(false); }
        return false;
    }

    private async Task ReloadAsync()
    {
        if (saving || !Discard()) return;
        try
        {
            Busy(true);
            await manager.RefreshAsync(target.Account, closing.Token);
            if (current != null && manager.Item(current.Id) is { } fresh &&
                manager.Target(fresh.SourceId) is { } live)
            {
                target = live;
                Populate(fresh, fresh.ParentId == null ? null : manager.Item(fresh.ParentId));
            }
            else
            {
                allowClose = true;
                Close();
            }
        }
        catch (OperationCanceledException) { }
        catch (ReminderException ex) { ShowProblem(ex.Code); }
        finally { if (!closing.IsCancellationRequested) Busy(false); }
    }

    private async Task NavigateAsync(string? id)
    {
        if (saving || !manager.Active || issue) return;
        if ((current == null || Dirty) && !await SubmitAsync(false)) return;
        if (current == null || manager.Item(current.Id) is not { } latest || manager.Target(latest.SourceId) is not { } next)
        {
            ShowProblem("conflict");
            return;
        }
        var child = id == null ? null : manager.Item(id);
        if (id != null && (child?.ParentId != latest.Id || child.SourceId != next.List.Id))
        {
            ShowProblem("conflict");
            return;
        }
        back = latest.Id;
        target = next;
        Populate(child, latest);
        TitleInput.Focus();
    }

    private bool Discard() => !Dirty || MessageBox.Show(this, "放弃尚未保存的更改？", "iCloud 提醒事项",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Cancel()
    {
        if (!saving && Discard()) ReturnOrClose();
    }

    private void ReturnOrClose()
    {
        if (back != null && manager.Item(back) is { } previous && manager.Target(previous.SourceId) is { } list)
        {
            back = null;
            target = list;
            Populate(previous, null);
            ExpandChildren(true);
        }
        else
        {
            allowClose = true;
            Close();
        }
    }

    internal void Suspend()
    {
        Due.IsDropDownOpen = Lists.IsDropDownOpen = Priority.IsDropDownOpen = Proximity.IsDropDownOpen = false;
        if (PickTags.ContextMenu != null) PickTags.ContextMenu.IsOpen = false;
        Hide();
    }
}
