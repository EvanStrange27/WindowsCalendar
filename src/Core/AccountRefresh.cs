namespace WindowsCalendar.Core;

public sealed partial class AccountScope
{
    private Func<AccessSource, CancellationToken, Task>? pull;
    private readonly HashSet<string> active = [];
    private readonly Dictionary<string, long> nextAllowed = [];
    private readonly Dictionary<string, DateTimeOffset> failed = [];
    private CancellationTokenSource? batch;
    public Task PendingRefresh { get; private set; } = Task.CompletedTask;

    // Invoked on the same desktop dispatcher as permission changes. No credentials or transport handles in Core.
    public void EnableRefresh(Func<AccessSource, CancellationToken, Task> readOnly)
    {
        ArgumentNullException.ThrowIfNull(readOnly);
        if (pull != null) throw new InvalidOperationException();
        pull = readOnly;
        PermissionsChanged += CancelRefresh;
    }

    private void CancelRefresh()
    {
        batch?.Cancel();
        foreach (var id in failed.Keys.Where(id => !grants.ContainsKey(id)).ToArray()) failed.Remove(id);
        foreach (var id in nextAllowed.Keys.Where(id => !grants.ContainsKey(id)).ToArray()) nextAllowed.Remove(id);
    }

    private AccessSource WithRefreshState(AccessSource source) => source with
    {
        Refreshing = source.Refreshing || (batch?.IsCancellationRequested == false && active.Contains(source.Id)),
        RefreshFailed = source.RefreshFailed || failed.TryGetValue(source.Id, out var prior) && source.LastRead <= prior
    };

    internal string RequestRefresh(string? id, bool paused)
    {
        if (pull == null || grants.Count == 0) throw new ChangeRejected("FORBIDDEN");
        var targets = grants.Values.Where(s => s.Kind != SourceKind.Notes && (id == null || s.Id == id)).ToArray();
        if (targets.Length == 0) throw new ChangeRejected("NOT_FOUND");
        if (paused) return "paused";
        if (targets.All(s => WithRefreshState(s).Refreshing)) return "inProgress";
        if (batch != null || targets.Any(s => s.Refreshing ||
                nextAllowed.TryGetValue(s.Id, out var after) && Environment.TickCount64 < after))
            throw new ChangeRejected("BUSY");
        batch = new CancellationTokenSource();
        active.UnionWith(targets.Select(s => s.Id));
        PendingRefresh = PullAsync(targets, batch);
        return "requested";
    }

    private async Task PullAsync(AccessSource[] targets, CancellationTokenSource cancellation)
    {
        try
        {
            foreach (var source in targets)
            {
                Reconcile();
                if (cancellation.IsCancellationRequested || !Allows(source.Kind, source.Id)) break;
                nextAllowed[source.Id] = Environment.TickCount64 + 10000;
                try
                {
                    await pull!(source, cancellation.Token);
                    failed.Remove(source.Id);
                }
                catch (Exception)
                {
                    if (cancellation.IsCancellationRequested) break;
                    failed[source.Id] = source.LastRead;
                }
                active.Remove(source.Id);
                Reconcile();
            }
        }
        finally
        {
            active.Clear();
            batch = null;
            cancellation.Dispose();
        }
    }
}
