using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed record ReminderSeed(string Title, string Notes, DateTime Day, TimeOnly? Time);

internal partial class EventSheet : Window
{
    private sealed record SourceChoice(string Id, string Name, Brush Color);
    private sealed record MinutesChoice(int? Value, string Name)
    {
        public override string ToString() => Name;
    }

    private EditorSession? session;
    private Appointment? appointment;
    private IReadOnlyList<Appointment> events;
    private ItemChange original;
    private RemoteItem? remote;
    private readonly RepeatPicker repeat;
    private bool canEdit, awaiting;
    private readonly bool isSubscription;
    private readonly DispatcherTimer draftTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly ComboBox[] alarms;
    private bool loading, editing, series, closing, draftSaved;
    private object?[] initial = [];
    private DateTime? lastStart;
    private ItemData baseline;
    private int?[] priorTimes = new int?[4];
    private readonly List<ClockWheel> wheels = [];

    internal bool Busy { get; private set; }
    internal bool Dirty => !closing && (editing || canEdit) && !FormState().SequenceEqual(initial);
    internal bool WaitingForCalendar => awaiting && !editing && !closing && !Dirty && !Busy && !suspended &&
        !Interaction.IsCancellationRequested;
    internal string? ReviewId { get; private set; }
    internal bool ReminderAvailable { get => Reminder.IsEnabled; set => Reminder.IsEnabled = value; }
    internal ReminderSeed? RequestedReminder { get; private set; }
    internal string? NextAppointment { get; private set; }
    internal DateTime? NextOccurrence { get; private set; }
    private bool LocalSeries => session?.Local == true && appointment?.Options?.Repeat != null;
    internal Action? Backup { get; init; }
    internal Action<string>? Unsubscribe { get; init; }
    internal Func<string, CancellationToken, Task<bool>>? WaitForUndo { get; init; }
    internal CancellationToken Interaction { get; set; }
    internal bool ReminderNotesAvailable { get; set; } = true;
    private bool New => appointment == null;
    private static Visibility Visible(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;

    internal EventSheet(EditorSession? session, EditorRequest request, Appointment? appointment,
        IReadOnlyList<Appointment> events, bool? dark = null, bool pendingRead = false)
    {
        this.session = session;
        this.appointment = appointment;
        this.events = events;
        isSubscription = appointment?.SourceId.StartsWith("ics:", StringComparison.Ordinal) == true;
        if (appointment == null)
        {
            if (!request.NewEvent || session == null || session.WritableCalendars.Length == 0)
                throw new ChangeRejected("TARGET_REQUIRED");
            string? id = request.Destination != null && session.WritableCalendars.Contains(request.Destination)
                ? request.Destination : request.Destination == null ? session.Calendar : null;
            if (request.Destination == null && id == null && session.WritableCalendars.Length == 1) id = session.WritableCalendars[0];
            DateTime today = DateTime.Now;
            var day = request.Day?.Date ?? today.Date;
            var start = day.Add(request.AllDay ? TimeSpan.Zero : request.Clock?.ToTimeSpan() ?? TimeSpan.FromHours(today.Hour));
            var duration = request.Duration ?? (request.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));
            if (duration < TimeSpan.Zero || duration.Ticks > DateTime.MaxValue.Ticks - start.Ticks ||
                request.AllDay && (duration == TimeSpan.Zero || duration.Ticks % TimeSpan.TicksPerDay != 0))
                throw new ChangeRejected("INVALID_INPUT");
            var end = start.Add(duration);
            original = new(Guid.NewGuid(), Guid.NewGuid(), 0, new(id ?? "", request.SeedTitle ?? "", request.SeedNotes,
                When: new(start, end, DemoWorkspace.Zone, request.AllDay)));
            canEdit = true;
        }
        else if (session != null)
        {
            original = session.Edit(appointment.Id);
            remote = session.Queue.Item(original.ItemId)?.Value.Link?.Base;
            canEdit = session.CanEdit(original) && !session.Queue.Drafts.Any(d => d.ItemId == original.ItemId);
            awaiting = !session.Local && session.AwaitingCalendar(original.ItemId);
        }
        else
        {
            awaiting = pendingRead && !isSubscription;
            original = new(Guid.NewGuid(), Guid.Empty, appointment.Revision,
                new(appointment.SourceId, appointment.Title, appointment.Notes,
                    When: new(appointment.Start, appointment.End, appointment.Zone ?? DemoWorkspace.Zone, appointment.AllDay),
                    Location: appointment.Location, ReminderMinutes: appointment.ReminderMinutes,
                    UnresolvedReminder: appointment.UnresolvedReminder, Options: appointment.Options));
        }
        baseline = original.Data;
        InitializeComponent();
        MacFrame.EditorTheme(this, dark ?? Palette.SystemDark);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 18);
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 18);
        alarms = [First, Second, Third];
        repeat = new RepeatPicker(Repeat, false, RepeatAnchor);
        repeat.Changed += Change;
        Subject.TextChanged += (_, _) => Change();
        Notes.TextChanged += (_, _) => Change();
        Location.TextChanged += (_, _) => Change();
        Url.TextChanged += (_, _) => Change();
        StartDay.SelectedDateChanged += (_, _) => StartChanged();
        StartClock.LostKeyboardFocus += (_, _) => StartChanged();
        foreach (var clock in new[] { StartClock, EndClock })
        {
            var wheel = new ClockWheel(time =>
            {
                clock.Text = time.ToString("HH:mm", CultureInfo.InvariantCulture);
                if (clock == StartClock) StartChanged();
                clock.SelectAll();
            });
            wheels.Add(wheel);
            wheel.Bind(clock, this, Scroll);
            clock.TextChanged += (_, _) => Change();
            clock.PreviewKeyDown += ClockKey;
            clock.GotKeyboardFocus += (_, _) => clock.SelectAll();
            clock.ToolTip = "单击滚动选取，或输入 24 小时制时间。用 ↑ ↓ 调整 5 分钟，按住 Shift 调整 1 小时";
        }
        EndDay.SelectedDateChanged += (_, _) => Change();
        AllDay.Click += (_, _) => SetAllDay();
        Sources.SelectionChanged += (_, _) => { if (!loading) { ColorAndMove(); Change(); } };
        foreach (var field in alarms.Append(Travel)) field.SelectionChanged += TimeSelected;
        ThisOne.Click += (_, _) => SwitchScope(false);
        Entire.Click += (_, _) => SwitchScope(true);
        ConfigureFiles();
        Edit.Click += (_, _) => BeginEdit();
        ReviewChanges.Click += (_, _) =>
        {
            if (Busy || suspended || closing || session?.CanReviewCalendar(original.ItemId) != true) return;
            ReviewId = appointment?.Id;
            Done();
        };
        Dismiss.Click += (_, _) => Cancel();
        Delete.Click += async (_, _) => await CommitAsync(true);
        Save.Click += async (_, _) => await CommitAsync(false);
        Reminder.Click += (_, _) => SwitchToReminder();
        Expand.Click += (_, _) =>
        {
            bool full = double.IsInfinity(ReadNotes.MaxHeight);
            ReadNotes.MaxHeight = full ? 96 : double.PositiveInfinity;
            Expand.Content = full ? "更多内容" : "收起";
        };
        Scroll.ScrollChanged += (_, _) => UpdateHeader();
        draftTimer.Tick += (_, _) => { draftTimer.Stop(); FlushDraft(); };
        Closing += BeforeClose;
        Closed += (_, _) => draftTimer.Stop();
        PreviewKeyDown += KeyPressed;
        ShowForm(New || request.StartEditing && canEdit && request.Revision == appointment?.Revision);
        if (appointment != null && canEdit && request.Revision == appointment.Revision &&
            request is { Day: { } date, Duration: { } length } && length >= TimeSpan.Zero &&
            request.AllDay == appointment.AllDay &&
            (request.AllDay ? length > TimeSpan.Zero && length.Ticks % TimeSpan.TicksPerDay == 0 : request.Clock.HasValue))
        {
            var begin = date.Date.Add(request.AllDay ? TimeSpan.Zero : request.Clock!.Value.ToTimeSpan());
            if (length.Ticks <= DateTime.MaxValue.Ticks - begin.Ticks)
            {
                ShowForm(true);
                loading = true;
                var finish = begin.Add(length);
                StartDay.SelectedDate = begin.Date;
                EndDay.SelectedDate = request.AllDay ? finish.Date.AddDays(-1) : finish.Date;
                if (!request.AllDay)
                {
                    StartClock.Text = begin.ToString("HH:mm", CultureInfo.InvariantCulture);
                    EndClock.Text = finish.ToString("HH:mm", CultureInfo.InvariantCulture);
                }
                lastStart = begin;
                loading = false;
                Change();
            }
        }
        Loaded += (_, _) =>
        {
            if (editing) Subject.Focus();
            else if (ReadNotes.Visibility == Visibility.Visible)
                Expand.Visibility = Visible(ReadNotes.LineCount > 4 || ReadNotes.ExtentHeight > ReadNotes.ViewportHeight + 1);
        };
    }

    private void UpdateHeader()
    {
        if (New) return;
        CompactTitle.Text = editing ? "编辑日程" : Scroll.VerticalOffset > 22 ? original.Data.Title : "";
    }

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (Busy) return;
        if (e.Key == Key.Escape && wheels.Any(wheel => wheel.Dismiss())) { e.Handled = true; return; }
        if (e.Key == Key.Escape && !StartDay.IsDropDownOpen && !EndDay.IsDropDownOpen &&
            !alarms.Append(Travel).Append(Sources).Append(Repeat).Any(x => x.IsDropDownOpen))
        {
            e.Handled = true;
            Cancel();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter && Save.IsEnabled)
        {
            e.Handled = true;
            await CommitAsync(false);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.E && Edit.IsVisible)
        {
            e.Handled = true;
            BeginEdit();
        }
    }

    internal void BeginEdit()
    {
        if (!canEdit || Busy || editing) return;
        if (Dirty) { editing = true; ToggleEditing(); Change(); }
        else ShowForm(true);
        Subject.Focus();
    }

    internal void SwitchScope(bool entire)
    {
        if (series == entire || !editing || Busy || remote?.SeriesMaster == null || !DiscardChanges()) return;
        series = entire;
        ShowForm(true);
    }

    internal void RefreshVerification(EditorSession next, IReadOnlyList<Appointment> fresh)
    {
        // Only replace the passive preview that was waiting for this very item.
        // In particular never rebase an open edit, or reuse its old revision.
        if (!WaitingForCalendar || next.Local || session != null && !ReferenceEquals(session.Queue, next.Queue) ||
            appointment == null || !Guid.TryParseExact(appointment.Id, "N", out var id) ||
            next.AwaitingCalendar(id)) return;
        if (next.RestoredCreation(id) is { } draft && draft.Data == original.Data)
        {
            session = next;
            awaiting = false;
            ToggleEditing();
            return;
        }
        if (fresh.FirstOrDefault(a => a.Id == appointment.Id) is not { } latest ||
            !next.Visible(latest.SourceId) || next.Queue.Item(id) is not { Value.Deleted: false } row ||
            row.Value.Data.SourceId != latest.SourceId || row.Value.Link?.Missing == true) return;
        var edit = next.Edit(latest.Id);
        var offset = Scroll.VerticalOffset;
        session = next;
        appointment = latest;
        events = fresh;
        original = edit;
        remote = row.Value.Link?.Base;
        canEdit = next.CanEdit(edit) && !next.Queue.Drafts.Any(d => d.ItemId == id);
        awaiting = false;
        ShowForm(false);
        Scroll.ScrollToVerticalOffset(offset);
    }

    private void ShowForm(bool edit)
    {
        loading = true;
        editing = edit;
        if (!editing) series = false;
        baseline = series ? remote!.SeriesMaster! : original.Data;
        var when = baseline.When!;
        var from = when.AllDay ? when.Start.Date : when.Start.LocalDateTime;
        var end = when.AllDay ? when.End.Date.AddDays(-1) : when.End.LocalDateTime;
        Subject.Text = baseline.Title;
        Notes.Text = baseline.Notes ?? "";
        Location.Text = baseline.Location ?? "";
        Url.Text = baseline.Options?.Url ?? "";
        attachments = baseline.Options?.Attachments;
        RenderFiles();
        AllDay.IsChecked = when.AllDay;
        StartDay.SelectedDate = from.Date;
        EndDay.SelectedDate = end.Date;
        lastStart = from.AddSeconds(-from.Second).AddTicks(-(from.Ticks % TimeSpan.TicksPerSecond));
        StartClock.Text = when.AllDay ? "09:00" : from.ToString("HH:mm", CultureInfo.InvariantCulture);
        EndClock.Text = when.AllDay ? "10:00" : end.ToString("HH:mm", CultureInfo.InvariantCulture);
        StartClock.Visibility = EndClock.Visibility = Visible(!when.AllDay);
        repeat.Zone = EditZone();
        repeat.Set(baseline.Options?.Repeat);
        Repeat.IsEnabled = remote?.Recurring != true || series;
        ThisOne.Background = series ? Brushes.Transparent : (Brush)FindResource("RemGroup");
        Entire.Background = series ? (Brush)FindResource("RemGroup") : Brushes.Transparent;
        Scope.Visibility = ScopeHint.Visibility = Visible(remote?.SeriesMaster != null);
        ScopeHint.Text = series ? "从首次发生日开始修改。保留已单独改期和取消的日期。" :
            "这里只改选中的一次。要调整重复条件，请选择「整个系列」。";
        if (LocalSeries)
        {
            ScopeHint.Visibility = Visibility.Visible;
            ScopeHint.Text = "离线演示按整个系列编辑，开始日期为首次发生日。";
        }
        var choices = session == null || !canEdit ? [baseline.SourceId] :
            New ? session.WritableCalendars : session.Destinations(original with { WholeSeries = series });
        var sources = choices.Distinct().Select(id => new SourceChoice(id, session?.Name(id) ?? appointment!.SourceName,
            Palette.Color(session?.CalendarColors?.GetValueOrDefault(id) ??
                (id == appointment?.SourceId ? appointment.Accent : null) ?? (id == DemoWorkspace.Life ? "#FE3B57" : "#37AADC")))).ToList();
        if (!sources.Any(x => x.Id == baseline.SourceId))
            sources.Insert(0, New ? new("", "请选择日历", Palette.Color("#BBBBBF")) :
                new(baseline.SourceId, appointment!.SourceName, Palette.Color(appointment.Accent ?? "#37AADC")));
        Sources.ItemsSource = sources;
        Sources.SelectedItem = sources.FirstOrDefault(s => s.Id == baseline.SourceId) ?? sources[0];
        Sources.IsEnabled = canEdit && sources.Count > 1;
        ColorAndMove();
        var offsets = baseline.Alarms();
        for (int i = 0; i < alarms.Length; i++)
            SetTime(alarms[i], i < offsets.Length ? offsets[i] : null, i);
        SetTime(Travel, baseline.Options?.TravelMinutes, 3);
        ShowAlarms();
        if (!editing) DisplayDetails();
        ToggleEditing();
        loading = false;
        initial = FormState();
        Change();
        Scroll.ScrollToTop();
    }

    private void ToggleEditing()
    {
        Title = New ? "新建日程" : editing ? "编辑日程" : "日程详情";
        Detail.Visibility = Visible(!editing);
        Form.Visibility = MoreForm.Visibility = Visible(editing);
        MoreDetail.Visibility = Visible(!editing && (!string.IsNullOrEmpty(original.Data.Notes) || original.Data.Options?.Url != null || original.Data.Files.Count > 0));
        Segments.Visibility = Visible(New);
        CompactTitle.Visibility = Visible(!New);
        Delete.Visibility = Visible(!New && !editing && (isSubscription || canEdit &&
            (session!.Local || session.Deletable.Contains(baseline.SourceId))));
        Delete.Content = isSubscription ? "取消订阅此日历" : remote?.Recurring == true ? "仅删除此次日程" : LocalSeries ? "删除整个系列" : "删除日程";
        bool reviewable = !canEdit && session?.CanReviewCalendar(original.ItemId) == true;
        bool restored = reviewable && session!.RestoredCreation(original.ItemId) != null;
        ReviewChanges.Visibility = Visible(reviewable);
        ReviewChanges.Content = restored ? "继续编辑草稿" : "核对修改…";
        SourceNotice.Visibility = Visible(!awaiting && (!canEdit || New && baseline.SourceId == "" || LocalSeries && !editing));
        SourceNotice.Text = LocalSeries && !editing ? "离线演示中的修改应用于整个系列。" : canEdit ? "请选择要保存到的日历。" :
            awaiting ? "" :
            isSubscription ? "这是只读订阅。取消订阅只影响本机。" :
            session == null ? "只读预览。请在设置中启用日历的本机加密保存后重新读取。" :
            restored ? "新建未成功，内容已保存在本机草稿中。" :
            reviewable ? PendingNotice(DispatchState.Conflict) :
            session.Queue.Drafts.Any(d => d.ItemId == original.ItemId) ? "已有本机草稿。请在「连接 iCloud 日历 → 编辑普通日程」中继续。" :
            session.Pending(original.ItemId) != null ? "这条日程的云端版本已变化。请核对原日历中的内容。" :
            !session.WritableCalendars.Contains(baseline.SourceId) ? "当前账户对这本日历只有读取权限。" :
            remote?.Recurring == true ? "无法核对系列规则或个别例外。请在原日历中修改。" :
            "包含邀请、特殊提醒或无法核对的内容。请在原日历中修改。";
        UpdateHeader();
    }

    internal static string PendingNotice(DispatchState state) => state == DispatchState.Conflict
        ? "这条日程有版本冲突。请选择要保留的修改。" : "";

    private void ColorAndMove()
    {
        if (Sources.SelectedItem is not SourceChoice selected) return;
        DetailAccent.Background = FormAccent.Background = selected.Color;
        bool moving = !New && selected.Id != baseline.SourceId;
        MoveHint.Visibility = Visible(moving);
        MoveHint.Text = moving && series ? "移动整个系列，包括单独改期和取消的日期。请将其他修改另行保存。" :
            moving && session!.CrossAccount(baseline.SourceId, selected.Id)
            ? "跨账户移动将复制原日程并核对后再移除原件。其他修改会保留为草稿。"
            : "将移动到所选日历。其他修改会保留为草稿。";
        if (New) SourceNotice.Visibility = Visible(selected.Id.Length == 0);
    }

    private void Change()
    {
        if (loading || closing || Busy) return;
        var pending = Dirty;
        Save.Visibility = Visible(editing || pending);
        Edit.Visibility = Visible(!editing && canEdit && !pending);
        Save.IsEnabled = canEdit && !choosingFiles && !string.IsNullOrWhiteSpace(Subject.Text) &&
            Sources.SelectedItem is SourceChoice { Id.Length: > 0 } && (New || pending);
        Save.Background = Palette.Color(Save.IsEnabled ? "#FF3B30" : "#B9B9BF");
        Save.Foreground = Save.IsEnabled ? Brushes.White : Palette.Color("#49494E");
        Delete.IsEnabled = !pending;
        if (pending && (draftSaved || !string.IsNullOrWhiteSpace(Subject.Text))) draftTimer.Start();
        else if (!pending) ClearDraft();
    }

    private object?[] FormState() => [Subject.Text, Notes.Text, Location.Text, Url.Text, StartDay.SelectedDate,
        EndDay.SelectedDate, StartClock.Text, EndClock.Text, AllDay.IsChecked, repeat.Value,
        (Sources.SelectedItem as SourceChoice)?.Id, Offset(First), Offset(Second), Offset(Third), Offset(Travel), attachments];
}
