using System.Globalization;
using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

internal static partial class EventDocument
{
    // A local exception needs both the master's rule and the original slot. Never build
    // it from a server-expanded SUMMARY, or from a date the user has already changed.
    internal sealed class OccurrenceSet
    {
        private sealed record Part(int Begin, int End, List<Line> Fields, RemoteItem Simple);
        private readonly Line[] lines;
        private readonly Dictionary<string, Part> overrides = [];
        private readonly HashSet<string> skipped = [];
        private readonly HashSet<string> extras = [];
        internal ItemData Master { get; }
        internal VerifiedSeries Proof => new(path, uid, version, Master);
        private bool HasExceptions => skipped.Count + overrides.Count + extras.Count != 0;
        private readonly Part master;
        private readonly SeriesDate first;
        private readonly Length length;
        private readonly string rule;
        private readonly string path;
        private readonly string version;
        private readonly string uid;
        private readonly string? contentTag;

        internal static OccurrenceSet? TryRead(CloudCalendar calendar, string source, string path,
            string version, string uid, string text)
        {
            if (!calendar.CanWrite || !Strong(version) || text.Length > 128 * 1024 ||
                System.Text.Encoding.UTF8.GetByteCount(text) > 128 * 1024 || SeriesUid(text) != uid) return null;
            try { return new(calendar, source, path, version, uid, text); }
            catch (Exception ex) when (ex is ChangeRejected or InvalidOperationException or ArgumentException or OverflowException)
            { return null; }
        }

        private static ChangeRejected Invalid() => new("UNSUPPORTED");
        private static bool Marker(Line line, string name) =>
            line.Name == name && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase);

        private OccurrenceSet(CloudCalendar calendar, string source, string path, string version, string uid, string text)
        {
            this.path = path;
            this.version = version;
            this.uid = uid;
            lines = Lines(text).ToArray();
            var parts = Components(text) ?? throw Invalid();
            if (parts.Count > 128 || lines.Any(l => l.Name == "METHOD" || l.Name.Contains("ATTENDEE") ||
                l.Name.Contains("ORGANIZER") || l.Name.Contains("SCHEDULE-") || l.Name.Contains("INVIT") ||
                l.Name is "REQUEST-STATUS" or "PARTICIPANT" or "CONFERENCE")) throw Invalid();
            int n = 0;
            Part? root = null;
            foreach (var fields in parts)
            {
                int start = Array.FindIndex(lines, n, l => Marker(l, "BEGIN"));
                int end = Array.FindIndex(lines, start + 1, l => Marker(l, "END"));
                if (start < 0 || end <= start || fields.Any(f => f.Name == "EXRULE") ||
                    fields.Count(f => f.Name == "STATUS") > 1) throw Invalid();
                n = end + 1;
                if (Cancelled(fields))
                {
                    if (fields.Any(IsRule) || DateField(fields, "RECURRENCE-ID") is not { } cancelled ||
                        !skipped.Add(cancelled.Key)) throw Invalid();
                    continue;
                }
                var bare = lines[start..n].Where(l => !IsRule(l) && l.Name != "RECURRENCE-ID");
                string single = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Join("\r\n", bare.Select(l => l.Raw)) +
                    "\r\nEND:VCALENDAR\r\n";
                var simple = Read(calendar, source, path, version, single);
                if (!simple.Editable || simple.UniqueId != uid) throw Invalid();
                var part = new Part(start, end, fields, simple);
                if (fields.Any(l => l.Name == "RECURRENCE-ID"))
                {
                    if (fields.Any(IsRule) || DateField(fields, "RECURRENCE-ID") is not { } id ||
                        !overrides.TryAdd(id.Key, part)) throw Invalid();
                }
                else if (root != null) throw Invalid();
                else root = part;
            }
            master = root ?? throw Invalid();
            if (CanDelete(master.Simple) && overrides.Values.All(p => CanDelete(p.Simple)))
                contentTag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))));
            first = DateField(master.Fields, "DTSTART") ?? throw Invalid();
            length = EventLength(master.Fields, first, null) ?? throw Invalid();
            rule = One(master.Fields, "RRULE") ?? throw Invalid();
            if (master.Fields.Count(l => l.Name == "RRULE") != 1 || rule.Length > 2048 ||
                master.Fields.Any(l => l.Name == "RRULE" && l.Head.Contains(';'))) throw Invalid();
            if (!RecurrenceRule.StartsOn(rule, first.Value.DateTime, first.AllDay, first.Zone)) throw Invalid();
            Master = master.Simple.Data with { Options = (master.Simple.Data.Options ?? new()) with { Repeat = rule } };
            Master.Validate();
            if (overrides.Keys.Any(skipped.Contains) || overrides.Keys.Concat(skipped).Any(k => k.Length != first.Key.Length))
                throw Invalid();
            foreach (var field in master.Fields.Where(l => l.Name is "EXDATE" or "RDATE"))
                foreach (var value in field.Value.Split(','))
                {
                    var date = ParseDate(field, value) ?? throw Invalid();
                    if (date.AllDay != first.AllDay) throw Invalid();
                    if (field.Name == "RDATE") extras.Add(date.Key);
                    else if (overrides.ContainsKey(date.Key)) throw Invalid();
                    else skipped.Add(date.Key);
                }
        }

        private SeriesDate? Slot(string key, bool includeSkipped = false)
        {
            if (!includeSkipped && skipped.Contains(key) || !DateTime.TryParseExact(key,
                first.AllDay ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var value)) return null;
            var wall = first.AllDay ? value : TimeZoneInfo.ConvertTimeFromUtc(value, first.Zone);
            if (wall == DateTime.MaxValue || InZone(wall, first.Zone, first.AllDay) is not { } slot || slot.Key != key ||
                !extras.Contains(key) && (RecurrenceRule.Generate(rule, first.Value.DateTime, wall, wall.AddTicks(1),
                    first.AllDay, first.Zone, 1) is not [var match] || match != wall)) return null;
            return slot;
        }

        internal RemoteItem? Get(string key, CloudEvent? expected = null)
        {
            try
            {
                var slot = Slot(key);
                if (slot == null || length.End(slot) is not { } end) return null;
                var data = overrides.TryGetValue(key, out var existing) ? existing.Simple.Data :
                    master.Simple.Data with { When = new(slot.Value, end, master.Simple.Data.When!.Zone, slot.AllDay) };
                var when = data.When!;
                if (expected != null && (when.Start != expected.Start || when.End != expected.End ||
                    when.AllDay != expected.AllDay || data.Title != expected.Title)) return null;
                data = data with { Options = (data.Options ?? new()) with { Repeat = rule } };
                data.Validate();
                return new(path + "#" + key, version, data, false, UniqueId: uid, Recurring: true, OccurrenceKey: key,
                    SeriesMaster: Master, HasExceptions: HasExceptions) { SeriesContentTag = contentTag };
            }
            catch (Exception ex) when (ex is ChangeRejected or ArgumentException or OverflowException) { return null; }
        }

        internal string? FileRid(string? key)
        {
            if (key == null) return HasExceptions ? "M" : null;
            var date = Slot(key) ?? throw Invalid();
            return date.AllDay || first.Zone == TimeZoneInfo.Utc ? date.Key :
                date.Value.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        }

        internal RemoteItem WithFileSource(string? key)
        {
            var original = string.Join("\r\n", lines.Select(l => l.Raw));
            return key == null ? new(path, version, Master, false, original, uid, true) :
                (Get(key) ?? throw Invalid()) with { Original = original };
        }

        internal bool SameOtherFiles(OccurrenceSet previous, string? key)
        {
            if (key == null) return PreservesExceptions(previous);
            if (Master != previous.Master || !skipped.SetEquals(previous.skipped) ||
                !extras.SetEquals(previous.extras) || overrides.Count != previous.overrides.Count) return false;
            return overrides.All(p => previous.overrides.TryGetValue(p.Key, out var old) &&
                (p.Key == key || p.Value.Simple.Data == old.Simple.Data));
        }

        internal bool PreservesExceptions(OccurrenceSet original)
        {
            if (!skipped.SetEquals(original.skipped) || !extras.SetEquals(original.extras) ||
                overrides.Count != original.overrides.Count || overrides.Any(pair =>
                    !original.overrides.TryGetValue(pair.Key, out var old) || pair.Value.Simple.Data != old.Simple.Data))
                return false;
            if (rule == original.rule && first == original.first) return true;
            // Never leave an exception orphaned when a user changes the pattern.
            return first.AllDay == original.first.AllDay && (skipped.Count + overrides.Count <= 256) &&
                skipped.Concat(overrides.Keys).All(key => Slot(key, includeSkipped: true) != null);
        }

        internal string ChangeMaster(ItemData desired, DateTimeOffset now)
        {
            string patched = AddRule(master.Simple, desired, now);
            var entry = Lines(patched).SkipWhile(l => !Marker(l, "BEGIN")).TakeWhile(l => !Marker(l, "END"))
                .Select(l => l.Raw).ToList();
            entry.InsertRange(1, master.Fields.Where(l => l.Name is "RDATE" or "EXDATE").Select(l => l.Raw));
            return string.Join("\r\n", lines[..master.Begin].Select(l => l.Raw).Concat(entry)
                .Concat(lines[master.End..].Select(l => l.Raw))).TrimEnd('\r', '\n') + "\r\n";
        }

        internal string Change(string key, ItemData? desired, DateTimeOffset now)
        {
            var slot = Slot(key) ?? throw Invalid();
            string time = RenderTime(new(slot.Value, slot.Value, master.Simple.Data.When!.Zone, slot.AllDay), true)
                ["DTSTART".Length..];
            var result = lines.Select(l => l.Raw).ToList();
            int insert = master.End + 1;
            if (overrides.TryGetValue(key, out var part))
            {
                result.RemoveRange(part.Begin, part.End - part.Begin + 1);
                insert = part.Begin;
            }
            if (desired == null)
            {
                // Removing an override alone would revive the original occurrence.
                int begin = part != null && part.Begin < master.Begin
                    ? master.Begin - (part.End - part.Begin + 1) : master.Begin;
                int stamp = Array.FindIndex(lines, master.Begin, master.End - master.Begin, l => l.Name == "DTSTAMP");
                if (stamp < 0) throw Invalid();
                result[begin + stamp - master.Begin] = "DTSTAMP:" + SimpleEvent.Utc(now);
                result.Insert(begin + 1, Fold("EXDATE" + time));
            }
            else
            {
                if (desired.Options?.Repeat != rule) throw Invalid();
                var simple = desired with { Options = (desired.Options with { Repeat = null }).Compact() };
                string patched = Patch((part ?? master).Simple, simple, now);
                var entry = Lines(patched).SkipWhile(l => !Marker(l, "BEGIN")).TakeWhile(l => !Marker(l, "END"))
                    .Select(l => l.Raw).ToList();
                entry.Insert(1, Fold("RECURRENCE-ID" + time));
                entry.Add("END:VEVENT");
                result.InsertRange(insert, entry);
            }
            return string.Join("\r\n", result).TrimEnd('\r', '\n') + "\r\n";
        }

        internal bool Excludes(string key) => skipped.Contains(key) && !overrides.ContainsKey(key);
    }

    internal static string StartKey(EventSpan span) => span.AllDay ?
        span.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : SimpleEvent.Utc(span.Start);

    internal static string CreateSeries(string uid, ItemData data, DateTimeOffset now) => AddRule(null, data, now, uid);

    internal static string AddRule(RemoteItem? original, ItemData data, DateTimeOffset now, string? uid = null)
    {
        if (data.Options?.Repeat is not { } rule || data.When is not { } when ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(when.Zone, out var zone) ||
            !RecurrenceRule.StartsOn(rule, when.Start.DateTime, when.AllDay, zone))
            throw new ChangeRejected("INVALID_INPUT");
        var simple = data with { Options = (data.Options with { Repeat = null }).Compact() };
        var plain = original == null ? Create(uid!, simple, now, allowZoned: true) : Patch(original, simple, now);
        return string.Join("\r\n", Lines(plain).Select(l =>
            l.Name == "END" && l.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase)
                ? Fold("RRULE:" + rule) + "\r\n" + l.Raw : l.Raw));
    }
}
