namespace WindowsCalendar.ICloud;

internal static partial class EventDocument
{
    internal static CalendarSnapshot ReadSubscription(CloudCalendar calendar, string text, DateTimeOffset from,
        DateTimeOffset until, CancellationToken ct, AppleHolidayCalendar? holidays)
    {
        var alarms = new Dictionary<List<Line>, List<DisplayAlarm>>();
        // Bound allocations before splitting untrusted text into lines and fields.
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
            text.Count(c => c is '\r' or '\n') > 200_000 || Components(text, subscription: true, alarms) is not { } components)
            throw new CalDavException("订阅内容不是完整的 ICS 日历，或条目过多。");

        var groups = new Dictionary<string, List<List<Line>>>(StringComparer.Ordinal);
        var counts = Enum.GetValues<SkipReason>().ToDictionary(reason => reason, _ => 0);
        var details = new List<CalendarSkipDetail>();
        var events = new List<CloudEvent>();
        void Skip(List<Line> fields, SkipReason reason, string explanation)
        {
            counts[reason]++;
            if (details.Count < 64) details.Add(new(calendar.Name, SkipTitle(fields), reason, explanation));
        }

        foreach (var fields in components)
        {
            ct.ThrowIfCancellationRequested();
            var uid = One(fields, "UID");
            if (string.IsNullOrWhiteSpace(uid) || uid.Length > 512)
            {
                Skip(fields, SkipReason.Structure, "日程标识缺失、重复或过长。");
                continue;
            }
            if (!groups.TryGetValue(uid, out var group)) groups.Add(uid, group = []);
            group.Add(fields);
        }

        int seriesLeft = 512;
        foreach (var group in groups.Values)
        {
            ct.ThrowIfCancellationRequested();
            var master = group.FirstOrDefault(e => e.All(l => l.Name != "RECURRENCE-ID")) ?? group[0];
            if (group.Count > 512 || group.SelectMany(e => e).Sum(l => l.Raw.Length) > 128 * 1024 ||
                group.Any(e => e.Count(l => l.Name == "SUMMARY") > 1 || e.Count(l => l.Name == "STATUS") > 1))
            {
                Skip(master, SkipReason.Structure, "日程过大或关键字段重复。");
                continue;
            }
            CloudEvent Detail(CloudEvent item, List<Line> fields)
            {
                string? Text(string name, int maximum)
                {
                    var value = Decode(One(fields, name));
                    return value?.Length <= maximum ? value : null;
                }
                string? url = One(fields, "URL");
                if (url?.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) url = null;
                var offsets = alarms.GetValueOrDefault(fields)?.Take(3).Select(a => a.Minutes).ToArray() ?? [];
                string? rule = One(master, "RRULE");
                return item with
                {
                    Notes = Text("DESCRIPTION", 16384), Location = Text("LOCATION", 1024),
                    Options = new Core.CalendarOptions(url, Repeat: rule?.Length <= 256 ? rule : null,
                        First: offsets.ElementAtOrDefault(0), Second: offsets.ElementAtOrDefault(1),
                        Third: offsets.ElementAtOrDefault(2), Attachments: ReadFiles(fields, out _)).Compact()
                };
            }
            try
            {
                if (group.SelectMany(e => e).Any(l => IsRule(l) || l.Name == "RECURRENCE-ID"))
                {
                    if (--seriesLeft < 0) throw new CalDavException("订阅中的重复系列超过 512 组。");
                    if (LocalInstances(calendar, group, from, until, out var issue, holidays) is not { } occurrences)
                    {
                        Skip(master, SkipReason.Recurrence, issue ?? "无法核对重复系列。");
                        continue;
                    }
                    var exceptions = group.Where(e => e != master && DateField(e, "RECURRENCE-ID") != null)
                        .ToDictionary(e => DateField(e, "RECURRENCE-ID")!.Key);
                    events.AddRange(occurrences.Select(o => Detail(o.Item, exceptions.GetValueOrDefault(o.Key, master))));
                }
                // Some Apple holiday feeds repeat an identical VEVENT. Never guess between conflicting versions.
                else if (group.Count != 1 && (holidays == null || group.Skip(1).Any(e => !master.SequenceEqual(e))))
                    Skip(master, SkipReason.Structure, "存在重复的日程标识。");
                else if (Cancelled(master)) Skip(master, SkipReason.Cancelled, "日程已取消。");
                else if (ReadInstance(calendar, master) is not { } item)
                    Skip(master, SkipReason.Time, "无法核对日程的时间、时区或标题。");
                else if (Core.EventSpan.Intersects(item.Start, item.End, from, until))
                    events.Add(Detail(TagHoliday(item, holidays, master), master) with
                        { Recurring = false, UnresolvedReminder = false, SeriesId = null });
            }
            catch (ArgumentOutOfRangeException)
            {
                Skip(master, SkipReason.Time, "日程时间超出可计算范围。");
            }
            if (events.Count > 8192) throw new CalDavException("订阅读取范围内的日程超过 8192 条。");
        }
        ct.ThrowIfCancellationRequested();
        return new CalendarSnapshot(events.OrderBy(e => e.Start).ToArray(), counts) { SkipDetails = details.AsReadOnly() };
    }

    private static CloudEvent TagHoliday(CloudEvent item, AppleHolidayCalendar? holidays, List<Line> fields) =>
        holidays == null ? item : item with
        {
            Holiday = holidays.Classify(item, One(fields, "X-APPLE-SPECIAL-DAY"))
        };
}
