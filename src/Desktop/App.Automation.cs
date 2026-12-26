namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private readonly AutomationRequests? automation;
    private ConfirmWindow? confirmation;
    private DateTimeOffset? nextExpiry;

    private void SetPermission(bool enabled)
    {
        if (automation == null) return;
        automation.SetWriteEnabled(enabled && !state.Privacy && !state.Paused && !exiting);
        if (!automation.WriteEnabled) confirmation?.Close();
        service.ClearCursors();
        SyncApprovals();
    }

    private void SyncApprovals()
    {
        if (automation == null) return;
        var requests = automation.Pending;
        nextExpiry = requests.FirstOrDefault()?.ExpiresAt;
        if (settings == null) return;
        settings.SetAccess(automation.WriteEnabled);
        settings.Requests.IsEnabled = requests.Count > 0;
        settings.Requests.Content = requests.Count > 0 ? $"查看待批准的请求（{requests.Count}）" : "暂无待批准的请求";
    }

    private void CheckExpiration()
    {
        if (nextExpiry == null || nextExpiry > DateTimeOffset.UtcNow) return;
        try
        {
            confirmation?.Close();
            SyncApprovals();
        }
        catch (Exception e) when (IsStorageError(e)) { SetPermission(false); }
    }

    private void ShowApproval(bool openSettings = false)
    {
        if (automation == null || state.Privacy || state.Paused || exiting) return;
        try
        {
            SyncApprovals();
            if (confirmation != null)
            {
                if (openSettings) { confirmation.WindowState = WindowState.Normal; confirmation.Activate(); }
                return;
            }
            if (automation.Pending.FirstOrDefault() is not { } approval)
            {
                if (openSettings) OpenSettings();
                return;
            }
            var dialog = new ConfirmWindow("离线演示", approval.SourceName, approval.Change, approval);
            confirmation = dialog;
            dialog.Closed += (_, _) =>
            {
                confirmation = null;
                if (state.Privacy || state.Paused || exiting || !automation.WriteEnabled) return;
                try
                {
                    if (dialog.Choice is { } choice)
                    {
                        automation.Decide(approval.Change.RequestId, choice);
                        if (choice && workspace!.Queue.Find(approval.Change.RequestId) != null)
                        {
                            store!.CreateRecoveryPoint();
                            if (approval.Change.Delete && agenda?.IsVisible != true) OpenAgenda(new());
                        }
                        Dispatcher.BeginInvoke(() => ShowApproval());
                    }
                    SyncApprovals();
                }
                catch (Exception e) when (IsStorageError(e))
                {
                    SetPermission(false);
                    MessageBox.Show("本机存储出现问题，申请权限已关闭。请核对原请求，避免重复操作。", "WindowsCalendar");
                }
            };
            dialog.Show();
        }
        catch (Exception e) when (IsStorageError(e)) { SetPermission(false); }
    }
}
