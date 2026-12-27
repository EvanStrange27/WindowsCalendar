namespace WindowsCalendar.Desktop;

internal static class SnapshotText
{
    internal static string Changes(SnapshotStatus? status) =>
        status is { Uncertain: > 0 } ? $" · 待核对 {status.Uncertain}" : "";
}
