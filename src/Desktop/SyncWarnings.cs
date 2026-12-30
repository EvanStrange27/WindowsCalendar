using System.Windows.Threading;

namespace WindowsCalendar.Desktop;

// A transient failure belongs to one operation or source. A successful pull
// must not clear failures of a different write on the same account.
internal sealed class SyncWarnings
{
    private readonly Dictionary<string, int> failures = [];
    private readonly Dictionary<string, string> pending = [];
    private HashSet<Guid> conflicts = [];
    private readonly HashSet<Guid> unseen = [];
    private bool creationRestored;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    internal Action<string>? Show { get; set; }

    internal SyncWarnings() => timer.Tick += (_, _) => Flush();

    internal void CreationRestored()
    {
        creationRestored = true;
        if (Show != null) timer.Start();
    }

    internal void CalendarConflicts(IEnumerable<Guid> requests)
    {
        var current = requests.ToHashSet();
        unseen.IntersectWith(current);
        unseen.UnionWith(current.Except(conflicts));
        conflicts = current;
        if (unseen.Count != 0 && Show != null) timer.Start();
    }

    internal void Failed(string key, string source)
    {
        int count = failures[key] = failures.GetValueOrDefault(key) + 1;
        if (count != 3 || Show == null) return;
        pending[key] = source;
        timer.Start();
    }

    internal void Success(string key)
    {
        failures.Remove(key);
        pending.Remove(key);
    }

    internal void Flush()
    {
        timer.Stop();
        if (creationRestored)
        {
            creationRestored = false;
            Show?.Invoke("日程未能新建，已保留草稿。可在「连接 iCloud 日历 → 编辑普通日程」中继续编辑。");
        }
        if (unseen.Count != 0)
        {
            unseen.Clear();
            Show?.Invoke("日程有版本冲突。打开对应日程，点「核对修改」选择要保留的内容。");
        }
        if (pending.Count == 0) return;
        string labels = string.Join("、", pending.Values.Distinct());
        bool reminders = pending.Keys.Any(k => k.StartsWith("reminder:write:", StringComparison.Ordinal));
        pending.Clear();
        Show?.Invoke($"{labels}多次同步未成功。请检查连接，或从托盘选择“全局同步”。" +
            (reminders ? "如有待核对的提醒，请在提醒事项的更多菜单中查看本机副本。" : ""));
    }

    internal void Reset()
    {
        timer.Stop();
        pending.Clear();
        failures.Clear();
        conflicts.Clear();
        creationRestored = false;
        unseen.Clear();
    }
}
