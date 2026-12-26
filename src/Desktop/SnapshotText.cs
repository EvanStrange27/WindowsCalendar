namespace WindowsCalendar.Desktop;

internal static class SnapshotText
{
    internal static string Changes(SnapshotStatus? status) =>
        (status is { Uncertain: > 0 } ? $" · 待核对 {status.Uncertain}" : "") +
        (status is { Pending: > 0 } ? $" · 待处理 {status.Pending}" : "");
}
