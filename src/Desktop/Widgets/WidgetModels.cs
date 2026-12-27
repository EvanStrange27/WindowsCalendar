namespace WindowsCalendar.Desktop.Widgets;

public sealed record Source(string Scope, string Name, string Accent);

internal static class ReminderText
{
    internal static string Priority(TaskPriority? level) => level switch
    {
        TaskPriority.High => "高（重要）", TaskPriority.Normal => "普通", TaskPriority.Low => "低", _ => "未知"
    };

    internal static string Task(DateTimeOffset? at, bool unresolved, bool compact = false)
    {
        if (unresolved) return compact ? "提醒待核对" : "请在 Outlook 核对提醒时刻";
        if (at == null) return "";
        var local = at.Value.LocalDateTime;
        string day = compact && local.Year == DateTime.Today.Year ? "M/d" : "yyyy/M/d";
        return local.ToString(day + (local.Second == 0 ? " HH:mm" : " HH:mm:ss"),
            System.Globalization.CultureInfo.InvariantCulture) + " 提醒";
    }

    internal static string Describe(int? minutes, bool unresolved, bool recurring = false) => recurring
        ? "重复 · 只读 · 提醒请在原日历核对" : unresolved ? "提醒请在原日历核对" : minutes switch
    {
        null => "",
        0 => "开始时提醒",
        _ => $"提前 {minutes} 分钟提醒"
    };
}

public sealed record Entry(string Title, DateTime Start, DateTime End, bool AllDay, Source Source,
    string Id = "", string Location = "", string Reminder = "", string? SeriesId = null)
{
    public TimeSpan Travel => TimeSpan.Zero;
    public HolidayKind Kind { get; init; }
    public string? DayMarkColor { get; init; }
    public bool Holiday => Kind != HolidayKind.None;
    public bool IsPoint => !AllDay && Start == End;
    public string TimeRange => AllDay ? "全天" : IsPoint ? Start.ToString("HH:mm") : $"{Start:HH:mm} – {End:HH:mm}";
    public bool On(DateTime day) => Start < day.Date.AddDays(1) && (IsPoint ? Start >= day.Date : End > day.Date);
}
