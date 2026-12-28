using System.Threading;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

// Dispatcher-owned. The list changes immediately. A tray action can still
// undo the most recent deletion without a floating countdown or a modal.
internal sealed class DeleteUndo
{
    private readonly LinkedList<TaskCompletionSource<bool>> pending = [];
    internal TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(10);
    internal object? Latest => pending.Last is { Value.Task.IsCompleted: false } item ? item.Value : null;
    internal bool Available => Latest != null;

    internal void Undo()
    {
        if (pending.Last is not { } last) return;
        pending.RemoveLast();
        last.Value.TrySetResult(false);
    }

    internal async Task<bool> WaitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = pending.AddLast(decision);
        using var timeout = new CancellationTokenSource(Interval);
        using var elapsed = timeout.Token.Register(() => decision.TrySetResult(true));
        using var stop = token.Register(() => decision.TrySetCanceled(token));
        try { return await decision.Task; }
        finally { if (node.List != null) pending.Remove(node); }
    }
}
