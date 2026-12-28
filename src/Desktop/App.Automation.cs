using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private AutomationRequests? automation;
    private ConfirmWindow? confirmation;
    private ActivityWindow? activityWindow;
    private DateTimeOffset? nextExpiry;
    private Guid? showing;
    private bool approving;

    private Task UseAccount(AccessSource source, Func<EditorSession, CancellationToken, Task> action)
    {
        if (!AccountActive() || accountEditor != null) throw new ChangeRejected("BUSY");
        if (source.Kind == SourceKind.Outlook && connections?.Outlook is { } outlookWindow)
            return outlookWindow.UseVerified((reader, folder, token) =>
                action(accounts!.OutlookEditor(reader, folder, AccountActive, RefreshAccount, source.Id), token));
        if (source.Kind == SourceKind.ICloud && connections?.Cloud is { } cloudWindow)
            return cloudWindow.UseVerified((client, selection, token) =>
                action(accounts!.CalendarEditor(client, selection, AccountActive, RefreshAccount, source.Id), token));
        throw new ChangeRejected("TARGET_REQUIRED");
    }

    private async Task<byte[]> ReadEventFileAsync(AccessSource source, Appointment entry, EventFile file,
        CancellationToken ct)
    {
        byte[]? data = null;
        try
        {
            await UseAccount(source, async (session, token) =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
                var change = session.Edit(entry.Id);
                if (change.ExpectedRevision != entry.Revision || change.Data.SourceId != source.Id)
                    throw new ChangeRejected("CONFLICT");
                data = await session.GetEventFileAsync(change.ItemId, entry.Revision, file, stop.Token);
            });
        }
        catch (Exception ex) when (ex is not (ChangeRejected or OperationCanceledException))
        { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
        return data ?? throw new ChangeRejected("SOURCE_UNAVAILABLE");
    }

    private void EnsureRequests()
    {
        if (automation != null || accounts == null) return;
        BindRequests(accounts.CreateRequests(UseAccount));
    }

    private void BindRequests(AutomationRequests requests)
    {
        automation = service.Actions = requests;
        requests.ApprovalRequested += () => Dispatcher.BeginInvoke(() => ShowApproval());
        requests.PreauthorizedRequested += () => Dispatcher.BeginInvoke(ProcessPreauthorized);
        requests.UndoWindowChanged += RefreshActivity;
    }

    // Return the request receipt to the caller before starting any provider work.
    private async void ProcessPreauthorized()
    {
        if (exiting || state.Privacy || state.Paused || automation?.HasAutomaticApprovals != true) return;
        try
        {
            var work = automation.DrainPreauthorizedAsync();
            RefreshActivity();
            await work;
            if (exiting) return;
            if (workspace != null) store!.CreateRecoveryPoint();
            SyncApprovals();
        }
        catch (Exception e) when (IsStorageError(e)) { StopAfterStorageError(); }
    }

    private void StopAfterStorageError()
    {
        SetPermission(false);
        MessageBox.Show("本机存储出现问题，申请权限已关闭。请核对原请求，避免重复操作。", "WindowsCalendar");
    }

    private void OpenActivity()
    {
        if (exiting || state.Privacy || state.Paused) return;
        try
        {
            // Do not create an account store just to display an empty history.
            if (accounts != null && File.Exists(Path.Combine(PanelState.DirectoryFor(false), "workspace.sqlite")))
                EnsureRequests();
            if (activityWindow == null)
            {
                activityWindow = new ActivityWindow();
                activityWindow.Review.Click += (_, _) => ShowApproval(true);
                activityWindow.UndoRequested += id =>
                {
                    if (exiting || state.Privacy || state.Paused || automation == null) return;
                    try
                    {
                        if (automation.UndoDeletion(id)) store?.CreateRecoveryPoint();
                        RefreshActivity();
                    }
                    catch (Exception e) when (IsStorageError(e)) { StopAfterStorageError(); }
                };
                activityWindow.Closed += (_, _) => activityWindow = null;
            }
            RefreshActivity();
            activityWindow.Show();
            activityWindow.WindowState = WindowState.Normal;
            activityWindow.Activate();
        }
        catch (Exception e) when (IsStorageError(e))
        {
            activityWindow?.Close();
            MessageBox.Show("无法读取本机操作记录。", "WindowsCalendar");
        }
    }

    private void RefreshActivity()
    {
        if (exiting || state.Privacy || state.Paused) return;
        activityWindow?.Present(automation?.Recent ?? [], automation?.Pending.Count ?? 0);
    }

    private void RefreshAuthorization()
    {
        if (exiting || accounts == null) return;
        if (accounts.Access.HasWrite && automation == null)
        {
            try
            {
                EnsureRequests();
            }
            catch (Exception error) when (IsStorageError(error))
            {
                accounts.Access.Revoke();
                MessageBox.Show("无法读取本机操作记录，已停止共享。", "WindowsCalendar");
            }
        }
        if (showing != null && automation?.Pending.Any(p => p.Change.RequestId == showing) != true)
            confirmation?.Close();
        service.ClearCursors();
        SyncApprovals();
    }

    private void SetPermission(bool enabled, bool autoApprove = false, bool autoApproveDeletes = false)
    {
        if (accounts != null)
        {
            if (!enabled) accounts.Access.Revoke();
        }
        else automation?.SetWriteEnabled(enabled && !state.Privacy && !state.Paused && !exiting, autoApprove, autoApproveDeletes);
        if (automation == null) return;
        if (showing != null && !automation.Pending.Any(p => p.Change.RequestId == showing)) confirmation?.Close();
        service.ClearCursors();
        SyncApprovals();
    }

    private void SyncApprovals()
    {
        var requests = automation?.Pending ?? [];
        RefreshActivity();
        nextExpiry = requests.FirstOrDefault()?.ExpiresAt;
        if (accessWindow != null)
        {
            accessWindow.Approvals.IsEnabled = requests.Count > 0;
            accessWindow.Approvals.Content = requests.Count > 0 ? $"查看待批准的请求（{requests.Count}）" : "暂无待批准的请求";
        }
        if (settings == null || automation == null) return;
        settings.SetAccess(automation.WriteEnabled, automation.AutoApprove, automation.AutoApproveDeletes);
        if (!book.Demo) return;
        settings.Requests.IsEnabled = requests.Count > 0;
        settings.Requests.Content = requests.Count > 0 ? $"查看待批准的请求（{requests.Count}）" : "暂无待批准的请求";
    }

    private void CheckExpiration()
    {
        service.ExpireTransfers();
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
        if (state.Privacy || state.Paused || exiting || approving) return;
        if (automation == null) { if (openSettings) OpenAccess(); return; }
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
                if (openSettings) { if (book.Demo) OpenSettings(); else OpenAccess(); }
                return;
            }
            string provider = book.Demo ? "离线演示" : approval.Cloud != null ? "iCloud" :
                approval.Change.Data.When == null ? "Outlook" : "iCloud";
            var dialog = new ConfirmWindow(provider, approval.SourceName, approval.Change, approval);
            confirmation = dialog;
            showing = approval.Change.RequestId;
            dialog.Closed += async (_, _) =>
            {
                confirmation = null;
                showing = null;
                if (state.Privacy || state.Paused || exiting || !automation.WriteEnabled) return;
                try
                {
                    if (dialog.Choice is { } choice)
                    {
                        approving = true;
                        try
                        {
                            var decision = automation.DecideAsync(approval.Change.RequestId, choice);
                            RefreshActivity();
                            await decision;
                        }
                        finally { approving = false; }
                        if (exiting) return;
                        if (choice && workspace?.Queue.Find(approval.Change.RequestId) != null)
                        {
                            store!.CreateRecoveryPoint();
                            if (approval.Change.Delete && agenda?.IsVisible != true) OpenAgenda(new());
                        }
                        _ = Dispatcher.BeginInvoke(() => ShowApproval());
                    }
                    SyncApprovals();
                }
                catch (Exception e) when (IsStorageError(e)) { StopAfterStorageError(); }
            };
            dialog.Show();
        }
        catch (Exception e) when (IsStorageError(e)) { SetPermission(false); }
    }
}
