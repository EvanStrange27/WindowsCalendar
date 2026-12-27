using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class EventSheet
{
    internal static bool SafeUrl(string value, out Uri? link) =>
        Uri.TryCreate(value, UriKind.Absolute, out link) && link.Scheme is "https" or "http" &&
        link.UserInfo.Length == 0 && link.Host.Length > 0 && !value.Any(char.IsControl);

    private static string DateText(DateTime day) => day.ToString("yyyy年M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN"));

    private void DisplayDetails()
    {
        var span = LocalSeries && appointment is { Recurring: true } occurrence
            ? new EventSpan(occurrence.Start, occurrence.End, occurrence.Zone ?? DemoWorkspace.Zone, occurrence.AllDay)
            : baseline.When!;
        var from = span.AllDay ? span.Start.Date : span.Start.LocalDateTime;
        var end = span.AllDay ? span.End.Date.AddDays(-1) : span.End.LocalDateTime;
        Headline.Text = baseline.Title;
        Schedule.Text = span.AllDay ? DateText(from) + (end == from ? "" : " 至 " + DateText(end)) + "\n全天" :
            from.Date == end.Date ? $"{DateText(from)}\n{from:HH:mm}–{end:HH:mm}" :
            $"{DateText(from)} {from:HH:mm}\n至 {DateText(end)} {end:HH:mm}";
        OtherZone.Visibility = Visibility.Collapsed;
        if (!span.AllDay && (span.Start.DateTime != from || span.End.DateTime != end))
        {
            var tz = span.Zone == "UTC" ? "GMT" : span.Zone;
            OtherZone.Text = $"{span.Start:HH:mm}–{span.End:HH:mm} ({tz})";
            OtherZone.Visibility = Visibility.Visible;
        }
        SeriesLabel.Visibility = Visible(baseline.Options?.Repeat != null || appointment!.Recurring);
        Pattern.Text = baseline.Options?.Repeat == null ? "重复日程" : RepeatPicker.Description(baseline.Options.Repeat);
        if (!Pattern.Text.Contains("重复")) Pattern.Text += "重复";
        DetailLocation.Children.Clear();
        if (!string.IsNullOrWhiteSpace(baseline.Location))
        {
            DetailLocation.Children.Add(new TextBlock { Style = (Style)FindResource("Heading"), Text = "地点" });
            DetailLocation.Children.Add(Place(baseline.Location));
        }
        ReadNotes.Text = baseline.Notes ?? "";
        NotesCard.Visibility = Visible(!string.IsNullOrEmpty(baseline.Notes));
        Expand.Visibility = Visible(ReadNotes.Text.Length > 100 || ReadNotes.Text.Count(c => c == '\n') >= 4);
        Links.Children.Clear();
        if (baseline.Options?.Url is { } url)
        {
            var link = Place(url);
            if (NotesCard.Visibility == Visibility.Visible) link.Margin = new(0, 10, 0, 0);
            Links.Children.Add(link);
        }
        Timeline.Visibility = Visible(!span.AllDay);
        if (!span.AllDay) DrawChart(from, end);
    }

    private Border Place(string value)
    {
        bool valid = SafeUrl(value, out var uri);
        var row = new DockPanel { MinHeight = 58 };
        var icon = AppMenu.Symbol(valid ? "\uE774" : "\uE707", 21);
        icon.Foreground = Palette.Color(valid ? "#007AFF" : "#808088");
        icon.Margin = new(3, 0, 12, 0);
        row.Children.Add(icon);
        var copy = new Button { Style = (Style)FindResource("Round"), Background = (Brush)FindResource("RemClock"),
            Foreground = (Brush)FindResource("MacText"), ToolTip = "复制", Content = "\uE8C8", Width = 33, Height = 33, FontSize = 15, Margin = new(8, 0, 0, 0) };
        AutomationProperties.SetName(copy, "复制");
        DockPanel.SetDock(copy, Dock.Right);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(value); copy.Content = "\uE73E"; }
            catch (System.Runtime.InteropServices.ExternalException) { Notice("剪贴板正被占用，请稍后再试。"); }
        };
        row.Children.Add(copy);
        if (valid)
        {
            var launch = new Button { Style = (Style)FindResource("Pill"), Background = (Brush)FindResource("RemClock"),
                Content = "打开", FontSize = 14, Height = 34, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = uri!.AbsoluteUri, Margin = new(10, 0, 0, 0) };
            DockPanel.SetDock(launch, Dock.Right);
            launch.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
                catch (Exception) { Notice("未能打开该链接，可复制到浏览器中。"); }
            };
            row.Children.Add(launch);
        }
        row.Children.Add(new TextBlock { Text = valid ? uri!.IdnHost : value, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, ToolTip = value, Margin = new(0, 8, 0, 8) });
        return new Border { Style = (Style)FindResource("Box"), Child = row };
    }

    private void DrawChart(DateTime start, DateTime end)
    {
        Chart.Children.Clear();
        var lower = start.Date.AddHours(start.Hour);
        if (start.Minute < 20 && lower > DateTime.MinValue) lower = lower.AddHours(-1);
        int hours = Math.Clamp((int)Math.Ceiling((end - lower).TotalHours - .04), 2, 6);
        if (lower > DateTime.MaxValue.AddHours(-hours)) { Timeline.Visibility = Visibility.Collapsed; return; }
        const double step = 49;
        Chart.Height = hours * step;
        for (int i = 0; i <= hours; i++)
        {
            Chart.Children.Add(new Border { Background = (Brush)FindResource("RemSeparator"), VerticalAlignment = VerticalAlignment.Top,
                Margin = new(49, i * step, 0, 0), Height = 1 });
            Chart.Children.Add(new TextBlock { Text = lower.AddHours(i).ToString("HH:mm", CultureInfo.InvariantCulture),
                FontSize = 11.5, Foreground = (Brush)FindResource("MacMuted"), VerticalAlignment = VerticalAlignment.Top,
                Margin = new(1, i * step - 8, 0, -10) });
        }
        var visible = events.Where(e => e.Id != appointment!.Id || e.Start != appointment.Start).Append(appointment!);
        foreach (var lane in CalendarTimeline.Arrange(visible, lower, lower.AddHours(hours), step, 12))
        {
            var entry = lane.Item;
            bool selected = entry.Id == appointment!.Id && entry.Start == appointment.Start;
            string hex = entry.Accent ?? session?.CalendarColors?.GetValueOrDefault(entry.SourceId) ??
                (entry.SourceId == DemoWorkspace.Life ? "#FF375F" : "#279BF5");
            var color = ((SolidColorBrush)Palette.Color(hex)).Color;
            var light = 299 * color.R + 587 * color.G + 114 * color.B > 165000;
            var ink = !selected ? (Brush)FindResource("MacText") : !light ? Brushes.White : Palette.Color(
                $"#{color.R / 2:X2}{color.G / 2:X2}{color.B / 2:X2}");
            var lines = new StackPanel { Margin = new(7, lane.Height > 37 ? 4 : 0, 5, 0), VerticalAlignment = VerticalAlignment.Top };
            lines.Children.Add(new TextBlock { Text = entry.Title, Foreground = ink, FontSize = lane.Height < 17 ? 9 : 11.5,
                FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (lane.Height > 33)
                lines.Children.Add(new TextBlock { Text = $"{entry.Start.LocalDateTime:HH:mm} – {entry.End.LocalDateTime:HH:mm}",
                    FontSize = 11, Foreground = ink, TextTrimming = TextTrimming.CharacterEllipsis });
            var target = new Button
            {
                Style = (Style)FindResource("Block"), Background = selected ? Palette.Color(hex) : Palette.Alpha(hex, 37),
                Content = lines, ToolTip = entry.Title, Padding = new(0), Focusable = !selected,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = !selected, ClipToBounds = true,
                Margin = new(1, lane.Top + 1, 1, 0), Height = Math.Max(11, lane.Height - 1)
            };
            AutomationProperties.SetName(target, entry.Title);
            target.Click += (_, _) =>
            {
                if (Busy || !DiscardChanges()) return;
                NextAppointment = entry.Id;
                if (session?.Local == true) NextOccurrence = CalendarTimeline.Start(entry);
                Done();
            };
            var track = new Grid { Margin = new(53, 0, 7, 0) };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lane.Column, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lane.Span, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(lane.Columns - lane.Column - lane.Span, GridUnitType.Star) });
            Grid.SetColumn(target, 1);
            track.Children.Add(target);
            Chart.Children.Add(track);
        }
    }
}
