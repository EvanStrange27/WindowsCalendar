using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace WindowsCalendar.Desktop;

internal sealed class PipeHost(bool demo, Func<string, CancellationToken, Task<string>> dispatch)
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    private static PipeSecurity Access()
    {
        using var user = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetOwner(user.User!);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return acl;
    }

    // One bounded request per connection. No worker thread has access to the live calendar.
    // Keep interactive launch and status available while a selected note is being read.
    private const int Slots = 4;
    public Task ListenAsync(CancellationToken stop) =>
        Task.WhenAll(Enumerable.Range(0, Slots).Select(_ => ListenSlotAsync(stop)));

    private async Task ListenSlotAsync(CancellationToken stop)
    {
        var access = Access();
        using var process = Process.GetCurrentProcess();
        int session = process.SessionId;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(DesktopPipe.Name(demo), PipeDirection.InOut, Slots,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, access);
                await pipe.WaitForConnectionAsync(stop);
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint id) || id != session) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(2500);
                var request = await DesktopPipe.ReceiveAsync(pipe, timeout.Token);
                if (request.Contains("note_", StringComparison.Ordinal) ||
                    request.Contains("file_download", StringComparison.Ordinal)) timeout.CancelAfter(TimeSpan.FromMinutes(4));
                else timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var reply = await dispatch(request, timeout.Token);
                await DesktopPipe.SendAsync(pipe, reply, timeout.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                // The caller can leave while its request is queued. Do not reuse its connection.
            }
            try { await Task.Delay(25, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
        }
    }
}
