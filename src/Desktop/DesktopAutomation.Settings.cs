using System.Text.Json;
using System.Threading.Tasks;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed partial class DesktopAutomation
{
    private AppMutation Configure(AccountScope scope, string version, JsonElement patch)
    {
        // Materialize and validate the entire patch before changing any preference.
        // A preview must outlive the pipe's JsonDocument.
        var edits = new List<Action>();
        var labels = new List<string>();
        var fields = new List<string>();
        bool? visible = null, startup = null, monday = null, scheduled = null, completed = null;
        Point? position = null;
        static string On(bool value) => value ? "开启" : "关闭";
        void Flag(JsonElement value, string name, Action<bool> set)
        {
            bool flag = value.GetBoolean();
            labels.Add($"{name}　{On(flag)}");
            edits.Add(() => set(flag));
        }
        void Choice<T>(JsonElement value, string name, string[] names, Action<T> set) where T : struct, Enum
        {
            var option = Enum.Parse<T>(value.GetString()!, true);
            labels.Add($"{name}　{names[Array.IndexOf(Enum.GetValues<T>(), option)]}");
            edits.Add(() => set(option));
        }
        void Number(JsonElement value, string name, string unit, Action<double> set)
        {
            var number = value.GetDouble();
            labels.Add($"{name}　{number:0.####}{unit}");
            edits.Add(() => set(number));
        }
        void FontsPatch(JsonElement values)
        {
            var fonts = state.Fonts ?? new();
            foreach (var entry in values.EnumerateObject())
            {
                var key = entry.Value.GetString();
                var font = WidgetFonts.Available.Find(key);
                if (key != null && font == null) throw new ChangeRejected("NOT_FOUND");
                string title;
                switch (entry.Name)
                {
                    case "chinese": title = "中文字体"; fonts = fonts with { Chinese = font?.Key }; break;
                    case "latin": title = "英文与数字"; fonts = fonts with { Latin = font?.Key }; break;
                    case "display": title = "显示字体"; fonts = fonts with { Display = font?.Key }; break;
                    case "numerals": title = "日期数字"; fonts = fonts with { Numerals = font?.Key }; break;
                    default: throw new ChangeRejected("INVALID_INPUT");
                }
                labels.Add($"{title}　{font?.Label ?? "默认"}");
            }
            edits.Add(() => state.Fonts = fonts == new FontPreferences() ? null : fonts);
        }
        foreach (var field in patch.EnumerateObject())
        {
            fields.Add(field.Name);
            var value = field.Value;
            switch (field.Name)
            {
                case "layout":
                    var index = value.GetInt32();
                    labels.Add($"布局　{PanelState.LayoutNames[index]}");
                    edits.Add(() => state.Layout = index);
                    break;
                case "theme": Choice<ThemePreference>(value, "主题", ["跟随系统", "浅色", "深色"], v => state.Theme = v); break;
                case "scalePercent": Number(value, "缩放", "%", v => state.Scale = v / 100); break;
                case "opacityPercent": Number(value, "不透明度", "%", v => state.Opacity = v / 100); break;
                case "locked": Flag(value, "锁定位置", v => state.Locked = v); break;
                case "clickThrough": Flag(value, "点击穿透", v => state.ClickThrough = v); break;
                case "compatibility": Flag(value, "兼容窗口（重启生效）", v => state.Compatibility = v); break;
                case "taskSize": Choice<TaskCardSize>(value, "待办大小", ["中", "大", "列表"], v => state.TaskSize = v); break;
                case "taskSort": Choice<TaskOrder>(value, "待办排序", ["手动", "到期日", "创建日期", "优先级", "标题"], v => state.TaskSort = v); break;
                case "reverseSort": Flag(value, "反向排序", v => state.ReverseTaskSort = v); break;
                case "period": Choice<CalendarWindow.Period>(value, "日历视图", ["日", "周", "月", "年"], v => state.CalendarPeriod = v); break;
                case "sidebarWidth": Number(value, "日历侧栏宽度", "", v => state.CalendarSidebarWidth = v); break;
                case "sidebarHidden": Flag(value, "隐藏侧栏", v => state.CalendarSidebarHidden = v); break;
                case "miniHidden": Flag(value, "隐藏小月历", v => state.CalendarMiniHidden = v); break;
                case "mondayFirst": Flag(value, "周一开始", v => monday = v); break;
                case "scheduledReminders": Flag(value, "日历上显示计划提醒", v => scheduled = v); break;
                case "completedReminders": Flag(value, "日历上显示已完成提醒", v => completed = v); break;
                case "fonts": FontsPatch(value); break;
                case "visible":
                    visible = value.GetBoolean();
                    labels.Add(visible == true ? "显示面板" : "隐藏面板");
                    break;
                case "startOnLogin":
                    startup = value.GetBoolean();
                    labels.Add($"登录时启动　{On(startup.Value)}");
                    break;
                case "position":
                    position = new(value.GetProperty("left").GetDouble(), value.GetProperty("top").GetDouble());
                    labels.Add($"面板位置　{position.Value.X:0}，{position.Value.Y:0}");
                    break;
                default: throw new ChangeRejected("INVALID_INPUT");
            }
        }
        bool through = patch.TryGetProperty("clickThrough", out var pass) && pass.GetBoolean();
        void Validate()
        {
            Check(scope, version);
            var view = snapshot();
            if ((visible == false || through) && !view.TrayReady || startup.HasValue && view.Startup == null)
                throw new ChangeRejected("SOURCE_UNAVAILABLE");
        }
        return new("修改应用设置", string.Join("\n", labels), fields.ToArray(), Validate, ct =>
        {
            ct.ThrowIfCancellationRequested();
            foreach (var edit in edits) edit();
            if (monday != null || scheduled != null || completed != null)
                state.CalendarDisplay.Apply(monday, scheduled, completed);
            apply(visible, position, startup);
            if (startup.HasValue && snapshot().Startup != startup || visible.HasValue && snapshot().Visible != visible ||
                through && !state.ClickThrough || (monday != null || scheduled != null || completed != null) &&
                state.CalendarDisplay.Warning != null) throw new ChangeRejected("NEEDS_REVIEW");
            return Task.FromResult<CloudConfirmation?>(null);
        }, Manual: startup.HasValue);
    }
}
