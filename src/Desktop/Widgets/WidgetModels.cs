using System.Windows.Media;

namespace WindowsCalendar.Desktop.Widgets;

internal static class WidgetFonts
{
    // Resolve only fonts installed by the user or supplied with Windows.
    public static readonly FontFamily Display = new("SF Pro Display, Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");
    public static readonly FontFamily Text = new("SF Pro Text, PingFang SC, Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
}

public sealed record Source(string Scope, string Name, string Accent);

internal static class ReminderText
{
    internal static string Task(DateTimeOffset? at, bool unresolved, bool compact = false)
    {
        if (unresolved) return compact ? "提醒待核对" : "请在 Outlook 核对提醒时刻";
        if (at == null) return "";
        var local = at.Value.LocalDateTime;
        string day = compact && local.Year == DateTime.Today.Year ? "M/d" : "yyyy/M/d";
        return local.ToString(day + (local.Second == 0 ? " HH:mm" : " HH:mm:ss"),
            System.Globalization.CultureInfo.InvariantCulture) + " 提醒";
    }

    internal static string Describe(int? minutes, bool unresolved) => unresolved ? "提醒请在原日历核对" : minutes switch
    {
        null => "",
        0 => "开始时提醒",
        _ => $"提前 {minutes} 分钟提醒"
    };
}

public sealed record Entry(string Title, DateTime Start, DateTime End, bool AllDay, Source Source,
    string Id = "", string Location = "", string Reminder = "")
{
    public TimeSpan Travel => TimeSpan.Zero;
    public bool Holiday => false;
    public string TimeRange => AllDay ? "全天" : $"{Start:HH:mm} – {End:HH:mm}";
    public bool On(DateTime day) => Start < day.Date.AddDays(1) && End > day.Date;
}
