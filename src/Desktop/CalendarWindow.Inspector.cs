using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow
{
    private const double InspectorThreshold = 700;
    private Border? inspector;
    private Appointment? inspected;
    private readonly List<Action<Appointment>> selectionPaint = [];
    private double InspectorWidth => Math.Clamp(Page.ActualWidth * .41, 292, 385);

    private void TrackSelection(Button chip, Appointment item, Panel content)
    {
        if (inspector == null || item.SourceId == CalendarVisibility.Scheduled) return;
        var original = chip.Background;
        var labels = content.Children.OfType<TextBlock>().Select(t => (Label: t, Text: t.Foreground)).ToArray();
        var accent = (SolidColorBrush)Palette.Color(ColorOf(item));
        var color = accent.Color;
        var ink = color.R * .299 + color.G * .587 + color.B * .114 > 145 ? Palette.Color("#141416") : Brushes.White;
        void SetSelected(Appointment selected)
        {
            bool active = selected == item;
            chip.Background = active ? accent : original;
            foreach (var label in labels) label.Label.Foreground = active ? ink : label.Text;
        }
        selectionPaint.Add(SetSelected);
        if (inspected != null) SetSelected(inspected);
    }

    private Border DayInspector(DateTime date)
    {
        inspector = new Border
        {
            Width = InspectorWidth,
            Background = Palette.Color(dark ? "#262629" : "#F2F2F7"),
            BorderBrush = Rule, BorderThickness = new(1, 1, 0, 0)
        };
        var daily = events.Where(e => e.SourceId != CalendarVisibility.Scheduled && Intersects(e, date, date.AddDays(1)));
        var selected = daily.FirstOrDefault(e => e.Id == inspected?.Id && e.SourceId == inspected.SourceId &&
            Start(e) == Start(inspected)) ?? daily.OrderBy(e => e.AllDay).ThenBy(Start).FirstOrDefault();
        if (selected != null) Inspect(selected);
        else
        {
            inspected = null;
            var empty = Text("没有日程", 16, Muted, FontWeights.Medium);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            inspector.Child = empty;
        }
        return inspector;
    }

    private void Inspect(Appointment item)
    {
        if (inspector == null) return;
        inspected = item;
        foreach (var paint in selectionPaint) paint(item);
        var list = new StackPanel { Margin = new(17, 14, 17, 24) };
        inspector.Child = new ScrollViewer
        {
            Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        bool editable = book.Demo || accounts?.CanOpenCalendars == true &&
            !item.SourceId.StartsWith("ics:", StringComparison.Ordinal) && accounts.CalendarActions(item.Id).Edit;
        var open = Clickable(Text(editable ? "编辑" : "查看详情", 14.5, Ink, FontWeights.Medium),
            editable ? "编辑日程" : "查看日程详情", () =>
        {
            if (inspected == item && Display.Visible(item.SourceId) && book.Events.Any(e => e.Id == item.Id &&
                e.SourceId == item.SourceId && e.Revision == item.Revision))
                edit(new(Id: item.Id, Revision: item.Revision, Occurrence: book.Demo ? Start(item) : null,
                    StartEditing: editable));
        });
        open.HorizontalAlignment = HorizontalAlignment.Right;
        open.Background = (Brush)Resources["MacMain"];
        open.Padding = new(14, 8, 14, 8);
        list.Children.Add(open);
        var summary = new StackPanel { Margin = new(12, 0, 0, 0) };
        var accent = Palette.Color(ColorOf(item));
        var heading = new DockPanel { Margin = new(0, 26, 0, 24) };
        heading.Children.Add(new Border { Width = 5, Background = accent, CornerRadius = new(3) });
        heading.Children.Add(summary);
        list.Children.Add(heading);
        var subject = Text(item.Title, 22, Ink, FontWeights.SemiBold);
        subject.TextWrapping = TextWrapping.Wrap;
        subject.Margin = new(0, 0, 0, 8);
        summary.Children.Add(subject);
        var dates = Start(item).ToString("yyyy年M月d日 dddd", Dates.Chinese);
        if (item.AllDay && End(item) > Start(item).AddDays(1))
            dates += " 至 " + End(item).AddDays(-1).ToString("yyyy年M月d日", Dates.Chinese);
        var when = Text(dates + "\n" + TimeLabel(item), 14.5);
        when.TextWrapping = TextWrapping.Wrap;
        summary.Children.Add(when);
        if (item.Recurring || item.Options?.Repeat != null)
        {
            var rule = item.Options?.Repeat is { } repeat ? RepeatPicker.Description(repeat) : "重复日程";
            var pattern = Text("↻  " + rule, 14, Muted);
            pattern.TextWrapping = TextWrapping.Wrap;
            pattern.Margin = new(0, 3, 0, 0);
            summary.Children.Add(pattern);
        }
        var options = Text("选项", 13, Muted, FontWeights.SemiBold);
        options.Margin = new(12, 0, 0, 8);
        list.Children.Add(options);
        void Row(string glyph, string key, string value, Brush? tint = null)
        {
            var content = new DockPanel();
            var icon = AppMenu.Symbol(glyph, 17);
            icon.Foreground = tint ?? Muted;
            icon.Margin = new(0, 0, 9, 0);
            content.Children.Add(icon);
            var name = Text(key, 14);
            name.Margin = new(0, 0, 14, 0);
            content.Children.Add(name);
            var detail = Text(value, 14, Muted);
            detail.TextAlignment = TextAlignment.Right;
            detail.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(detail);
            list.Children.Add(new Border
            {
                Background = (Brush)Resources["MacMain"], CornerRadius = new(15), Child = content,
                Padding = new(14, 12, 14, 12), Margin = new(0, 0, 0, 8)
            });
        }
        Row("\uE787", "日历", item.SourceName, accent);
        if (item.Location is { Length: > 0 } location) Row("\uE707", "地点", location);
        var alarms = new[] { item.ReminderMinutes ?? item.Options?.First, item.Options?.Second, item.Options?.Third }
            .OfType<int>().Select(m => m == 0 ? "开始时" : $"提前 {m} 分钟").ToArray();
        Row("\uEA8F", "提醒", item.UnresolvedReminder ? "请在原日历核对" : alarms.Length > 0 ? string.Join("、", alarms) : "无");
        Row("\uE804", "行程时间", item.Options?.TravelMinutes is { } minutes ? $"{minutes} 分钟" : "无");
        if (item.Options?.Attachments is { } files)
            Row("\uE723", "附件", string.Join("、", files.Items.Select(f => f.Name)));
        if (!string.IsNullOrWhiteSpace(item.Notes))
        {
            var note = Text(item.Notes, 14);
            note.TextWrapping = TextWrapping.Wrap;
            list.Children.Add(new Border
            {
                Background = (Brush)Resources["MacMain"], CornerRadius = new(15), Child = note, Padding = new(14, 12, 14, 12)
            });
        }
    }
}
