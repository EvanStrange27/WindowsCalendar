using System.ComponentModel;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

// Keep one live picker per source. Reconnecting uses its normal read path without
// bringing a window to the foreground or granting new permissions.
internal sealed class AccountConnections(SavedConnections saved,
    Func<SavedConnections, ICloudWindow> createCloud, Func<SavedConnections, OutlookWindow> createOutlook,
    Action<SourceKind, string?> hint)
{
    private bool active;
    internal SyncWarnings? Warnings { get; init; }

    internal Task RefreshAllAsync() => !active ? Task.CompletedTask :
        Task.WhenAll(Cloud?.RefreshSelectionAsync(manual: true) ?? Task.CompletedTask,
            Outlook?.RefreshSelectionAsync(manual: true) ?? Task.CompletedTask);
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
            _ = EnsureOutlook().RestoreAsync();
        }
        if (saved.HasICloud) _ = RestoreCloudAsync(EnsureCloud());
    }

    private ICloudWindow EnsureCloud()
    {
        if (Cloud != null) return Cloud;
        Cloud = createCloud(saved);
        Cloud.Warnings = Warnings;
        Cloud.Closing += HidePicker;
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
        Outlook.Warnings = Warnings;
        Outlook.Closing += HidePicker;
        Outlook.RestoreHint += text => hint(SourceKind.Outlook, text);
        Outlook.Closed += (_, _) =>
        {
            Outlook = null;
            hint(SourceKind.Outlook, null);
        };
        return Outlook;
    }

    // The connection belongs to the desktop session. Only deactivation tears
    // down the reader, timer and verified grants held by a managed picker.
    private void HidePicker(object? sender, CancelEventArgs e)
    {
        if (!active || sender is not Window picker) return;
        e.Cancel = true;
        picker.Hide();
    }

    private void OwnerClosing(object? sender, CancelEventArgs e)
    {
        if (e.Cancel || sender is not Window owner) return;
        owner.Closing -= OwnerClosing;
        // WPF destroys owned windows without raising their Closing event.
        // Detach even a previously hidden picker before settings goes away.
        foreach (var picker in new Window?[] { Cloud, Outlook })
        {
            if (picker == null || picker.Owner != owner) continue;
            picker.Owner = null;
            if (picker.IsVisible) picker.Close();
        }
    }

    internal void Show(SourceKind kind, Window? owner)
    {
        if (!active) return;
        Window picker = kind == SourceKind.Outlook ? EnsureOutlook() : EnsureCloud();
        hint(kind, null);
        if (!picker.IsVisible)
        {
            picker.Owner = owner;
            if (owner != null)
            {
                owner.Closing -= OwnerClosing;
                owner.Closing += OwnerClosing;
            }
        }
        picker.Show();
        picker.WindowState = WindowState.Normal;
        if (picker.ShowActivated) picker.Activate();
    }

    private async Task RestoreCloudAsync(ICloudWindow picker)
    {
        await picker.RestoreAsync();
        if (Cloud == picker && !picker.IsVisible)
            hint(SourceKind.ICloud, "点此检查连接或选择日历");
    }
}
