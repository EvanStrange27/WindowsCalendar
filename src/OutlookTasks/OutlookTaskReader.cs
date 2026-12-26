using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowsCalendar.Core;

namespace WindowsCalendar.OutlookTasks;

/// <summary>Serializes short-lived COM sessions on a dedicated STA with a message pump.</summary>
public sealed class OutlookTaskReader : IDisposable
{
    private readonly TaskCompletionSource<Dispatcher> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Func<object> _connect;

    public OutlookTaskReader(bool allowActivation = false) : this(() => ConnectRunning(allowActivation)) { }

    internal OutlookTaskReader(Func<object> connect)
    {
        _connect = connect;
        var thread = new Thread(() =>
        {
            _ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Outlook task reader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public Task<OutlookSnapshot> DiscoverAsync(CancellationToken cancellationToken = default) =>
        QueryAsync(null, cancellationToken);

    public Task<OutlookSnapshot> ReadAsync(OutlookTaskFolder folder, CancellationToken cancellationToken = default) =>
        QueryAsync(folder ?? throw new ArgumentNullException(nameof(folder)), cancellationToken);

    public Task<OutlookSnapshot> ReadForSyncAsync(OutlookTaskFolder folder, CancellationToken cancellationToken = default) =>
        QueryAsync(folder ?? throw new ArgumentNullException(nameof(folder)), cancellationToken, true);

    public async Task<DeliveryReceipt> SaveAsync(OutlookTaskFolder folder, DeliveryAttempt attempt,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        var dispatcher = await _ready.Task.ConfigureAwait(false);
        // Never run the read-side retry loop for a write. Cancellation cannot retract an ongoing Save.
        try
        {
            return await dispatcher.InvokeAsync(() => OutlookWrite.Run(_connect, folder, attempt, linked.Token),
                DispatcherPriority.Normal, linked.Token).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(Delivery.NotSent); }
        catch (InvalidOperationException) { return new(Delivery.NotSent); }
    }

    private async Task<OutlookSnapshot> QueryAsync(OutlookTaskFolder? selection, CancellationToken cancellationToken,
        bool versions = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        var token = linked.Token;
        var dispatcher = await _ready.Task.ConfigureAwait(false);
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // The delegate returns managed values only. No COM handles survive a request or retry.
                return await dispatcher.InvokeAsync(() => new OutlookScan(selection, token, versions).Run(_connect()),
                    DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
            }
            catch (COMException e) when (IsBusy(e))
            {
                if (attempt == 3)
                    return OutlookSnapshot.Error(OutlookState.Busy, "Outlook 正忙，请关闭对话框后重试。");
                await Task.Delay(150 * attempt, token).ConfigureAwait(false);
            }
            catch (COMException e) when (e.HResult == unchecked((int)0x800401E3))
            {
                return OutlookSnapshot.Error(OutlookState.NotRunning, "请先打开经典 Outlook，等待加载完成后重试。");
            }
            catch (NotRegisteredException)
            {
                return OutlookSnapshot.Error(OutlookState.NotRegistered,
                    "已检测到经典 Outlook，但运行对象尚不可用。可选择「允许激活」后刷新清单。");
            }
            catch (COMException e) when (e.HResult == unchecked((int)0x80040154))
            {
                return OutlookSnapshot.Error(OutlookState.ClassicUnavailable, "未找到经典 Outlook，新版 Outlook 不支持此接口。");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // COM messages can contain account details. Never forward them to the UI or logs.
                return OutlookSnapshot.Error(OutlookState.Unavailable, "无法读取任务，请检查经典 Outlook 的连接和权限。");
            }
        }
    }

    internal static bool IsBusy(COMException e) =>
        e.HResult is unchecked((int)0x80010001) or unchecked((int)0x8001010A);

    private sealed class NotRegisteredException : Exception;

    private static bool RunningInSession()
    {
        using var host = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("OUTLOOK");
        try { return processes.Any(p => p.SessionId == host.SessionId && !p.HasExited); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    internal static object ConnectRunning(bool allowActivation)
    {
        using var registration = Registry.ClassesRoot.OpenSubKey(@"Outlook.Application\CLSID");
        if (registration is null)
            throw new COMException(null, unchecked((int)0x80040154));
        var applicationId = new Guid("0006F03A-0000-0000-C000-000000000046");
        try
        {
            GetActiveObject(ref applicationId, 0, out var app);
            return app;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x800401E3) && RunningInSession())
        {
            // A visible Outlook Explorer does not always publish its application in the ROT.
            // COM activation is a separate, explicit opt-in and may start a new process.
            if (!allowActivation) throw new NotRegisteredException();
            return Activator.CreateInstance(Type.GetTypeFromCLSID(applicationId, true)!)!;
        }
    }

    [DllImport("oleaut32.dll", PreserveSig = false, ExactSpelling = true)]
    private static extern void GetActiveObject(ref Guid clsid, nint reserved, [MarshalAs(UnmanagedType.IUnknown)] out object app);

    public void Dispose()
    {
        if (_stopping.IsCancellationRequested) return;
        _stopping.Cancel();
        // Do not block the UI waiting for a non-interruptible out-of-process COM call.
        _ = _ready.Task.ContinueWith(t => t.Result.BeginInvokeShutdown(DispatcherPriority.Send), TaskScheduler.Default);
    }
}
