using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.ICloud;

// RFC 5545 3.3.6, 3.6.6 and 3.8.6.3. Project only a single display alarm relative to DTSTART.
// Calendar days/weeks are nominal durations, not a fixed number of elapsed minutes.
internal sealed class DisplayAlarm
{
    private static readonly Regex Duration = new(
        @"\A(?<sign>[-+]?)PT(?:(?<h>[0-9]{1,9})H)?(?:(?<m>[0-9]{1,9})M)?(?:(?<s>[0-9]{1,9})S)?\z",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private bool valid = true, display, description, trigger;
    private int? minutes;
    internal int? Minutes => valid && display && description && trigger ? minutes : null;

    internal void Add(string[] fields, string value)
    {
        switch (fields[0].ToUpperInvariant())
        {
            case "ACTION":
                valid &= !display && fields.Length == 1 && value.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase);
                display = true;
                break;
            case "DESCRIPTION":
                valid &= !description;
                description = true;
                break;
            case "TRIGGER":
                valid &= !trigger;
                trigger = true;
                minutes = RelativeMinutes(fields, value);
                break;
            // Opaque identifiers do not change when the alarm fires. Do not retain their values here.
            case "UID" or "X-WR-ALARMUID":
                break;
            default:
                valid = false;
                break;
        }
    }

    private static int? RelativeMinutes(string[] fields, string value)
    {
        if (fields.Length > 3 || value.Length > 33) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string parameter in fields.Skip(1))
        {
            if (parameter.ToUpperInvariant() is not ("RELATED=START" or "VALUE=DURATION") ||
                !seen.Add(parameter)) return null;
        }
        var match = Duration.Match(value);
        if (!match.Success) return null;
        var groups = match.Groups;
        // Without the M component only hours alone or seconds alone are valid.
        if (!groups["m"].Success && groups["h"].Success == groups["s"].Success) return null;
        long Part(string key) => groups[key].Success ? long.Parse(groups[key].Value, CultureInfo.InvariantCulture) : 0;
        long seconds = Part("h") * 3600 + Part("m") * 60 + Part("s");
        if (seconds % 60 != 0 || seconds / 60 > 40320 || seconds != 0 && groups["sign"].Value != "-")
            return null;
        return (int)(seconds / 60);
    }
}
