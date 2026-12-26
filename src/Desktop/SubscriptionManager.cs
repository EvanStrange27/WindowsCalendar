using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed record SubscriptionRow(string Id, string Name, bool Enabled, string Status);

// Owned by the desktop dispatcher. The settings dialog can close without stopping the hourly update.
internal sealed class SubscriptionManager : IDisposable
{
    private sealed class Feed(SavedSubscription setting, IcsSubscription client)
    {
        internal SavedSubscription Setting = setting;
        internal readonly IcsSubscription Client = client;
        internal string Id => Client.Calendar.Id;
        internal Appointment[] Events = [];
        internal DateOnly Start;
        internal DateTimeOffset? ReadAt;
        internal int Skipped;
        internal string? Error;
        internal string Status => !Setting.Enabled ? "已隐藏，暂停刷新" :
            Error != null ? Error + (ReadAt == null ? "" : $" 仍显示 {ReadAt:M/d HH:mm} 的副本。") :
            ReadAt == null ? "等待读取" :
            $"{ReadAt:M/d HH:mm} 更新 · {Events.Length} 条" + (Skipped == 0 ? "" : $" · 跳过 {Skipped} 项");
    }

    private readonly SavedConnections store;
    private readonly CalendarBook book;
    private readonly Func<string, string, IcsSubscription> open;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromHours(1) };
    private readonly Dictionary<string, Feed> feeds = [];
    private CancellationTokenSource? active;
    private bool storageFailed;

    internal event Action? Changed;
    internal bool Busy { get; private set; }
    internal bool CanModify => active != null && !storageFailed && !Busy;
    internal string Message { get; private set; } = "";
    internal IReadOnlyList<SubscriptionRow> Rows => feeds.Values.Select(f =>
        new SubscriptionRow(f.Id, f.Setting.Name, f.Setting.Enabled, f.Status)).ToArray();

    internal SubscriptionManager(SavedConnections store, CalendarBook book,
        Func<string, string, IcsSubscription>? open = null)
    {
        if (book.Demo) throw new InvalidOperationException();
        this.store = store;
        this.book = book;
        this.open = open ?? ((name, url) => new IcsSubscription(name, url));
        timer.Tick += async (_, _) => await RefreshAsync();
    }

    internal Task SetActiveAsync(bool enabled)
    {
        if (enabled == (active != null)) return Task.CompletedTask;
        if (!enabled)
        {
            timer.Stop();
            var previous = active;
            active = null;
            previous?.Cancel();
            previous?.Dispose();
            Busy = false;
            feeds.Clear();
            Message = "";
            Publish();
            return Task.CompletedTask;
        }
        active = new();
        storageFailed = false;
        try
        {
            foreach (var entry in store.LoadSubscriptions())
            {
                var feed = new Feed(entry, open(entry.Name, entry.Url));
                if (!feeds.TryAdd(feed.Id, feed)) throw new System.IO.InvalidDataException();
            }
        }
        catch (Exception ex) when (App.IsStorageError(ex) || ex is CalDavException)
        {
            feeds.Clear();
            storageFailed = true;
            Message = "无法读取本机订阅设置，已保留原文件。请检查本机存储后重试。";
            Publish();
            return Task.CompletedTask;
        }
        timer.Start();
        return RefreshAsync();
    }

    private void Publish()
    {
        var visible = feeds.Values.Where(f => f.Setting.Enabled).ToArray();
        var loaded = visible.Where(f => f.ReadAt != null).ToArray();
        if (loaded.Length == 0) book.DisplaySubscriptions([], default, default, null, false);
        else
        {
            var first = loaded.Max(f => f.Start);
            bool partial = visible.Any(f => f.Error != null || f.Skipped != 0 || f.ReadAt == null || f.Start != first);
            book.DisplaySubscriptions(loaded.SelectMany(f => f.Events).ToArray(), first, first.AddDays(211),
                loaded.Min(f => f.ReadAt), partial);
        }
        Changed?.Invoke();
    }

    private void Persist(IEnumerable<SavedSubscription> settings) => store.SaveSubscriptions(settings.ToArray());

    internal Task AddAsync(string name, string url) => RunAsync(async ct =>
    {
        var setting = new SavedSubscription(name.Trim(), url.Trim(), true);
        var feed = new Feed(setting, open(setting.Name, setting.Url));
        if (feeds.ContainsKey(feed.Id)) throw new CalDavException("此链接已经订阅。");
        if (feeds.Values.Any(f => string.Equals(f.Setting.Name, setting.Name, StringComparison.OrdinalIgnoreCase)))
            throw new CalDavException("订阅名称已使用，请换个名称。");
        await ReadAsync(feed, ct);
        ct.ThrowIfCancellationRequested();
        Persist(feeds.Values.Select(f => f.Setting).Append(setting));
        feeds.Add(feed.Id, feed);
        Message = "已添加订阅，每小时自动刷新。";
    });

    internal Task SetEnabledAsync(string id, bool enabled) => ChangeEnabledAsync(f => f.Id == id, enabled);

    internal Task SetAllEnabledAsync(bool enabled) => ChangeEnabledAsync(_ => true, enabled);

    private Task ChangeEnabledAsync(Func<Feed, bool> applies, bool enabled) => RunAsync(async ct =>
    {
        var changes = feeds.Values.Where(f => f.Setting.Enabled != enabled && applies(f))
            .ToDictionary(f => f, f => f.Setting with { Enabled = enabled });
        if (changes.Count == 0) return;
        // Commit the whole selection before touching the live rows or their cached events.
        Persist(feeds.Values.Select(f => changes.GetValueOrDefault(f, f.Setting)));
        foreach (var (feed, setting) in changes) feed.Setting = setting;
        foreach (var feed in changes.Keys)
        {
            ct.ThrowIfCancellationRequested();
            if (enabled) await TryReadAsync(feed, ct);
            else
            {
                feed.Events = [];
                feed.ReadAt = null;
                feed.Error = null;
            }
        }
    });

    internal void Remove(string id)
    {
        if (!feeds.ContainsKey(id)) return;
        _ = RunAsync(_ =>
        {
            Persist(feeds.Values.Where(f => f.Id != id).Select(f => f.Setting));
            feeds.Remove(id);
            Message = "已从本机移除订阅。";
            return Task.CompletedTask;
        });
    }

    internal Task RefreshAsync() => RunAsync(async ct =>
    {
        var visible = feeds.Values.Where(f => f.Setting.Enabled).ToArray();
        foreach (var feed in visible)
        {
            ct.ThrowIfCancellationRequested();
            await TryReadAsync(feed, ct);
        }
        var failed = visible.Count(f => f.Error != null);
        if (failed > 0) Message = $"{failed} 个订阅未更新，请查看各订阅状态。";
        else if (visible.Length > 0) Message = $"已更新 {visible.Length} 个订阅。";
    });

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (active == null || Busy || storageFailed) return;
        var ct = active.Token;
        Busy = true;
        Message = "";
        Changed?.Invoke();
        try { await action(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) Message = Explain(error);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                Busy = false;
                Publish();
            }
        }
    }

    private static string Explain(Exception error) => error is CalDavException ? error.Message :
        App.IsStorageError(error) ? "无法保存本机订阅设置，请检查磁盘和权限。" : "无法读取订阅，请检查链接后重试。";

    private static async Task TryReadAsync(Feed feed, CancellationToken ct)
    {
        try { await ReadAsync(feed, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested) { feed.Error = Explain(error); }
    }

    private static async Task ReadAsync(Feed feed, CancellationToken ct)
    {
        var start = DateTime.Today.AddDays(-30);
        var snapshot = await feed.Client.ReadAsync(start, start.AddDays(211), ct);
        ct.ThrowIfCancellationRequested();
        feed.Events = snapshot.Events.Select(e => new Appointment(Guid.NewGuid().ToString("N"),
            e.Title, e.Start, e.End, feed.Id, feed.Setting.Name + " · 订阅", e.AllDay, e.Calendar.DisplayColor,
            Recurring: e.Recurring, SeriesId: e.SeriesId)).ToArray();
        feed.Start = DateOnly.FromDateTime(start);
        feed.Skipped = snapshot.UnsupportedCount;
        feed.Error = null;
        feed.ReadAt = DateTimeOffset.Now;
    }

    public void Dispose() => _ = SetActiveAsync(false);
}
