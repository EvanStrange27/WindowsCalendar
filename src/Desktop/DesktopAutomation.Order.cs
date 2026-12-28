using System.Text.Json;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

internal sealed partial class DesktopAutomation
{
    internal SavedConnections? OrderStore { get; init; }
    internal Func<IReadOnlyList<Todo>>? TaskSnapshot { get; init; }
    internal Action? OrderChanged { get; init; }

    public IReadOnlyList<string> ManualOrder()
    {
        if (OrderStore == null) throw new ChangeRejected("SOURCE_UNAVAILABLE");
        try { return OrderStore.LoadOrder(); }
        catch (Exception ex) when (App.IsStorageError(ex)) { throw new ChangeRejected("SOURCE_UNAVAILABLE"); }
    }

    private object Order(string name, JsonElement args, AccountScope scope)
    {
        string? source = Text(args, "sourceId");
        string? expected = Text(args, "ifVersion");
        (string[] All, string[] Available, string Version) Read()
        {
            var grant = scope.Granted.Where(g => g.Kind is SourceKind.Reminders or SourceKind.Outlook &&
                (source == null || g.Id == source)).Select(g => g.Id).ToHashSet();
            if (grant.Count == 0) throw new ChangeRejected("FORBIDDEN");
            var tasks = TaskSnapshot!().Where(t => Guid.TryParseExact(t.Id, "N", out _)).ToArray();
            var all = ManualOrder().Concat(tasks.Select(t => t.Id)).Distinct().ToArray();
            var chosen = tasks.Where(t => t.SourceId != null && grant.Contains(t.SourceId)).Select(t => t.Id).ToHashSet();
            var ids = all.Where(chosen.Contains).ToArray();
            var current = Version(new { source, ids });
            if (expected != null && current != expected) throw new ChangeRejected("CONFLICT");
            return (all, ids, current);
        }
        var (_, available, version) = Read();
        if (name == "task_order")
        {
            int offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 0;
            int limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 200;
            if (offset != 0 && expected == null) throw new ChangeRejected("INVALID_INPUT");
            return new
            {
                kind = "taskOrder", version, sort = Key(state.TaskSort), reverse = state.ReverseTaskSort,
                ids = available.Skip(offset).Take(limit), nextOffset = offset + limit < available.Length ? (int?)(offset + limit) : null
            };
        }
        var requested = args.GetProperty("ids").EnumerateArray().Select(v => v.GetString()!).ToArray();
        if (requested.Distinct().Count() != requested.Length) throw new ChangeRejected("INVALID_INPUT");
        if (requested.Except(available).Any()) throw new ChangeRejected("NOT_FOUND");
        void CheckOrder()
        {
            if (snapshot().Busy) throw new ChangeRejected("BUSY");
            _ = Read();
        }
        var selection = requested.ToHashSet();
        var labels = TaskSnapshot!().Where(t => selection.Contains(t.Id)).ToDictionary(t => t.Id, t => t.Title);
        return new AppMutation($"调整 {requested.Length} 条待办的本机顺序",
            "只改变所选位置，选择手动排序时可见。\n" + string.Join("\n", requested.Select((id, i) => $"{i + 1}. {labels[id]}")),
            ["order"], CheckOrder, ct =>
            {
                ct.ThrowIfCancellationRequested();
                var slots = TaskOrdering.Replace(Read().All, requested);
                OrderStore!.SaveOrder(slots);
                if (!ManualOrder().SequenceEqual(slots)) throw new ChangeRejected("NEEDS_REVIEW");
                OrderChanged?.Invoke();
                return Task.FromResult<CloudConfirmation?>(null);
            });
    }
}
