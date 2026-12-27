using System.Globalization;
using System.Windows.Controls;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed class RepeatPicker
{
    internal static readonly string[] Frequencies = ["DAILY", "WEEKLY", "MONTHLY", "YEARLY", "HOURLY"];
    internal static readonly string[] Week = ["MO", "TU", "WE", "TH", "FR", "SA", "SU"];
    internal static readonly string[] Units = ["天", "周", "月", "年", "小时"];
    private static readonly string[] Labels = ["永不", "每天", "每周", "每月", "每年"];
    private readonly ComboBox combo;
    private readonly bool reminder;
    private readonly Func<(DateTime Start, bool AllDay)> date;
    internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
    private bool setting;
    internal string? Value { get; private set; }
    internal event Action? Changed;

    internal RepeatPicker(ComboBox combo, bool reminder, Func<(DateTime, bool)> date)
    {
        this.combo = combo;
        this.reminder = reminder;
        this.date = date;
        combo.SelectionChanged += Select;
        combo.MaxWidth = 226;
        Set(null);
    }

    internal static Dictionary<string, string> Fields(string? rule)
    {
        var result = new Dictionary<string, string>();
        foreach (string part in (rule ?? "").ToUpperInvariant().Split(';'))
            if (part.Split('=') is [var name, var value]) result[name] = value;
        return result;
    }

    internal static string Description(string? rule)
    {
        if (string.IsNullOrEmpty(rule)) return "永不";
        var fields = Fields(rule);
        int index = Array.IndexOf(Frequencies, fields.GetValueOrDefault("FREQ"));
        if (index < 0) return "自定重复";
        var step = fields.GetValueOrDefault("INTERVAL") ?? "1";
        string result = "每" + (step == "1" ? "" : step) + Units[index];
        string List(string key, string unit = "") => string.Join("、", fields[key].Split(',').Select(n => n == "-1" ? "最后一" + unit : n + unit));
        if (fields.ContainsKey("BYMONTH")) result += " " + List("BYMONTH", "月");
        if (fields.ContainsKey("BYMONTHDAY")) result += " " + List("BYMONTHDAY", "日");
        if (fields.ContainsKey("BYWEEKNO")) result += " 第 " + List("BYWEEKNO", "周");
        if (fields.ContainsKey("BYYEARDAY")) result += " 第 " + List("BYYEARDAY", "天");
        if (fields.TryGetValue("BYDAY", out var days))
        {
            var labels = days.Split(',').Select(d =>
            {
                if (d.Length < 2 || Array.IndexOf(Week, d[^2..]) is not (>= 0 and < 7)) return d;
                var prefix = d[..^2] switch { "" => "", "-1" => "最后一个", var n => $"第{n}个" };
                return prefix + "周" + "一二三四五六日"[Array.IndexOf(Week, d[^2..])];
            });
            result += " " + string.Join("、", labels);
        }
        if (fields.ContainsKey("BYHOUR")) result += " " + List("BYHOUR", "时");
        if (fields.ContainsKey("BYMINUTE")) result += " " + List("BYMINUTE", "分");
        if (fields.ContainsKey("BYSECOND")) result += " " + List("BYSECOND", "秒");
        if (fields.TryGetValue("BYSETPOS", out var pos)) result += pos == "-1" ? "中的最后一天" : " 第 " + List("BYSETPOS") + " 项";
        if (fields.TryGetValue("COUNT", out var count)) result += $" · 共 {count} 次";
        if (fields.TryGetValue("UNTIL", out var end) && EndDate(end) is { } date) result += $" · 至 {date:yyyy/M/d}";
        return result;
    }

    internal static DateTime? EndDate(string raw, TimeZoneInfo? zone = null)
    {
        if (DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return day;
        return DateTime.TryParseExact(raw, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant) ? TimeZoneInfo.ConvertTimeFromUtc(instant, zone ?? TimeZoneInfo.Local).Date : null;
    }

    internal void Set(string? rule, bool unknown = false)
    {
        setting = true;
        Value = rule;
        var items = Labels.ToList();
        int simple = rule == null ? 0 : Array.FindIndex(Frequencies, f => "FREQ=" + f == rule) + 1;
        if (unknown || rule != null && (simple == 0 || simple >= Labels.Length))
        {
            simple = items.Count;
            items.Add(unknown ? "自定 · 保留原规则" : Description(rule));
        }
        items.Add("自定…");
        combo.ItemsSource = items;
        combo.SelectedIndex = simple;
        combo.ToolTip = unknown ? "未能核对重复规则，仍可单独编辑标题和备注" : Description(rule);
        setting = false;
    }

    private void Select(object sender, SelectionChangedEventArgs e)
    {
        if (setting || !combo.IsEnabled || combo.SelectedIndex < 0) return;
        int index = combo.SelectedIndex;
        string? before = Value;
        if (index == combo.Items.Count - 1)
        {
            var (start, allDay) = date();
            var dialog = new RepeatEditor(Value, start, allDay, reminder, Zone);
            if (Window.GetWindow(combo) is { IsVisible: true } owner) dialog.Owner = owner;
            if (dialog.ShowDialog() == true) Set(dialog.Result);
            else Set(before);
        }
        else if (index < Labels.Length)
        {
            Value = index == 0 ? null : "FREQ=" + Frequencies[index - 1];
            combo.ToolTip = Description(Value);
        }
        else return;
        if (Value != before) Changed?.Invoke();
        // Refresh the entries after closing the popup, keeping any prior custom
        // rule from becoming a stale item when switching back to a preset.
        if (index < Labels.Length && combo.Items.Count > Labels.Length + 1)
            combo.Dispatcher.BeginInvoke(() => Set(Value));
    }
}
