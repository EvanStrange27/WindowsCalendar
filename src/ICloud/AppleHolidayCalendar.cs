using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

// Only the public feeds in this catalog may contribute day marks to the desktop.
public sealed record AppleHolidayCalendar(string Code, string Region, string Color)
{
    public string Url => $"https://calendars.icloud.com/holidays/{Code}.ics";
    public bool Mainland => Code == "cn_zh";

    public static IReadOnlyList<AppleHolidayCalendar> Catalog { get; } = Array.AsReadOnly<AppleHolidayCalendar>(
    [
        new("cn_zh", "中国大陆", "#E43848"),
        new("us_en", "美国", "#007AFF"),
        new("hk_zh", "中国香港", "#AF52DE"),
        new("tw_zh", "中国台湾", "#00898A"),
        new("jp_ja", "日本", "#E05286"),
        new("kr_ko", "韩国", "#5856D6"),
        new("sg_en", "新加坡", "#E87B14"),
        new("gb_en", "英国", "#3766B8"),
        new("ca_en", "加拿大", "#CF3E36"),
        new("au_en", "澳大利亚", "#168750"),
        new("nz_en", "新西兰", "#00898A"),
        new("in_en", "印度", "#E87B14"),
        new("fr_fr", "法国", "#5856D6"),
        new("de_de", "德国", "#B47C08"),
        new("it_it", "意大利", "#168750"),
        new("es_es", "西班牙", "#E05286")
    ]);

    private static readonly HashSet<string> SolarTerms = new(StringComparer.Ordinal)
    {
        "立春", "雨水", "惊蛰", "春分", "清明", "谷雨", "立夏", "小满", "芒种", "夏至", "小暑", "大暑",
        "立秋", "处暑", "白露", "秋分", "寒露", "霜降", "立冬", "小雪", "大雪", "冬至", "小寒", "大寒"
    };

    internal HolidayKind Classify(CloudEvent item, string? specialDay)
    {
        if (!item.AllDay) return HolidayKind.None;
        if (!Mainland) return HolidayKind.Observance;
        return specialDay switch
        {
            "WORK-HOLIDAY" => HolidayKind.DayOff,
            "ALTERNATE-WORKDAY" => HolidayKind.Workday,
            _ when SolarTerms.Contains(item.Title) => HolidayKind.SolarTerm,
            _ => HolidayKind.Observance
        };
    }
}
