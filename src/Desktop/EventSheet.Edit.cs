using System.Globalization;
using System.Windows.Controls;
using System.Windows.Input;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal partial class EventSheet
{
    private TimeZoneInfo EditZone()
    {
        if (New || baseline.When!.AllDay || AllDay.IsChecked == true || session?.Local == true)
            return TimeZoneInfo.Local;
        return TimeZoneInfo.TryFindSystemTimeZoneById(baseline.When.Zone, out var zone) ? zone : TimeZoneInfo.Local;
    }

    private (DateTime, bool) RepeatAnchor()
    {
        if (AllDay.IsChecked == true) return (StartDay.SelectedDate ?? DateTime.Today, true);
        var time = StartDay.SelectedDate ?? DateTime.Today;
        if (Clock(StartClock.Text, out var clock)) time = time.Date + clock.ToTimeSpan();
        var zone = EditZone();
        if (!TimeZoneInfo.Local.IsAmbiguousTime(time) && !TimeZoneInfo.Local.IsInvalidTime(time))
            time = TimeZoneInfo.ConvertTime(time, TimeZoneInfo.Local, zone);
        return (time, false);
    }

    private static bool Clock(string text, out TimeOnly clock) => TimeOnly.TryParseExact(text.Trim().Replace('：', ':'),
        ["HH:mm", "H:mm", "HHmm", "Hmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out clock);

    private void ClockKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || sender is not TextBox field || !Clock(field.Text, out var time)) return;
        e.Handled = true;
        var amount = (Keyboard.Modifiers == ModifierKeys.Shift ? 60 : 5) * (e.Key == Key.Up ? 1 : -1);
        var result = time.AddMinutes(amount, out int days);
        var day = field == StartClock ? StartDay : EndDay;
        loading = true;
        if (days != 0 && day.SelectedDate is { Year: > 1 and < 9999 } date) day.SelectedDate = date.AddDays(days);
        field.Text = result.ToString("HH:mm", CultureInfo.InvariantCulture);
        loading = false;
        if (field == StartClock) StartChanged(); else Change();
        field.SelectAll();
    }

    private void StartChanged()
    {
        if (loading || closing || StartDay.SelectedDate is not { } day || !Clock(StartClock.Text, out var clock)) return;
        bool allDay = AllDay.IsChecked == true;
        var start = allDay ? day.Date : day.Date + clock.ToTimeSpan();
        if (lastStart is { } old && start != old && EndDay.SelectedDate is { } end && Clock(EndClock.Text, out var endClock))
        {
            var span = (allDay ? end.Date : end.Date + endClock.ToTimeSpan()) - old;
            if (span >= TimeSpan.Zero && start.Ticks <= DateTime.MaxValue.Ticks - span.Ticks)
            {
                var moved = start.Add(span);
                EndDay.SelectedDate = moved.Date;
                if (!allDay) EndClock.Text = moved.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
        }
        lastStart = start;
        Change();
    }

    internal void SetAllDay()
    {
        bool full = AllDay.IsChecked == true;
        if (full && EndDay.SelectedDate > StartDay.SelectedDate && Clock(EndClock.Text, out var end) && end == TimeOnly.MinValue)
            EndDay.SelectedDate = EndDay.SelectedDate?.AddDays(-1);
        else if (!full && EndDay.SelectedDate == StartDay.SelectedDate && Clock(StartClock.Text, out var a) &&
            Clock(EndClock.Text, out var b) && b < a && EndDay.SelectedDate is { Year: < 9999 } last)
            EndDay.SelectedDate = last.AddDays(1);
        StartClock.Visibility = EndClock.Visibility = Visible(!full);
        lastStart = full || !Clock(StartClock.Text, out var now) ? StartDay.SelectedDate : StartDay.SelectedDate + now.ToTimeSpan();
        repeat.Zone = EditZone();
        Change();
    }

    private static DateTimeOffset Instant(DateTime? day, string clock, bool allDay, DateTimeOffset? existing = null)
    {
        if (day == null || !Clock(clock, out var time)) throw new FormatException("请选择日期，时间请按 09:30 的格式填写。");
        DateTime local = DateTime.SpecifyKind(day.Value.Date.Add(time.ToTimeSpan()), DateTimeKind.Unspecified);
        if (existing is { } old && (allDay ? old.Date == local : old.LocalDateTime.Date == local.Date &&
            old.LocalDateTime.Hour == local.Hour && old.LocalDateTime.Minute == local.Minute)) return old;
        if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
            throw new FormatException("此时刻处于夏令时切换，无法唯一确定。请选择其他时间。");
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static string? Optional(string input, string? baseline)
    {
        var text = input.ReplaceLineEndings("\n");
        return text == (baseline ?? "").ReplaceLineEndings("\n") ? baseline : string.IsNullOrWhiteSpace(text) ? null : text;
    }

    internal ItemChange Build()
    {
        if (!canEdit || session == null || Sources.SelectedItem is not SourceChoice { Id.Length: > 0 } selected)
            throw new ChangeRejected("TARGET_REQUIRED");
        if (string.IsNullOrWhiteSpace(Subject.Text)) throw new FormatException("请填写标题。");
        var old = baseline.When!;
        var full = AllDay.IsChecked == true;
        var date = Instant(StartDay.SelectedDate, full ? "00:00" : StartClock.Text, full,
            full == old.AllDay && !New ? old.Start : null);
        var end = Instant(full ? EndDay.SelectedDate?.AddDays(1) : EndDay.SelectedDate, full ? "00:00" : EndClock.Text, full,
            full == old.AllDay && !New ? old.End : null);
        if (end < date || full && end == date) throw new FormatException("结束不能早于开始。跨日时请检查结束日期。");
        bool promote = !New && !session.Local && baseline.Options?.Repeat == null && repeat.Value != null;
        if (series && repeat.Value == null)
            throw new FormatException("要结束整个系列，请在「自定」里设置结束重复的日期或次数。");
        if (promote && selected.Id != baseline.SourceId)
            throw new FormatException("请先单独移动原日程，再设为重复日程。");
        var zone = full || session.Local || (New || old.AllDay) && repeat.Value != null ? DemoWorkspace.Zone :
            New || old.AllDay ? "UTC" : old.Zone;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz)) throw new FormatException("原时区不可用。");
        var span = full ? new EventSpan(date, end, zone, true) :
            new EventSpan(TimeZoneInfo.ConvertTime(date, tz), TimeZoneInfo.ConvertTime(end, tz), zone);
        if (repeat.Value is { } rule && (New || promote || series || session.Local) &&
            !RecurrenceRule.StartsOn(rule, span.Start.DateTime, full, tz))
            throw new FormatException("重复规则与开始时间不匹配。请检查起始日、星期和结束条件。");
        var address = Optional(Url.Text.Trim(), baseline.Options?.Url);
        if (address != null && !SafeUrl(address, out _)) throw new FormatException("请输入完整的 http 或 https 网址。");
        var minutes = alarms.Select(Offset).OfType<int>().ToArray();
        if (minutes.Distinct().Count() != minutes.Length && !minutes.SequenceEqual(baseline.Alarms()))
            throw new FormatException("请为每个提醒选不同的时间。");
        var opts = (baseline.Options ?? new()) with { Repeat = repeat.Value, Url = address, TravelMinutes = Offset(Travel), Attachments = attachments };
        var data = (baseline with
        {
            Title = Subject.Text == baseline.Title ? baseline.Title : Subject.Text.Trim(),
            Notes = Optional(Notes.Text, baseline.Notes),
            Location = Optional(Location.Text.Trim(), baseline.Location),
            SourceId = New ? selected.Id : baseline.SourceId, When = span, Options = opts.Compact()
        }).WithAlarms(minutes);
        data.Validate();
        if (!session.Local && !New && selected.Id != baseline.SourceId &&
            session.CrossAccount(baseline.SourceId, selected.Id) && baseline.Files.Any(f => f.Kind == EventFileKind.Managed))
            throw new FormatException("托管附件属于原账户。请先另存附件，再复制到目标账户。");
        if (series && selected.Id != baseline.SourceId && data != baseline)
            throw new FormatException("请单独移动整个系列。修改其他内容后，请先保存并重新打开。");
        return original with { Data = data, Baseline = New ? null : baseline,
            MoveTo = New || selected.Id == baseline.SourceId ? null : selected.Id,
            WholeSeries = series || promote, StrictVersion = series || promote || !New };
    }

    private static string Duration(int? value, bool travel) => value switch
    {
        null => "无", 0 => "日程开始时",
        var n => (n % 1440 == 0 ? $"{n / 1440}天" : n % 60 == 0 ? $"{n / 60}小时" : $"{n}分钟") +
            (travel ? "" : "前")
    };

    private void SetTime(ComboBox field, int? value, int index)
    {
        bool travel = index == 3;
        int[] common = travel ? [5, 10, 15, 20, 30, 45, 60, 90, 120] :
            [0, 5, 10, 15, 30, 45, 60, 120, 360, 720, 1440, 2880, 10080];
        var choices = new List<MinutesChoice> { new(null,
            index == 0 && baseline.UnresolvedReminder && baseline.Alarms().Length == 0 ? "请在原日历核对" : "无") };
        foreach (int n in common.Append(value ?? common[0]).Distinct().Order()) choices.Add(new(n, Duration(n, travel)));
        choices.Add(new(-1, "自定…"));
        field.ItemsSource = choices;
        field.SelectedItem = choices.Single(c => c.Value == value);
        field.IsEnabled = canEdit;
        priorTimes[index] = value;
    }

    private static int? Offset(ComboBox field) => (field.SelectedItem as MinutesChoice)?.Value;

    private void ShowAlarms()
    {
        SecondRow.Visibility = Visible(Offset(First) != null);
        ThirdRow.Visibility = Visible(Offset(Second) != null);
    }

    private void TimeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || !canEdit || sender is not ComboBox field) return;
        int index = Array.IndexOf(alarms, field);
        if (index < 0) index = 3;
        var value = Offset(field);
        loading = true;
        try
        {
            if (value == -1)
            {
                bool travel = index == 3;
                var prompt = new NamePrompt(travel ? "行程时间" : "提前提醒", travel ? "输入行程分钟数（1 到 10080）" :
                    "输入提前分钟数（0 到 40320）", priorTimes[index]?.ToString() ?? "30");
                if (IsVisible) prompt.Owner = this;
                value = priorTimes[index];
                if (prompt.ShowDialog() == true)
                {
                    if (int.TryParse(prompt.Value, out int n) && n >= (travel ? 1 : 0) && n <= (travel ? 10080 : 40320))
                        value = n;
                    else Notice("请输入范围内的分钟数。");
                }
                SetTime(field, value, index);
            }
            priorTimes[index] = value;
            if (index < 3 && value == null)
            {
                var rest = alarms.Select(Offset).OfType<int>().ToArray();
                for (int i = 0; i < 3; i++) SetTime(alarms[i], i < rest.Length ? rest[i] : null, i);
            }
            ShowAlarms();
        }
        finally { loading = false; }
        Change();
    }
}
