using System.Text.Json;
using System.Threading.Tasks;
using WindowsCalendar.ICloud;

namespace WindowsCalendar.Desktop;

internal sealed partial class SubscriptionManager
{
    private AppMutation Add(JsonElement args, CalendarVisibility display)
    {
        var holiday = Field(args, "code") is { } code
            ? AppleHolidayCalendar.Catalog.SingleOrDefault(h => h.Code == code) ?? throw new ChangeRejected("INVALID_INPUT")
            : null;
        string name = holiday == null ? Field(args, "name")!.Trim() : HolidayName(holiday);
        string url = holiday?.Url ?? Field(args, "url")!;
        bool useProxy = Option(args, "useSystemProxy"), resolve = Option(args, "resolveAtProxy");
        if (resolve && !useProxy) throw new ChangeRejected("INVALID_INPUT");
        string key;
        try { key = new IcsSubscription(name, url).Calendar.Id; }
        catch (CalDavException) { throw new ChangeRejected("INVALID_INPUT"); }
        var host = new Uri(url).IdnHost;
        void Validate()
        {
            if (!CanModify) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            if (feeds.ContainsKey(key) || feeds.Values.Any(f =>
                    string.Equals(f.Setting.Name, name, StringComparison.OrdinalIgnoreCase))) throw new ChangeRejected("CONFLICT");
        }
        string route = !useProxy ? "直接连接" : resolve ? "使用系统代理及代理端解析" : "使用系统代理";
        return new($"添加订阅「{name}」", $"从 {host} 读取日历，{route}。链接将加密保存在此电脑上。",
            ["name", "address", "useSystemProxy", "resolveAtProxy"], Validate, ct =>
            {
                ct.ThrowIfCancellationRequested();
                // RunAsync commits the setting before starting the first background GET.
                _ = AddAsync(name, url, useProxy, resolve);
                if (!feeds.TryGetValue(key, out var added)) throw new ChangeRejected("SOURCE_UNAVAILABLE");
                return Task.FromResult<CloudConfirmation?>(new(Id(added), Version(added, display)));
            }, Manual: true);
    }

    private AppMutation EnableAll(JsonElement args, CalendarVisibility display)
    {
        var version = Field(args, "ifVersion");
        bool enabled = Option(args, "enabled");
        void Validate()
        {
            if (!CanModify) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            if (version != CatalogVersion(display) || feeds.Values.All(f => f.Setting.Enabled == enabled))
                throw new ChangeRejected("CONFLICT");
        }
        string title = enabled ? "启用全部订阅" : "停用全部订阅";
        return new(title, string.Join("\n", feeds.Values.Where(f => f.Setting.Enabled != enabled).Select(f => f.Setting.Name)),
            ["enabled"], Validate, ct =>
            {
                ct.ThrowIfCancellationRequested();
                _ = SetAllEnabledAsync(enabled);
                if (feeds.Values.Any(f => f.Setting.Enabled != enabled)) throw new ChangeRejected("SOURCE_UNAVAILABLE");
                return Task.FromResult<CloudConfirmation?>(null);
            });
    }

    private AppMutation Edit(Feed feed, JsonElement args, CalendarVisibility display, bool remove)
    {
        string? version = Field(args, "ifVersion");
        var before = feed.Setting;
        void Validate()
        {
            if (!CanModify) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            if (feeds.GetValueOrDefault(feed.Id) != feed || Version(feed, display) != version)
                throw new ChangeRejected("CONFLICT");
        }
        Validate();
        if (remove)
        {
            return new($"移除订阅「{before.Name}」", "只移除此电脑上的订阅和本机预览。批准后 10 秒内可在最近操作中撤销。",
                ["remove"], Validate, ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Remove(feed.Id, allowUndo: false)) throw new ChangeRejected("SOURCE_UNAVAILABLE");
                    return Task.FromResult<CloudConfirmation?>(new(Id(feed), null));
                }, Manual: true, Delete: true);
        }

        var patch = args.GetProperty("patch");
        string[] fields = patch.EnumerateObject().Select(p => p.Name).ToArray();
        if (feed.Client.Holidays?.Mainland != true && fields.Any(k => k is "dayOffColor" or "workdayColor" or "showSolarTerms"))
            throw new ChangeRejected("INVALID_INPUT");
        bool proxy = Option(patch, "useSystemProxy", before.UseSystemProxy);
        bool resolve = Option(patch, "resolveAtProxy", proxy && before.ResolveAtProxy);
        if (resolve && !proxy) throw new ChangeRejected("INVALID_INPUT");
        string? Color(string name, string? fallback) => patch.TryGetProperty(name, out var value)
            ? value.GetString()?.ToUpperInvariant() : fallback;
        var next = before with
        {
            Enabled = Option(patch, "enabled", before.Enabled),
            UseSystemProxy = proxy, ResolveAtProxy = resolve,
            Color = Color("color", before.Color), DayOffColor = Color("dayOffColor", before.DayOffColor),
            WorkdayColor = Color("workdayColor", before.WorkdayColor),
            HideSolarTerms = !Option(patch, "showSolarTerms", !before.HideSolarTerms),
            RefreshHours = patch.TryGetProperty("refreshHours", out var hours) ? hours.GetInt32() : before.RefreshHours
        };
        bool visible = Option(patch, "visible", display.Visible(feed.Id));
        if (next == before && visible == display.Visible(feed.Id)) throw new ChangeRejected("CONFLICT");
        var changes = new List<string>();
        void Flag(string title, bool previous, bool current)
        {
            if (previous != current) changes.Add(title + (current ? "　开启" : "　关闭"));
        }
        Flag("订阅读取", before.Enabled, next.Enabled);
        Flag("在日历中显示", display.Visible(feed.Id), visible);
        Flag("使用系统代理", before.UseSystemProxy, proxy);
        Flag("代理端解析", before.ResolveAtProxy, resolve);
        Flag("显示节气", !before.HideSolarTerms, !next.HideSolarTerms);
        if (next.RefreshHours != before.RefreshHours) changes.Add($"每 {next.RefreshHours} 小时刷新");
        if (next.Color != before.Color) changes.Add("日历颜色　" + (next.Color ?? "默认"));
        if (next.DayOffColor != before.DayOffColor) changes.Add("休息日颜色　" + (next.DayOffColor ?? "默认"));
        if (next.WorkdayColor != before.WorkdayColor) changes.Add("工作日颜色　" + (next.WorkdayColor ?? "默认"));
        bool route = proxy != before.UseSystemProxy || resolve != before.ResolveAtProxy;
        return new($"修改订阅「{before.Name}」", string.Join("\n", changes), fields, Validate, ct =>
        {
            ct.ThrowIfCancellationRequested();
            if (before != next)
            {
                _ = ConfigureAsync(feed.Id, _ => next, "已保存订阅设置。");
                if (feed.Setting != next) throw new ChangeRejected("SOURCE_UNAVAILABLE");
            }
            if (display.Visible(feed.Id) != visible)
            {
                display.Show([feed.Id], visible);
                if (display.Warning != null) throw new ChangeRejected("NEEDS_REVIEW");
            }
            return Task.FromResult<CloudConfirmation?>(new(Id(feed), Version(feed, display)));
        }, Manual: route);
    }
}
