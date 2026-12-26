using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

// Keep one live picker per source. Reconnecting uses its normal read path without
// bringing a window to the foreground or opting in to polling or automation.
internal sealed class AccountConnections(SavedConnections saved,
    Func<SavedConnections, ICloudWindow> createCloud, Func<SavedConnections, OutlookWindow> createOutlook,
    Action<SourceKind, string?> hint)
{
    private bool active;
    internal ICloudWindow? Cloud { get; private set; }
    internal OutlookWindow? Outlook { get; private set; }

    internal void SetActive(bool enabled)
    {
        if (active == enabled) return;
        active = enabled;
        if (!enabled)
        {
            Outlook?.Close();
            Cloud?.Close();
            return;
        }
        if (saved.HasOutlook)
        {
            hint(SourceKind.Outlook, "正在连接经典 Outlook…");
            _ = EnsureOutlook().RestoreAsync();
        }
        if (saved.HasICloud) _ = RestoreCloudAsync(EnsureCloud());
    }

    private ICloudWindow EnsureCloud()
    {
        if (Cloud != null) return Cloud;
        Cloud = createCloud(saved);
        Cloud.Closed += (_, _) =>
        {
            Cloud = null;
            hint(SourceKind.ICloud, null);
        };
        return Cloud;
    }

    private OutlookWindow EnsureOutlook()
    {
        if (Outlook != null) return Outlook;
        Outlook = createOutlook(saved);
        Outlook.RestoreHint += text => hint(SourceKind.Outlook, text);
        Outlook.Closed += (_, _) =>
        {
            Outlook = null;
            hint(SourceKind.Outlook, null);
        };
        return Outlook;
    }

    internal void Show(SourceKind kind, Window? owner)
    {
        if (!active) return;
        Window picker = kind == SourceKind.Outlook ? EnsureOutlook() : EnsureCloud();
        hint(kind, null);
        if (!picker.IsVisible) picker.Owner = owner;
        picker.Show();
        picker.WindowState = WindowState.Normal;
        picker.Activate();
    }

    private async Task RestoreCloudAsync(ICloudWindow picker)
    {
        hint(SourceKind.ICloud, "正在连接 iCloud…");
        await picker.RestoreAsync();
        if (Cloud == picker && !picker.IsVisible)
            hint(SourceKind.ICloud, "点此检查连接或选择日历");
    }
}
