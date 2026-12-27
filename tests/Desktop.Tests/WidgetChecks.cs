using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;

// The live widget tree, rendered offscreen. Never capture the desktop, a provider window or existing state.
internal static class WidgetChecks
{
    private static readonly string[] Names = ["panel", "compact", "agenda", "two-days", "four-days", "notes"];

    internal static void Export()
    {
        var path = Path.Combine("artifacts", $"widgets-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        Run((ok, message) => { if (!ok) throw new InvalidOperationException(message); }, path);
        Console.WriteLine(path);
    }

    internal static void Run(Action<bool, string> check, string? path = null)
    {
        DateOutlines(check);
        DayTargets(check);
        DateColumn(check, new DateTime(2026, 12, 27), "冬月十九", true);
        DateColumn(check, new DateTime(2025, 8, 12), "闰六月十九", true);
        DateColumn(check, new DateTime(2026, 12, 28), "星期一", false);
        DateColumn(check, new DateTime(2026, 12, 1), "星期二", false);
        DateColumn(check, new DateTime(2026, 12, 31), "星期四", false, wide: true);
        var fixture = DateTime.Today.AddHours(8);
        var book = new CalendarBook(true, DateOnly.FromDateTime(fixture));
        var state = new PanelState { Theme = ThemePreference.Light };
        int settingsOpened = 0;
        var panel = new PanelWindow(book, state, () => settingsOpened++, false, notes: new NotesStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        try
        {
            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            for (int index = 0; index < Names.Length; index++)
            {
                state.Theme = theme;
                state.Layout = index;
                panel.RenderAt(fixture);
                var view = (Viewbox)panel.Content!;
                var surface = (Canvas)view.Child!;
                var size = panel.LogicalSize;
                panel.Content = null;
                view.Measure(size);
                view.Arrange(new Rect(size));
                view.UpdateLayout();
                if (index == 0)
                {
                    var row = Children(panel.Tasks).OfType<DockPanel>().First(r => r.Tag is Todo);
                    var titleText = Children(row).OfType<TextBlock>().First(t => t.Text.Contains(((Todo)row.Tag).Title));
                    var run = titleText.Inlines.OfType<Run>().Last();
                    foreach (var target in new object[] { run, titleText, panel.Tasks.Caption, panel.Tasks })
                    {
                        var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                            { RoutedEvent = UIElement.MouseRightButtonUpEvent, Source = target };
                        panel.RaiseEvent(click);
                        check(!click.Handled && settingsOpened == 0, "Right-clicking task text never invokes settings");
                    }
                    check(row.ContextMenu is AppMenu && panel.Tasks.ContextMenu is AppMenu &&
                        row.ContextMenu != panel.Tasks.ContextMenu && panel.ContextMenu is AppMenu &&
                        row.ContextMenu.Items.OfType<MenuItem>().Any(i => i.Header as string == "详细信息"),
                        "Task rows, captions and widget gaps have independent menus");
                }
                string label = Names[index] + "-" + theme.ToString().ToLowerInvariant();
                check(size == new Size(index == 4 ? 819 : 395, 607) &&
                    surface.Children.Count == (index < 2 || index is 4 or 5 ? 4 : 2) &&
                    surface.Children.OfType<FrameworkElement>().All(element =>
                        Canvas.GetLeft(element) >= 0 && Canvas.GetTop(element) >= 0 &&
                        element.ActualWidth > 0 && element.ActualHeight > 0 &&
                        Canvas.GetLeft(element) + element.ActualWidth <= size.Width &&
                        Canvas.GetTop(element) + element.ActualHeight <= size.Height),
                    "Widget layout bounds " + label);
                if (index is 3 or 4)
                {
                    var indicators = Children(view).OfType<System.Windows.Shapes.Ellipse>()
                        .Where(item => item.Width == 5.5 && item.Parent is Canvas).ToArray();
                    check(indicators.Length == 1 && Canvas.GetLeft(indicators[0]) > 16,
                        "Current hour indicator clears the time labels " + label);
                }
                int factor = path == null ? 1 : 2;
                var image = new RenderTargetBitmap((int)size.Width * factor, (int)size.Height * factor,
                    factor * 96, factor * 96, PixelFormats.Pbgra32);
                image.Render(view);
                var data = new byte[4];
                int Pixel(int x, int y, int component)
                {
                    image.CopyPixels(new Int32Rect(x * factor, y * factor, 1, 1), data, 4, 0);
                    return data[component];
                }
                check(Pixel(0, 0, 3) < 10 && Pixel(90, 402, 3) == 0 &&
                    Pixel((int)size.Width - 190, 434, 3) > 240 && Pixel(90, 10, 3) > 240 &&
                    (Pixel(90, 10, 1) > 128) == (theme == ThemePreference.Light),
                    "Rendered paper, continuous corner, gap and theme " + label);
                if (path != null)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var output = File.Create(Path.Combine(path, label + ".png"));
                    encoder.Save(output);
                }
            }
        }
        finally { panel.Close(); }
        state.Layout = 0;
        state.Opacity = .75;
        var translucent = new PanelWindow(book, state, () => { }, false, notes: new NotesStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        try
        {
            var view = (Viewbox)translucent.Content!;
            translucent.Content = null;
            view.Measure(translucent.LogicalSize);
            view.Arrange(new Rect(translucent.LogicalSize));
            view.UpdateLayout();
            var paths = Children(view).OfType<System.Windows.Shapes.Path>()
                .Count(p => p.Fill is SolidColorBrush { Color.A: 191 });
            check(paths == 4 && translucent.Opacity == 1, "Background opacity preserves text and event color");
        }
        finally { translucent.Close(); }
        InitialView(check, path, fixture);
        SeriesLists(check);
    }

    private static void SeriesLists(Action<bool, string> check)
    {
        var now = new DateTime(2031, 1, 1, 8, 0, 0);
        var source = new Source("one", "Studio", "#2244CC");
        var next = new Entry("Moved", now.AddDays(1), now.AddDays(1).AddHours(1), false, source, SeriesId: "series");
        var later = next with { Title = "Later", Start = now.AddDays(11), End = now.AddDays(11).AddHours(1) };
        var current = next with { Title = "Current", Start = now.AddMinutes(-30), End = now.AddHours(1) };
        string[] Labels(Variant variant, DateTime at, params Entry[] entries)
        {
            var root = new CalendarCard(variant, at, at, entries, _ => { }, _ => { }, _ => { }, () => { },
                dark: false).Root;
            var size = CalendarCard.Sizes[(int)variant];
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            return Children(root).OfType<TextBlock>().Select(t => t.Text).ToArray();
        }
        foreach (var variant in new[] { Variant.Summary, Variant.Agenda })
        {
            var point = new Entry("Instant", now.Date.AddDays(1), now.Date.AddDays(1), false, source);
            check(point.TimeRange == "00:00" && !point.On(now.Date) && point.On(now.Date.AddDays(1)) &&
                Labels(variant, now, point).Count(t => t == "Instant") == 1,
                "A midnight point has one label only on its own day in " + variant);
            var labels = Labels(variant, now, later, next, current);
            check(labels.Contains("Current") && !labels.Contains("Moved") && !labels.Contains("Later"),
                "An ongoing occurrence takes priority in " + variant);
            labels = Labels(variant, current.End, later, current, next);
            check(labels.Contains("Moved") && !labels.Contains("Current") && !labels.Contains("Later") &&
                !labels.Any(t => t.Contains("1月12日")), "Advance at the exclusive end without empty days in " + variant);
            var span = current with { Start = now.Date.AddDays(-1), End = now.Date.AddDays(2), AllDay = true };
            labels = Labels(variant, now, span, later);
            check(labels.Count(t => t == "Current") == 1 && !labels.Contains("Later"),
                "A recurring all-day span occupies a single row in " + variant);
        }
        var same = next with { SeriesId = null };
        var combined = Labels(Variant.Agenda, now, next, next with { Source = source with { Scope = "two" } },
            next with { SeriesId = "another" }, same, same, later);
        check(combined.Count(t => t == "Moved") == 5 && !combined.Contains("Later"),
            "Calendar and UID isolate series and same-title one-offs");
        var second = next with { Start = now.AddHours(2), End = now.AddHours(3) };
        foreach (var variant in new[] { Variant.Compact, Variant.ShortTimeline, Variant.Week })
        {
            var labels = Labels(variant, now, current, second);
            check(labels.Contains("Current") && labels.Contains("Moved"), "Other views retain each instance in " + variant);
        }
    }

    private static void DateOutlines(Action<bool, string> check)
    {
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out var face)) throw new InvalidOperationException("Missing Windows UI font");
        check("0123456789".All(digit =>
        {
            var stroke = DateNumerals.Outline(digit, null);
            var local = DateNumerals.Outline(digit, face);
            return stroke.Bounds is { Width: > 0, Height: > 0 } && !local.IsFrozen &&
                local.Bounds == face.GetGlyphOutline(face.CharacterToGlyphMap[digit], 100, 100).Bounds &&
                local.Bounds != stroke.Bounds;
        }), "A local typeface supplies the date outlines while the built-in strokes remain available");
    }

    private static void DayTargets(Action<bool, string> check)
    {
        var now = new DateTime(2031, 1, 30, 8, 0, 0);
        var source = new Source("test", "Example", "#3766CC");
        CalendarCard Make(Variant variant, params Entry[] entries)
        {
            var card = new CalendarCard(variant, now, now, entries, _ => { }, _ => { }, _ => { }, () => { });
            var size = CalendarCard.Sizes[(int)variant];
            card.Root.Measure(size);
            card.Root.Arrange(new Rect(size));
            card.Root.UpdateLayout();
            return card;
        }
        var month = Make(Variant.Month);
        var dates = Children(month.Root).OfType<Button>().Where(b => b.Tag is DateTime).ToArray();
        check(dates.Length == 31 && dates.All(b =>
            month.Hit(b.TranslatePoint(new(b.ActualWidth / 2, b.ActualHeight / 2), month.Root)).Day == (DateTime)b.Tag),
            "Month menu uses every actual day cell through the last week");
        var upcoming = new Entry("Next", now.AddDays(1), now.AddDays(1).AddHours(1), false, source);
        var weekend = upcoming with { Start = now.AddDays(3), End = now.AddDays(3).AddHours(1) };
        var summary = Make(Variant.Summary, upcoming, weekend);
        check(summary.Hit(new(88, 161)).Day == now.Date && summary.Hit(new(286, 22)).Day == now.Date.AddDays(1) &&
            summary.Hit(new(286, 156)).Day == now.Date.AddDays(3), "Both actual future sections and today in a wide summary");
        var busy = Make(Variant.Summary, Enumerable.Range(0, 9).Select(i =>
            new Entry("Spill", now.AddHours(i), now.AddHours(i + 1), false, source)).ToArray());
        check(busy.Hit(new(310, 35)).Day == now.Date, "Spill from today retains its date on the right");
        var compact = Make(Variant.Compact, upcoming);
        check(compact.Hit(new(60, 22)).Day == now.Date && compact.Hit(new(60, 145)).Day == now.Date.AddDays(1),
            "Compact tomorrow preview below today's heading");
        var timeline = Make(Variant.Week, upcoming);
        check(timeline.Hit(new(101, 132)).Day == now.Date && timeline.Hit(new(775, 132)).Day == now.Date.AddDays(3) &&
            timeline.Hit(new(775, 132)).Clock is { } clock && clock.Minute % 15 == 0, "Future column and clock interval");
        var extended = Make(Variant.Week, new Entry("Long", now, now.AddHours(12), false, source));
        check(extended.Hit(new(300, 132)).Day == now.Date && extended.Hit(new(783, 132)).Day == now.Date.AddDays(2),
            "Timeline continuation of today does not advance the day");
        var agenda = Make(Variant.Agenda, upcoming, weekend);
        check(agenda.Hit(new(230, 24)).Day == now.Date && agenda.Hit(new(230, 371)).Day == now.Date.AddDays(3),
            "Agenda blank space follows the last visible group");
    }

    private static void DateColumn(Action<bool, string> check, DateTime date, string expected, bool lunar, bool wide = false)
    {
        var card = new CalendarCard(Variant.Date, date, date, [], _ => { }, _ => { }, _ => { }, () => { },
            dark: false, showLunar: lunar);
        var size = CalendarCard.Sizes[(int)Variant.Date];
        var digits = Children(card.Root).OfType<System.Windows.Shapes.Path>()
            .Single(p => AutomationProperties.GetName(p) == date.Day.ToString(Dates.Chinese));
        var caption = lunar ? Dates.Weekday(date) : date.ToString("yyyy年M月");
        var heading = (StackPanel)Children(card.Root).OfType<TextBlock>().Single(t => t.Text == caption).Parent;
        if (wide)
        {
            // Simulate unusually wide glyphs without requiring a third-party font.
            heading.LayoutTransform = new ScaleTransform(3, 1);
            digits.LayoutTransform = new ScaleTransform(2, 1);
        }
        card.Root.Measure(size);
        card.Root.Arrange(new Rect(size));
        card.Root.UpdateLayout();
        var column = Children(card.Root).OfType<StackPanel>().Single(p => AutomationProperties.GetName(p) == expected);
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(card.Root).TransformBounds(new Rect(element.RenderSize));
        var inside = new Rect(11, 14, size.Width - 22, size.Height - 28);
        var title = Bounds(heading);
        var number = Bounds(digits);
        var side = Bounds(column);
        check(inside.Contains(title) && inside.Contains(number) && inside.Contains(side) &&
            title.Bottom <= Math.Min(number.Top, side.Top) && number.Right < side.Left,
            "Date title, digits and side column fit without overlap: " + expected);
        var glyphs = Children(column).OfType<System.Windows.Shapes.Path>().ToArray();
        check(glyphs.Length == expected.Length && glyphs.All(glyph =>
        {
            var cell = (Grid)glyph.Parent;
            var ink = glyph.TransformToAncestor(cell).TransformBounds(glyph.RenderedGeometry.Bounds);
            return !ink.IsEmpty && ink.Width > 0 && ink.Height > 0 && new Rect(cell.RenderSize).Contains(ink);
        }), "Every stroke fits its vertical date cell: " + expected);
    }

    private static void InitialView(Action<bool, string> check, string? path, DateTime fixture)
    {
        var day = DateOnly.FromDateTime(fixture);
        var book = new CalendarBook(false, day);
        var state = new PanelState();
        var calls = new List<SourceKind>();
        var panel = new PanelWindow(book, state, () => { }, false, notes: new NotesStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        panel.Connect += calls.Add;
        try
        {
            (Viewbox View, SourcePrompt[] Prompts) Render()
            {
                panel.RenderAt(fixture);
                var view = (Viewbox)panel.Content;
                panel.Content = null;
                view.Measure(panel.LogicalSize);
                view.Arrange(new Rect(panel.LogicalSize));
                view.UpdateLayout();
                return (view, Children(view).OfType<SourcePrompt>().ToArray());
            }
            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            foreach (int layout in Enumerable.Range(0, Names.Length))
            {
                state.Theme = theme;
                state.Layout = layout;
                var (view, prompts) = Render();
                check(prompts.Length == 3 && prompts.Select(p => p.Kind).Distinct().Count() == 3 &&
                    prompts.All(p => p.ConnectButton.ActualWidth > 100 && p.ConnectButton.ActualHeight > 32 &&
                        p.ActualWidth <= 356 && p.ActualHeight <= 120),
                    "Calendar and both task source actions in layout " + layout);
                if (path != null && layout == 0)
                {
                    var image = new RenderTargetBitmap(790, 1214, 192, 192, PixelFormats.Pbgra32);
                    image.Render(view);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var output = File.Create(Path.Combine(path, $"welcome-{theme.ToString().ToLowerInvariant()}.png"));
                    encoder.Save(output);
                }
            }
            state.Layout = 0;
            var (_, actions) = Render();
            check(calls.Count == 0, "Displaying the account panel never accesses a provider");
            void Click(SourceKind kind) => actions.Single(p => p.Kind == kind).ConnectButton
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(SourceKind.ICloud);
            Click(SourceKind.Outlook);
            Click(SourceKind.Reminders);
            check(calls.SequenceEqual([SourceKind.ICloud, SourceKind.Outlook, SourceKind.Reminders]), "Open only the requested provider");
            state.Privacy = true;
            Click(SourceKind.ICloud);
            check(Render().Prompts.Length == 0 && calls.Count == 3, "No setup action while private");
            state.Privacy = false;
            state.Paused = true;
            Click(SourceKind.Outlook);
            check(Render().Prompts.Length == 0 && calls.Count == 3, "No setup action while paused");
            state.Paused = false;
            book.DisplayCalendarSnapshot([], 0, day, day.AddDays(1));
            check(Render().Prompts.Select(p => p.Kind).ToHashSet().SetEquals([SourceKind.Outlook, SourceKind.Reminders]), "An empty calendar can still be connected");
            book.DisplayOutlookSnapshot("Fixture", []);
            check(Render().Prompts.Length == 0, "An empty list can still be connected");
            var eventTime = new DateTimeOffset(fixture.AddHours(1));
            book.DisplayCalendarSnapshot([
                new("fixture", "Series", eventTime, eventTime.AddHours(1), "source", "Studio",
                    Accent: "#2244CC", UnresolvedReminder: true, Recurring: true, SeriesId: "rotation"),
                new("another", "Series", eventTime.AddHours(2), eventTime.AddHours(3), "source", "Studio",
                    Accent: "#2244CC", UnresolvedReminder: true, Recurring: true, SeriesId: "rotation")
            ], 0, day, day.AddDays(1));
            foreach (var layout in Enumerable.Range(0, Names.Length))
            {
                state.Layout = layout;
                var tiles = Children(Render().View).ToArray();
                // Layout 1 contains both a compact card with two rows and a wide list with one.
                int rows = layout switch { 0 or 2 or 5 => 1, 1 => 3, _ => 2 };
                check(tiles.OfType<TextBlock>().Count(t => t.Text == "↻ Series") == rows &&
                    book.Events.Count == 2 && book.Events.All(e => e.Title == "Series"),
                    "Grouping and the repeat marker stay in the view in layout " + layout);
                if (layout is 0 or 1 or 4 or 5)
                    check(tiles.OfType<System.Windows.Shapes.Ellipse>().Count(e =>
                        e.Width == 2.6 && e.Fill == Palette.Color("#2244CC")) == 1,
                        "Month shows the source color on the occurrence date only in layout " + layout);
            }
            state.Layout = 0;
            state.Privacy = true;
            var hidden = Children(Render().View).ToArray();
            check(!hidden.OfType<TextBlock>().Any(t => t.Text.Contains('↻') || t.Text.Contains("Series")) &&
                !hidden.OfType<System.Windows.Shapes.Ellipse>().Any(e => e.Width == 2.6),
                "Privacy removes the title, repeat marker and calendar dots");
            state.Privacy = false;
            book.ClearCalendarSnapshot();
            check(Render().Prompts.Single().Kind == SourceKind.ICloud, "Revoked display offers only the missing source");
        }
        finally { panel.Close(); }
    }

    internal static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var node in Children(child)) yield return node;
        }
    }
}
