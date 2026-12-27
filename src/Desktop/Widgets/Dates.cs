// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Adapted from Yummy-He/WinMacCalendar, Services/Dates.cs at
// bc25401fa23aa8a744419f796ea5c7514e76cdfd. See third-party/WinMacCalendar.

using System.Globalization;

namespace WindowsCalendar.Desktop.Widgets;

public static class Dates
{
    private static readonly ChineseLunisolarCalendar Lunar = new();
    private static readonly string[] Months = ["正", "二", "三", "四", "五", "六", "七", "八", "九", "十", "冬", "腊"];
    private static readonly string[] SolarMonths = ["一月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "十一月", "十二月"];
    private const string Digits = "一二三四五六七八九十";
    public static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    public static string ChineseMonthName(int month) => SolarMonths[Math.Clamp(month, 1, 12) - 1];
    public static (string Month, string Day) Parts(DateTime date)
    {
        if (date < Lunar.MinSupportedDateTime || date > Lunar.MaxSupportedDateTime) return ("", "");
        int month = Lunar.GetMonth(date), day = Lunar.GetDayOfMonth(date);
        int leap = Lunar.GetLeapMonth(Lunar.GetYear(date));
        string name = (month == leap ? "闰" : "") + Months[month - 1 - (leap > 0 && month >= leap ? 1 : 0)] + "月";
        string number = day switch
        {
            10 => "初十",
            20 => "二十",
            30 => "三十",
            _ => (day < 10 ? "初" : day < 20 ? "十" : "廿") + Digits[(day - 1) % 10]
        };
        return (name, number);
    }
    public static string LunarDate(DateTime date) { var (m, d) = Parts(date); return m + d; }
    public static string Weekday(DateTime date) => "周" + "日一二三四五六"[(int)date.DayOfWeek];
    public static DateTime WeekStart(DateTime date, bool mondayFirst) =>
        date.Date.AddDays(-((int)date.DayOfWeek + (mondayFirst ? 6 : 0)) % 7);

    public static DateTime GridStart(DateTime month, bool mondayFirst = false) =>
        WeekStart(new DateTime(month.Year, month.Month, 1), mondayFirst);
}
