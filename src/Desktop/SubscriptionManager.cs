using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal enum SubscriptionColor { Calendar, DayOff, Workday }

internal sealed record RefreshPeriod(int Hours)
{
    public override string ToString() => $"每 {Hours} 小时";
}

internal sealed record SubscriptionRow(string Id, string Name, bool Enabled, string Status,
    AppleHolidayCalendar? Holidays, string Color, bool ShowSolarTerms, string DayOffColor, string WorkdayColor,
    bool UseSystemProxy, bool ResolveAtProxy, int RefreshHours)
{
    public static RefreshPeriod[] Periods { get; } = SavedSubscription.Intervals.Select(h => new RefreshPeriod(h)).ToArray();
    public bool Mainland => Holidays?.Mainland == true;
}

// The desktop owns the schedule even when the settings dialog is closed.
internal sealed partial class SubscriptionManager : IDisposable
{
    private sealed class Feed(SavedSubscription setting, IcsSubscription client)
    {
        internal SavedSubscription Setting = setting;
        internal readonly IcsSubscription Client = client;
        internal string Id => Client.Calendar.Id;
        internal Appointment[] Events = [];
        internal DateOnly Start, Until;
        internal string Color => Setting.Color ?? Client.Calendar.DisplayColor;
        internal string DayOffColor => Setting.DayOffColor ?? "#E43848";
        internal string WorkdayColor => Setting.WorkdayColor ?? "#70717A";
        internal IEnumerable<Appointment> Visible => Events.Where(e =>
            !Setting.HideSolarTerms || e.Holiday != HolidayKind.SolarTerm);
        internal IEnumerable<Appointment> Display => Visible.Select(e => e with
        {
            Accent = Color,
            DayMarkColor = e.Holiday switch
            {
                HolidayKind.DayOff => DayOffColor,
                HolidayKind.Workday => WorkdayColor,
                _ => null
            }
        });
        internal long NextAutomationRead;
        internal DateTimeOffset? ReadAt;
        internal DateTimeOffset? Attempted;
        internal bool Due(DateTimeOffset now) => Setting.Enabled && (Attempted == null ||
            now < Attempted || now - Attempted >= TimeSpan.FromHours(Setting.RefreshHours));
        internal int Skipped;
        internal string? Error;
        internal Task? Request;
        internal CancellationTokenSource? Reading;
        internal void CancelRead()
        {
            Request = null;
            Reading?.Cancel();
        }
        internal string Status => !Setting.Enabled ? "已隐藏，暂停刷新" :
            Error != null ? Error + (ReadAt == null ? "" : $" 仍显示 {ReadAt:M/d HH:mm} 的副本。") :
            ReadAt == null ? "" :
            $"{ReadAt:M/d HH:mm} 更新 · {Visible.Count()} 条" + (Skipped == 0 ? "" : $" · 跳过 {Skipped} 项");
    }

    private readonly SavedConnections store;
    private readonly CalendarBook book;
    private readonly Func<string, string, IcsSubscription> open;
    private readonly TimeProvider clock;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Dictionary<string, Feed> feeds = [];
    private CancellationTokenSource? active;
    private bool storageFailed;
    internal SyncWarnings? Warnings { get; init; }

    internal event Action? Changed;
    internal Func<string, CancellationToken, Task<bool>>? Undo { get; init; }
    private int jobs;
    internal bool Busy => jobs != 0;
    internal bool CanModify => active != null && !storageFailed;
    internal string Message { get; private set; } = "";
    internal IReadOnlyList<SubscriptionRow> Rows => feeds.Values.Select(f =>
        new SubscriptionRow(f.Id, f.Setting.Name, f.Setting.Enabled, f.Status, f.Client.Holidays,
            f.Color, !f.Setting.HideSolarTerms, f.DayOffColor, f.WorkdayColor, f.Setting.UseSystemProxy,
            f.Setting.ResolveAtProxy, f.Setting.RefreshHours)).ToArray();

    internal SubscriptionManager(SavedConnections store, CalendarBook book,
        Func<string, string, IcsSubscription>? open = null, TimeProvider? clock = null)
    {
        if (book.Demo) throw new InvalidOperationException();
        this.clock = clock ?? TimeProvider.System;
        this.store = store;
        this.book = book;
        this.open = open ?? ((name, url) => new IcsSubscription(name, url));
        timer.Tick += async (_, _) => await RefreshDueAsync();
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
            jobs = 0;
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
            var until = loaded.Min(f => f.Until);
            // A stale snapshot may no longer overlap any newly fetched dates.
            bool disjoint = first >= until;
            bool partial = visible.Any(f => f.Error != null || f.Skipped != 0 || f.ReadAt == null);
            book.DisplaySubscriptions(loaded.SelectMany(f => f.Display).ToArray(), first,
                disjoint ? loaded.Max(f => f.Until) : until, loaded.Min(f => f.ReadAt), disjoint || partial);
        }
        Changed?.Invoke();
    }

    private void Persist(IEnumerable<SavedSubscription> settings) => store.SaveSubscriptions(settings.ToArray());

    internal Task SubscribeAsync(AppleHolidayCalendar calendar, bool useSystemProxy = false, bool resolveAtProxy = false)
    {
        var existing = feeds.Values.FirstOrDefault(f => f.Client.Holidays == calendar);
        if (existing != null) return SetEnabledAsync(existing.Id, true);
        return AddAsync(HolidayName(calendar), calendar.Url, useSystemProxy, resolveAtProxy);
    }

    private string HolidayName(AppleHolidayCalendar calendar)
    {
        string name = calendar.Region + "节假日";
        var used = feeds.Values.Select(f => f.Setting.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string candidate = name;
        for (int i = 2; used.Contains(candidate); i++) candidate = $"{name} ({i})";
        return candidate;
    }

    internal Task SetColorAsync(string id, SubscriptionColor target, string? color) =>
        ChangeAppearanceAsync(id, s => target switch
        {
            SubscriptionColor.Calendar => s with { Color = color },
            SubscriptionColor.DayOff => s with { DayOffColor = color },
            SubscriptionColor.Workday => s with { WorkdayColor = color },
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        });

    internal Task ShowSolarTermsAsync(string id, bool show) =>
        ChangeAppearanceAsync(id, s => s with { HideSolarTerms = !show });

    private Task ChangeAppearanceAsync(string id, Func<SavedSubscription, SavedSubscription> change) =>
        ConfigureAsync(id, change, "已保存显示设置。");

    // One encrypted write per logical change, even when multiple display or refresh options change together.
    private Task ConfigureAsync(string id, Func<SavedSubscription, SavedSubscription> change, string message) =>
        RunAsync(async ct =>
        {
            if (!feeds.TryGetValue(id, out var feed)) return;
            var before = feed.Setting;
            var next = change(before);
            if (before == next) return;
            Persist(feeds.Values.Select(f => f == feed ? next : f.Setting));
            feed.Setting = next;
            Message = message;
            bool route = next.UseSystemProxy != before.UseSystemProxy || next.ResolveAtProxy != before.ResolveAtProxy;
            if (route || !next.Enabled) feed.CancelRead();
            if (!next.Enabled) Clear(feed);
            else if (route || !before.Enabled || before.RefreshHours != next.RefreshHours && feed.Due(clock.GetUtcNow()))
                await TryReadAsync(feed, ct);
        });

    private static void Clear(Feed feed)
    {
        feed.Events = [];
        feed.ReadAt = null;
        feed.Error = null;
        feed.Skipped = 0;
    }

    internal Task AddAsync(string name, string url, bool useSystemProxy = false, bool resolveAtProxy = false) => RunAsync(async ct =>
    {
        var setting = new SavedSubscription(name.Trim(), url.Trim(), true, UseSystemProxy: useSystemProxy,
            ResolveAtProxy: useSystemProxy && resolveAtProxy);
        var feed = new Feed(setting, open(setting.Name, setting.Url));
        if (feeds.ContainsKey(feed.Id)) throw new CalDavException("此链接已经订阅。");
        if (feeds.Values.Any(f => string.Equals(f.Setting.Name, setting.Name, StringComparison.OrdinalIgnoreCase)))
            throw new CalDavException("订阅名称已使用，请换个名称。");
        // The validated, encrypted local subscription is immediately usable.
        // DNS checks and parsing still take place for every remote read.
        Persist(feeds.Values.Select(f => f.Setting).Append(setting));
        feeds.Add(feed.Id, feed);
        await TryReadAsync(feed, ct);
    });

    internal Task SetIntervalAsync(string id, int hours) =>
        SavedSubscription.Intervals.Contains(hours)
            ? ConfigureAsync(id, s => s with { RefreshHours = hours }, $"已设置为每 {hours} 小时刷新。")
            : Task.CompletedTask;

    internal Task SetProxyAsync(string id, bool useSystemProxy, bool resolveAtProxy) =>
        ConfigureAsync(id, s => s with { UseSystemProxy = useSystemProxy, ResolveAtProxy = resolveAtProxy }, "");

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
                feed.CancelRead();
                Clear(feed);
            }
        }
    });

    internal bool Remove(string id, bool allowUndo = true)
    {
        if (!CanModify || !feeds.TryGetValue(id, out var feed)) return false;
        int index = Array.IndexOf(feeds.Keys.ToArray(), id);
        _ = RunAsync(ct =>
        {
            Persist(feeds.Values.Where(f => f != feed).Select(f => f.Setting));
            feeds.Remove(id);
            feed.CancelRead();
            Warnings?.Success("feed:" + id);
            if (allowUndo && Undo != null) _ = RestoreIfUndoneAsync(feed, index, ct);
            return Task.CompletedTask;
        });
        return !feeds.ContainsKey(id);
    }

    private async Task RestoreIfUndoneAsync(Feed feed, int index, CancellationToken ct)
    {
        try
        {
            if (await Undo!("订阅日历", ct) || ct.IsCancellationRequested || feeds.ContainsKey(feed.Id)) return;
            await RunAsync(async live =>
            {
                if (feeds.Values.Any(f => string.Equals(f.Setting.Name, feed.Setting.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new CalDavException("同名订阅已经存在，请检查订阅设置。");
                var next = feeds.Values.ToList();
                next.Insert(Math.Min(index, next.Count), feed);
                Persist(next.Select(f => f.Setting));
                feeds.Clear();
                foreach (var item in next) feeds.Add(item.Id, item);
                if (feed.Setting.Enabled && feed.ReadAt == null) await TryReadAsync(feed, live);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal Task RefreshAsync() => RefreshAsync(feeds.Values.Where(f => f.Setting.Enabled).ToArray());

    internal Task RefreshDueAsync()
    {
        var now = clock.GetUtcNow();
        var due = feeds.Values.Where(f => f.Due(now)).ToArray();
        // Idle ticks must not rebuild the dialog or steal focus from the active field.
        return due.Length == 0 ? Task.CompletedTask : RefreshAsync(due);
    }

    private Task RefreshAsync(Feed[] visible) => RunAsync(async ct =>
    {
        foreach (var feed in visible)
        {
            ct.ThrowIfCancellationRequested();
            await TryReadAsync(feed, ct);
        }
    });

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (active == null || storageFailed) return;
        var ct = active.Token;
        jobs++;
        Message = "";
        try
        {
            var work = action(ct);
            if (!work.IsCompleted && !ct.IsCancellationRequested) Publish();
            await work;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) Message = Explain(error);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                jobs--;
                Publish();
            }
        }
    }

    private static string Explain(Exception error) => error is CalDavException ? error.Message :
        App.IsStorageError(error) ? "无法保存本机订阅设置，请检查磁盘和权限。" : "无法读取订阅，请检查链接后重试。";

    private Task TryReadAsync(Feed feed, CancellationToken ct)
    {
        if (!feed.Setting.Enabled || feeds.GetValueOrDefault(feed.Id) != feed || ct.IsCancellationRequested)
            return Task.CompletedTask;
        if (feed.Request is { IsCompleted: false } current) return current;
        return feed.Request = ReadOneAsync(feed, ct);
    }

    private async Task ReadOneAsync(Feed feed, CancellationToken ct)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        feed.Reading = reading;
        try
        {
            await ReadAsync(feed, reading.Token);
            Warnings?.Success("feed:" + feed.Id);
        }
        catch (Exception) when (reading.IsCancellationRequested) { }
        catch (Exception error)
        {
            feed.Error = Explain(error);
            Warnings?.Failed("feed:" + feed.Id, "订阅日历");
        }
        finally { if (feed.Reading == reading) feed.Reading = null; }
    }

    private async Task ReadAsync(Feed feed, CancellationToken ct)
    {
        // Failed reads also advance the interval, without advancing the last good snapshot.
        feed.Attempted = clock.GetUtcNow();
        var today = clock.GetLocalNow().Date;
        bool holidays = feed.Client.Holidays != null;
        var start = holidays ? new DateTime(today.Year - 1, 1, 1) : today.AddDays(-30);
        var until = holidays ? start.AddYears(3) : start.AddDays(211);
        var snapshot = await feed.Client.ReadAsync(start, until, ct, feed.Setting.UseSystemProxy, feed.Setting.ResolveAtProxy);
        ct.ThrowIfCancellationRequested();
        feed.Events = snapshot.Events.Select(e => new Appointment(Guid.NewGuid().ToString("N"),
            e.Title, e.Start, e.End, feed.Id, feed.Setting.Name + " · 订阅", e.AllDay, e.Calendar.DisplayColor,
            Location: e.Location, Notes: e.Notes, Zone: e.SeriesZone, Recurring: e.Recurring, SeriesId: e.SeriesId)
            { Holiday = e.Holiday, Options = e.Options }).ToArray();
        feed.Start = DateOnly.FromDateTime(start);
        feed.Until = DateOnly.FromDateTime(until);
        feed.Skipped = snapshot.UnsupportedCount;
        feed.Error = null;
        feed.ReadAt = clock.GetLocalNow();
    }

    public void Dispose() => _ = SetActiveAsync(false);
}
