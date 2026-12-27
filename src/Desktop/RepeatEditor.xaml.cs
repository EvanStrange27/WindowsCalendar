using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal partial class RepeatEditor : Window
{
    private readonly bool reminder;
    private readonly bool allDay;
    private readonly DateTime start;
    private readonly TimeZoneInfo zone;
    private readonly Dictionary<string, string> prior;
    private readonly Dictionary<string, string> originalDays = [];
    private bool mixed;
    internal string? Result { get; private set; }

    internal RepeatEditor(string? value, DateTime start, bool allDay, bool reminder, TimeZoneInfo? zone = null)
    {
        this.zone = zone ?? TimeZoneInfo.Local;
        this.start = start;
        this.allDay = allDay;
        this.reminder = reminder;
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 44);
        prior = RepeatPicker.Fields(value);
        Frequency.ItemsSource = reminder ? new[] { "每天", "每周", "每月", "每年", "每小时" } : ["每天", "每周", "每月", "每年"];
        Frequency.SelectedIndex = Math.Clamp(Array.IndexOf(RepeatPicker.Frequencies, prior.GetValueOrDefault("FREQ", "WEEKLY")), 0, Frequency.Items.Count - 1);
        Interval.Text = prior.GetValueOrDefault("INTERVAL", "1");
        Ordinal.ItemsSource = new[] { "每个", "第一个", "第二个", "第三个", "第四个", "第五个", "最后一个" };
        foreach (var d in prior.GetValueOrDefault("BYDAY", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (d.Length >= 2 && !originalDays.TryAdd(d[^2..], d[..^2])) mixed = true;
        var ordinals = originalDays.Values.Distinct().ToArray();
        if (ordinals.Length > 1) mixed = true;
        var first = ordinals.FirstOrDefault();
        if (first is not (null or "" or "-1" or "1" or "2" or "3" or "4" or "5")) mixed = true;
        Ordinal.SelectedIndex = first == "-1" ? 6 : !mixed && int.TryParse(first, out var n) ? n : 0;
        for (int i = 0; i < 7; i++)
        {
            string name = RepeatPicker.Week[i];
            var toggle = new ToggleButton { Content = "一二三四五六日"[i].ToString(), Tag = name, IsChecked = originalDays.ContainsKey(name) };
            AutomationProperties.SetName(toggle, "星期" + toggle.Content);
            toggle.Click += (_, _) => mixed = false;
            Days.Children.Add(toggle);
        }
        Ordinal.SelectionChanged += (_, _) => mixed = false;
        Months.Text = prior.GetValueOrDefault("BYMONTH", "");
        MonthDays.Text = prior.GetValueOrDefault("BYMONTHDAY", "");
        Weeks.Text = prior.GetValueOrDefault("BYWEEKNO", "");
        YearDays.Text = prior.GetValueOrDefault("BYYEARDAY", "");
        Positions.Text = prior.GetValueOrDefault("BYSETPOS", "");
        Hours.Text = prior.GetValueOrDefault("BYHOUR", "");
        Minutes.Text = prior.GetValueOrDefault("BYMINUTE", "");
        Seconds.Text = prior.GetValueOrDefault("BYSECOND", "");
        Times.Visibility = allDay || reminder ? Visibility.Collapsed : Visibility.Visible;
        More.IsExpanded = Weeks.Text.Length + YearDays.Text.Length + Positions.Text.Length +
            Hours.Text.Length + Minutes.Text.Length + Seconds.Text.Length != 0;
        Stop.ItemsSource = reminder ? new[] { "永不", "指定次数" } : ["永不", "指定次数", "指定日期"];
        Stop.SelectedIndex = prior.ContainsKey("COUNT") ? 1 : prior.ContainsKey("UNTIL") && !reminder ? 2 : 0;
        Count.Text = prior.GetValueOrDefault("COUNT", "10");
        Until.SelectedDate = RepeatPicker.EndDate(prior.GetValueOrDefault("UNTIL", ""), this.zone) ?? (start.Year == 9999 ? start.Date : start.Date.AddMonths(1));
        Help.Text = (reminder ? "次数包含首次提醒。" : $"起始日为 {start:yyyy年M月d日}，应与所选日期匹配。") +
            (mixed ? "保留原有多组星期条件。重新选星期会替换这些条件。" : "");
        Stop.SelectionChanged += (_, _) => VisibilityForFrequency();
        Frequency.SelectionChanged += (_, _) => { mixed = false; VisibilityForFrequency(); };
        Apply.Click += (_, _) =>
        {
            try { Result = Build(); DialogResult = true; }
            catch (FormatException e) { Message.Text = e.Message; }
        };
        VisibilityForFrequency();
    }

    private void VisibilityForFrequency()
    {
        int i = Math.Max(0, Frequency.SelectedIndex);
        Unit.Text = RepeatPicker.Units[i];
        MonthDateRow.Visibility = i == 1 ? Visibility.Collapsed : Visibility.Visible;
        WeekRow.Visibility = YearDayRow.Visibility = i == 3 ? Visibility.Visible : Visibility.Collapsed;
        OrdinalRow.Visibility = i is 2 or 3 ? Visibility.Visible : Visibility.Collapsed;
        Count.Visibility = Stop.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        Until.Visibility = Stop.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal string Build()
    {
        static int Positive(string text) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number is >= 1 and <= 999999999 ? number : throw new FormatException("间隔和次数应为正整数。");
        var i = Frequency.SelectedIndex;
        var rule = new List<string> { "FREQ=" + RepeatPicker.Frequencies[i] };
        int step = Positive(Interval.Text);
        if (step > 1) rule.Add("INTERVAL=" + step);
        void Selector(TextBox field, string key, int limit, bool signed = true, bool zero = false)
        {
            if (string.IsNullOrWhiteSpace(field.Text)) return;
            var values = field.Text.Replace('，', ',').Split(',').Select(v =>
            {
                if (!int.TryParse(v.Trim(), out int n) || !zero && n == 0 || n < (signed ? -limit : zero ? 0 : 1) || n > limit)
                    throw new FormatException($"请检查{AutomationProperties.GetName(field)}，范围是 {(zero ? 0 : 1)} 到 {limit}。");
                return n.ToString(CultureInfo.InvariantCulture);
            });
            rule.Add(key + "=" + string.Join(',', values.Distinct()));
        }
        {
            var days = Days.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToArray();
            var ordinal = i is 2 or 3 ? Ordinal.SelectedIndex : 0;
            if (ordinal > 0 && days.Length == 0) throw new FormatException("请选择星期几。");
            if (ordinal > 0 && i == 3 && Weeks.Text.Trim().Length > 0) throw new FormatException("指定周次时请将星期改为「每个」。");
            if (mixed) rule.Add("BYDAY=" + prior["BYDAY"]);
            else if (days.Length > 0)
            {
                if (reminder && ordinal == 6 && (days.Length > 1 || Positions.Text.Trim().Length > 0))
                    throw new FormatException("最后一个星期仅限选一天。也可将星期设为「每个」，在更多条件里选最后一项。");
                var prefix = ordinal == 0 || reminder && ordinal == 6 ? "" : ordinal == 6 ? "-1" : ordinal.ToString();
                rule.Add("BYDAY=" + string.Join(',', days.Select(d => prefix + d)));
            }
            if (i != 1) Selector(MonthDays, "BYMONTHDAY", 31);
            Selector(Months, "BYMONTH", 12, false);
            if (!allDay && !reminder)
            {
                Selector(Hours, "BYHOUR", 23, false, true);
                Selector(Minutes, "BYMINUTE", 59, false, true);
                Selector(Seconds, "BYSECOND", 59, false, true);
            }
            if (i == 3)
            {
                Selector(Weeks, "BYWEEKNO", 53);
                Selector(YearDays, "BYYEARDAY", 366);
            }
            if (reminder && ordinal == 6) rule.Add("BYSETPOS=-1");
            else Selector(Positions, "BYSETPOS", 366);
            if (rule.Any(s => s.StartsWith("BYSETPOS=")) && rule.Count(s => s.StartsWith("BY")) == 1)
                throw new FormatException("请先指定重复日期，再选择其中的位置。");
        }
        if (Stop.SelectedIndex == 1) rule.Add("COUNT=" + Positive(Count.Text));
        if (Stop.SelectedIndex == 2)
        {
            if (Until.SelectedDate is not { } day || day.Date < start.Date || day.Year >= 9999)
                throw new FormatException("结束日期不能早于开始日期。");
            if (prior.TryGetValue("UNTIL", out string? end) && (end.Length == 8) == allDay && RepeatPicker.EndDate(end, zone) == day.Date)
                rule.Add("UNTIL=" + end);
            else
            {
                var last = DateTime.SpecifyKind(day.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Unspecified);
                if (!allDay && (zone.IsInvalidTime(last) || zone.IsAmbiguousTime(last)))
                    throw new FormatException("当天的结束时刻无法在原时区确认，请更换结束日期。");
                rule.Add("UNTIL=" + (allDay ? day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) :
                    TimeZoneInfo.ConvertTimeToUtc(last, zone).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)));
            }
        }
        if (!reminder && prior.TryGetValue("WKST", out var week)) rule.Add("WKST=" + week);
        var value = string.Join(';', rule);
        if (value.Length > 2048) throw new FormatException("重复条件过长。");
        if (!reminder && !RecurrenceRule.StartsOn(value, start, allDay, zone))
            throw new FormatException("请选择包含起始日的重复条件，或先调整开始日期。");
        return value;
    }
}
