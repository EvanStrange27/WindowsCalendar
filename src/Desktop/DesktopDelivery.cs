using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace WindowsCalendar.Desktop;

// The editor commits locally. The application reacquires the current provider
// selection for every attempt, including after a restart, before touching I/O.
internal sealed class DesktopDelivery(DesktopDelivery.UseProvider use, SemaphoreSlim gate,
    Func<CancellationToken> token, Func<string, CancellationToken, Task<bool>> undo,
    SyncWarnings warnings, Action backup)
{
    internal delegate Task UseProvider(SourceKind kind, Func<EditorSession, CancellationToken, Task> action);
    private readonly Dictionary<Guid, Task<Operation>> running = [];
    internal bool Writing { get; private set; }
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    internal void Resume(EditorSession session)
    {
        foreach (var operation in session.Queue.Outstanding.Where(o => o.Desktop &&
            o.State == DispatchState.Queued && session.Visible(o.Change.Data.SourceId) &&
            (o.Change.MoveTo == null || session.Visible(o.Change.MoveTo))))
            _ = Start(session, operation);
    }

    internal Task<Operation> Start(EditorSession session, Operation operation)
    {
        var id = operation.Change.RequestId;
        if (running.TryGetValue(id, out var existing)) return existing;
        var done = new TaskCompletionSource<Operation>(TaskCreationOptions.RunContinuationsAsynchronously);
        running.Add(id, done.Task);
        _ = RunAsync(session, operation, done, token());
        return done.Task;
    }

    private async Task RunAsync(EditorSession initial, Operation first, TaskCompletionSource<Operation> done, CancellationToken ct)
    {
        var queue = initial.Queue;
        var edit = first.Change;
        var key = "desktop:" + edit.RequestId.ToString("N");
        var kind = edit.Data.When == null ? SourceKind.Outlook : SourceKind.ICloud;
        var label = kind == SourceKind.ICloud ? "日历" : "Outlook 待办";
        try
        {
            if (first.Desktop && edit.Delete && first.Attempts == 0 && first.NotBefore > Now() &&
                !await undo(label, ct))
            {
                queue.CancelDesktopDelete(edit.RequestId);
                initial.Repaint();
                return;
            }
            // Release the dialog and its selection lease before opening a write.
            await Dispatcher.Yield(DispatcherPriority.Background);
            for (int count = 0; count < 3;)
            {
                ct.ThrowIfCancellationRequested();
                var current = queue.Find(edit.RequestId);
                if (current == null || current.State is DispatchState.Confirmed or DispatchState.Cancelled) break;
                if (kind == SourceKind.ICloud && current.State != DispatchState.Queued) break;
                if (current.State == DispatchState.Queued)
                {
                    var delay = current.NotBefore - Now();
                    if (delay > TimeSpan.FromMinutes(2)) return; // resume on a future account refresh
                    if (delay > TimeSpan.Zero) await Delay(delay + TimeSpan.FromMilliseconds(10), ct);
                }
                else if (count != 0) await Delay(TimeSpan.FromSeconds(2 * count), ct);
                bool busy = false;
                Operation? followUp = null;
                await gate.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    await use(kind, async (session, lifetime) =>
                    {
                        if (!ReferenceEquals(queue, session.Queue) || !session.Visible(edit.Data.SourceId) ||
                            edit.MoveTo != null && !session.Visible(edit.MoveTo)) throw new ChangeRejected("TARGET_REQUIRED");
                        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
                        var live = stop.Token;
                        live.ThrowIfCancellationRequested();
                        if (current.State == DispatchState.Queued)
                        {
                            Writing = true;
                            current = current.Desktop ? await session.DispatchAsync(current, live, Now()) :
                                await session.DeliverAsync(current, live);
                            if (current.State == DispatchState.Confirmed && edit.MoveTo != null && !edit.WholeSeries &&
                                queue.Drafts.SingleOrDefault(d => d.ItemId == edit.ItemId) is { } draft &&
                                draft.MoveTo == null && draft.Data.SourceId == edit.MoveTo && draft.Data != draft.Baseline)
                            {
                                // A move first verifies the new physical identity.
                                // Only that rebased draft may write the other fields.
                                live.ThrowIfCancellationRequested();
                                followUp = session.Stage(draft, DateTimeOffset.UtcNow);
                            }
                        }
                        else
                        {
                            // No repeat write after a lost reply, stale condition,
                            // or failed move. Reread only the applied selection.
                            await session.RefreshAsync(live, retainSnapshot: true);
                            current = queue.Find(edit.RequestId)!;
                        }
                        if (!live.IsCancellationRequested) backup();
                    });
                }
                catch (ChangeRejected error) when (error.Code == "BUSY") { busy = true; }
                catch (OperationCanceledException) { return; }
                catch (Exception) { /* The durable operation decides whether another write is safe. */ }
                finally { Writing = false; gate.Release(); }
                if (busy)
                {
                    await Delay(TimeSpan.FromMilliseconds(350), ct);
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (followUp != null) _ = Start(initial, followUp);
                current = queue.Find(edit.RequestId);
                if (current == null || current.State is DispatchState.Confirmed or DispatchState.Cancelled)
                {
                    warnings.Success(key);
                    break;
                }
                // The calendar picker batches uncertain receipts across requests,
                // including requests restored after restart. Never resend them.
                if (kind == SourceKind.ICloud && current.State is DispatchState.NeedsReview or DispatchState.Conflict)
                {
                    warnings.Success(key);
                    break;
                }
                count++;
                if (kind != SourceKind.ICloud) warnings.Failed(key, label);
                if (!first.Desktop && current.State == DispatchState.Queued) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!ct.IsCancellationRequested && kind != SourceKind.ICloud) warnings.Failed(key, label); }
        finally
        {
            running.Remove(edit.RequestId);
            done.TrySetResult(queue.Find(edit.RequestId) ?? first);
        }
    }
}
