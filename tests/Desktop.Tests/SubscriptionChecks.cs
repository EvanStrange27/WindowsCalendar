using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud;

internal static class SubscriptionChecks
{
    internal sealed class Feeds : HttpMessageHandler
    {
        internal int Calls;
        internal bool FailFirst;
        internal bool Rich;
        internal TaskCompletionSource<HttpResponseMessage>? Hold;
        internal string Title = "Gallery";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri?.Scheme != "https")
                throw new InvalidOperationException("Expected a read-only HTTPS request");
            Calls++;
            if (Hold != null) return Hold.Task;
            if (request.RequestUri.Host == "calendars.icloud.com")
            {
                var day = FixtureDay;
                var sample = request.RequestUri.AbsolutePath.EndsWith("cn_zh.ics", StringComparison.Ordinal) ? $"""
                    BEGIN:VEVENT
                    UID:days-off
                    SUMMARY:示例假期
                    DTSTART;VALUE=DATE:{day:yyyyMMdd}
                    DTEND;VALUE=DATE:{day.AddDays(3):yyyyMMdd}
                    X-APPLE-SPECIAL-DAY:WORK-HOLIDAY
                    END:VEVENT
                    BEGIN:VEVENT
                    UID:makeup
                    SUMMARY:示例补班
                    DTSTART;VALUE=DATE:{day.AddDays(3):yyyyMMdd}
                    X-APPLE-SPECIAL-DAY:ALTERNATE-WORKDAY
                    END:VEVENT
                    BEGIN:VEVENT
                    UID:term
                    SUMMARY:小满
                    DTSTART;VALUE=DATE:{day.AddDays(10):yyyyMMdd}
                    END:VEVENT
                    """ : $"""
                    BEGIN:VEVENT
                    UID:holiday
                    SUMMARY:Example Day
                    DTSTART;VALUE=DATE:{day:yyyyMMdd}
                    END:VEVENT
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"BEGIN:VCALENDAR\nVERSION:2.0\n{sample}\nEND:VCALENDAR")
                });
            }
            var first = request.RequestUri.AbsolutePath == "/a.ics";
            if (FailFirst && first) throw new HttpRequestException(request.RequestUri.AbsoluteUri);
            var start = DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(9);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    BEGIN:VCALENDAR
                    VERSION:2.0
                    BEGIN:VEVENT
                    UID:rotation
                    SUMMARY:{(first ? Title : "Studio")}
                    DTSTART:{SimpleEvent.Utc(start)}
                    DTEND:{SimpleEvent.Utc(start.AddHours(1))}
                    RRULE:FREQ=DAILY;COUNT=2
                    {(Rich ? "LOCATION:Annex\\nEast\r\nURL:https://example.org/info\r\nDESCRIPTION:" + new string('x', 4300) +
                        "\r\nATTACH;FMTTYPE=text/plain;FILENAME=a.txt;VALUE=BINARY;ENCODING=BASE64:SGk=\r\n" +
                        "ATTACH;FILENAME=b.txt:https://example.org/external" : "")}
                    END:VEVENT
                    END:VCALENDAR
                    """)
            });
        }
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static void Run(string directory, Action<bool, string> check)
    {
        const string first = "webcal://fixture.example/a.ics?key=fixture-secret";
        const string second = "https://fixture.example/b.ics";
        var saved = new SavedConnections(directory);
        var day = DateOnly.FromDateTime(DateTime.Today);
        var book = new CalendarBook(false, day);
        using var feeds = new Feeds();
        TaskCompletionSource<bool>? undo = null;
        SubscriptionManager Start()
        {
            var manager = new SubscriptionManager(saved, book, (name, url) => new IcsSubscription(name, url, feeds))
            { Undo = (_, _) => undo?.Task ?? Task.FromResult(true) };
            var startup = manager.SetActiveAsync(true);
            Pump(manager);
            startup.GetAwaiter().GetResult();
            return manager;
        }
        static void Pump(SubscriptionManager manager)
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (manager.Busy && DateTime.UtcNow < limit)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (manager.Busy) throw new TimeoutException("Subscription fixture");
        }
        static void Layout(SubscriptionsWindow window)
        {
            var content = (FrameworkElement)window.Content;
            var size = new Size(338, 318);
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
        }
        static void Click(ButtonBase control) => control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        using (var manager = Start())
        {
            var window = new SubscriptionsWindow(manager);
            void Add(string name, string address)
            {
                window.FeedName.Text = name;
                window.FeedAddress.Password = address;
                Click(window.Add);
                check(window.FeedAddress.Password == "", "Clear the private URL immediately");
                Pump(manager);
                Layout(window);
            }
            check(!window.Add.IsEnabled && !window.RefreshAll.IsEnabled && !window.SelectAllSubscriptions.IsEnabled &&
                feeds.Calls == 0,
                "Empty subscription list does not make requests");
            Add("Gallery", "http://fixture.example/fixture-secret");
            check(manager.Rows.Count == 0 && feeds.Calls == 0 && !window.Notice.Text.Contains("fixture-secret"),
                "Invalid link is rejected without disclosing it");
            Add("Gallery", first);
            check(book.Events.Count == 2 && book.Events.All(e => e.Recurring && e.SeriesId == "rotation") &&
                book.CoverageOn(day) == CalendarCoverage.Complete && window.FeedName.Text == "",
                "An ICS feed contributes occurrences without an iCloud connection");
            Add("Duplicate", first.Replace("webcal:", "https:"));
            check(feeds.Calls == 1 && manager.Rows.Count == 1, "The same feed cannot be added through another scheme");
            window.DefaultProxy.IsChecked = true;
            Layout(window);
            check(window.DefaultProxyDns.IsChecked == true && window.DefaultProxyDns.ActualWidth > 0,
                "Selecting the system proxy for new subscriptions offers name routing");
            Add("Studio", second);
            check(manager.Rows[0] is { UseSystemProxy: false, ResolveAtProxy: false } &&
                manager.Rows[1] is { UseSystemProxy: true, ResolveAtProxy: true },
                "Only the new link uses proxy DNS");
            check(window.SelectAllSubscriptions.IsEnabled && window.SelectAllSubscriptions.IsChecked == true,
                "The group reflects all newly enabled subscriptions");
            check(manager.Rows.Count == 2 && book.Events.Select(e => e.SourceId).Distinct().Count() == 2 &&
                window.Scroll.ScrollableHeight > 0 && window.RefreshAll.ActualHeight > 20 &&
                window.FeedAddress.ActualWidth > 120, "Distinct feeds fit a small window with scrolling");
            check(File.ReadAllBytes(Directory.GetFiles(directory, "subscriptions.*").Single()).AsSpan()
                .IndexOf("fixture-secret"u8) < 0 && saved.LoadSubscriptions().Length == 2, "Encrypted subscription links");
            var start = DateTimeOffset.Now;
            book.DisplayCalendarSnapshot([new("id", "Cloud", start, start.AddHours(1), "cloud", "Work")], 0,
                day, day.AddDays(3));
            feeds.FailFirst = true;
            Click(window.RefreshAll);
            Pump(manager);
            Layout(window);
            check(feeds.Calls == 4 && book.Events.Count == 5 && book.SubscriptionsPartial &&
                manager.Rows[0].Status.Contains("副本") && !manager.Rows[1].Status.Contains("副本") &&
                !WidgetChecks.Children((FrameworkElement)window.Content).OfType<TextBlock>()
                    .Any(t => t.Text.Contains("fixture-secret")),
                "One failed feed retains its snapshot and keeps the secret out of error messages");
            var box = WidgetChecks.Children(window.Feeds).OfType<CheckBox>().First();
            box.IsChecked = false;
            Click(box);
            Pump(manager);
            check(!saved.LoadSubscriptions()[0].Enabled && !book.SubscriptionsPartial && book.Events.Count == 3 &&
                book.Events.All(e => e.Title != "Gallery"), "Hide only the chosen feed without a network request");
            check(window.SelectAllSubscriptions.IsChecked == null, "Individual changes update the mixed state");
            window.Close();
            check(book.Events.Count == 3 && feeds.Calls == 4, "Closing the subscriptions window keeps visible feeds");
        }
        check(book.Events.Single().Title == "Cloud" && book.SubscriptionsReadAt == null,
            "Suspending subscriptions keeps iCloud independent");
        feeds.FailFirst = false;
        using var restored = Start();
        var picker = new SubscriptionsWindow(restored);
        Layout(picker);
        check(feeds.Calls == 5 && book.Events.Count == 3 && !restored.Rows[0].Enabled,
            "Restart skips hidden feeds and restores enabled ones");
        check(restored.Rows[1] is { UseSystemProxy: true, ResolveAtProxy: true } &&
            picker.DefaultProxy.IsChecked == false, "Saved DNS choice survives without changing new feed defaults");
        check(picker.SelectAllSubscriptions.IsChecked == null, "Mixed subscription selection survives restart");
        feeds.Title = "Revised";
        void ToggleAll()
        {
            picker.SelectAllSubscriptions.ToggleSelection();
            Pump(restored);
            Layout(picker);
        }
        var initial = saved.LoadSubscriptions();
        using (File.Open(Directory.GetFiles(directory, "subscriptions.*").Single(), FileMode.Open, FileAccess.Read, FileShare.None))
            ToggleAll();
        check(feeds.Calls == 5 && picker.SelectAllSubscriptions.IsChecked == null &&
            saved.LoadSubscriptions().SequenceEqual(initial) && book.Events.Count == 3 && picker.Notice.Text.Contains("保存"),
            "A blocked batch save leaves the live selection, saved settings and caches untouched");
        int blockedWhileReading = 0;
        restored.Changed += () =>
        {
            if (restored.Busy && !picker.SelectAllSubscriptions.IsEnabled) blockedWhileReading++;
        };
        picker.FeedName.Text = "Draft";
        ToggleAll();
        check(feeds.Calls == 6 && blockedWhileReading == 0 && book.Events.Count(e => e.Title == "Revised") == 2 &&
            saved.LoadSubscriptions().SequenceEqual(initial.Select(x => x with { Enabled = true })) &&
            picker.SelectAllSubscriptions.IsChecked == true, "Select all reads only newly visible feeds in one batch");
        ToggleAll();
        check(feeds.Calls == 6 && blockedWhileReading == 0 && picker.SelectAllSubscriptions.IsChecked == false &&
            !picker.RefreshAll.IsEnabled && saved.LoadSubscriptions().All(s => !s.Enabled) &&
            book.Events.Single().Title == "Cloud", "Clear all pauses every feed without affecting iCloud or making requests");
        ToggleAll();
        check(feeds.Calls == 8 && blockedWhileReading == 0 && book.Events.Count == 5 && picker.FeedName.Text == "Draft" &&
            picker.SelectAllSubscriptions.IsChecked == true, "One batch restores all feeds and preserves form inputs");
        void ToggleFirst(bool enabled)
        {
            var box = WidgetChecks.Children(picker.Feeds).OfType<CheckBox>().First();
            box.IsChecked = enabled;
            Click(box);
            Pump(restored);
            Layout(picker);
        }
        ToggleFirst(false);
        feeds.Title = "Latest";
        ToggleFirst(true);
        check(feeds.Calls == 9 && book.Events.Count(e => e.Title == "Latest") == 2 &&
            picker.SelectAllSubscriptions.IsChecked == true, "Showing a single hidden feed pulls the current version");
        void Remove() => Click(WidgetChecks.Children(picker.Feeds).OfType<Button>().First(b => b.Content as string == "移除"));
        undo = new();
        Remove();
        check(picker.SelectAllSubscriptions.IsEnabled && restored.Rows.Count == 1 && book.Events.Count == 3,
            "Subscription removal is immediate with the rest of the page still usable");
        undo.SetResult(false);
        undo = null;
        Pump(restored);
        Layout(picker);
        check(restored.Rows.Count == 2 && restored.Rows[0].Name == "Gallery" && book.Events.Count == 5 &&
            feeds.Calls == 9, "Tray undo restores the removed row in place and reuses its snapshot");
        Remove();
        Layout(picker);
        check(saved.LoadSubscriptions().Single().Url == second && book.Events.Count == 3,
            "Removing a single subscription drops only its projection");
        Remove();
        check(saved.LoadSubscriptions().Length == 0 && book.Events.Single().Title == "Cloud" && feeds.Calls == 9 &&
            !picker.SelectAllSubscriptions.IsEnabled,
            "Removing all subscriptions leaves iCloud intact and never contacts providers");
        feeds.Hold = new();
        var adding = restored.AddAsync("迟到的副本", first);
        var again = restored.RefreshAsync();
        Layout(picker);
        check(!adding.IsCompleted && !again.IsCompleted && restored.Rows.Count == 1 && picker.Inputs.IsEnabled &&
            picker.SelectAllSubscriptions.IsEnabled && saved.LoadSubscriptions().Length == 1 && feeds.Calls == 10,
            "Adding a slow subscription inserts its local row at once and coalesces overlapping manual reads");
        Remove();
        feeds.Hold.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("BEGIN:VCALENDAR\nVERSION:2.0\nEND:VCALENDAR") });
        feeds.Hold = null;
        Pump(restored);
        check(restored.Rows.Count == 0 && saved.LoadSubscriptions().Length == 0 && book.Events.Single().Title == "Cloud",
            "A late read cannot undo removal or restore a private URL");
        picker.Close();
        var legacy = System.Text.Json.JsonSerializer.Deserialize<SavedSubscription>(
            """{"Name":"Gallery","Url":"https://fixture.example/a.ics","Enabled":true}""")!;
        var storage = new SavedConnections(Path.Combine(directory, "intervals"));
        storage.SaveSubscriptions([legacy, new("Studio", second, true)]);
        var clock = new TestClock();
        using var isolated = new Feeds();
        using var scheduled = new SubscriptionManager(storage, new CalendarBook(false, day),
            (name, url) => new IcsSubscription(name, url, isolated), clock);
        void Complete(System.Threading.Tasks.Task task)
        {
            Pump(scheduled);
            task.GetAwaiter().GetResult();
        }
        Complete(scheduled.SetActiveAsync(true));
        var schedule = new SubscriptionsWindow(scheduled);
        Layout(schedule);
        var periods = WidgetChecks.Children(schedule.Feeds).OfType<ComboBox>().ToArray();
        check(isolated.Calls == 2 && periods.Length == 2 && periods.All(p => p.SelectedValue is 24),
            "Both pre-interval and new subscriptions default to one day");
        periods[0].SelectedValue = 1;
        Pump(scheduled);
        Layout(schedule);
        check(isolated.Calls == 2 && storage.LoadSubscriptions().Select(f => f.RefreshHours).SequenceEqual([1, 24]),
            "A single period selector persists independently without an early fetch");
        schedule.Close();
        var id = scheduled.Rows[0].Id;
        Complete(scheduled.SetIntervalAsync(id, 0));
        clock.Now = clock.Now.AddMinutes(59);
        Complete(scheduled.RefreshDueAsync());
        check(isolated.Calls == 2 && scheduled.Rows[0].RefreshHours == 1, "Idle ticks and invalid intervals have no effect");
        clock.Now = clock.Now.AddMinutes(1);
        isolated.FailFirst = true;
        Complete(scheduled.RefreshDueAsync());
        Complete(scheduled.RefreshDueAsync());
        check(isolated.Calls == 3 && scheduled.Rows[0].Status.Contains("副本"),
            "Hourly failure keeps the snapshot and waits another interval");
        isolated.FailFirst = false;
        clock.Now = clock.Now.AddHours(23);
        Complete(scheduled.RefreshDueAsync());
        check(isolated.Calls == 5 && !scheduled.Rows[0].Status.Contains("副本"),
            "Daily and hourly feeds refresh exactly once when resuming after a pause");
        Complete(scheduled.SetEnabledAsync(id, false));
        clock.Now = clock.Now.AddHours(2);
        Complete(scheduled.RefreshDueAsync());
        check(isolated.Calls == 5, "Hidden subscriptions remain paused");
        Complete(scheduled.SetIntervalAsync(scheduled.Rows[1].Id, 2));
        check(isolated.Calls == 6, "Shortening an overdue feed refreshes only that feed");
        Complete(scheduled.RefreshAsync());
        check(isolated.Calls == 7, "Manual refresh ignores the timer");
        Complete(scheduled.SetActiveAsync(false));
        Complete(scheduled.SetActiveAsync(true));
        check(isolated.Calls == 8 && scheduled.Rows.Select(r => r.RefreshHours).SequenceEqual([1, 2]),
            "Saved intervals survive a restart and enabled feeds rebuild their memory cache");
        Holidays(Path.Combine(directory, "holidays"), check);
    }

    private static DateTime FixtureDay => new(DateTime.Today.Year, DateTime.Today.Month, 11);

    internal static void Holidays(string directory, Action<bool, string> check, string? export = null)
    {
        var store = new SavedConnections(directory);
        var day = FixtureDay;
        var book = new CalendarBook(false, DateOnly.FromDateTime(day));
        using var feeds = new Feeds();
        using var manager = new SubscriptionManager(store, book, (name, url) => new IcsSubscription(name, url, feeds));
        manager.SetActiveAsync(true).GetAwaiter().GetResult();
        var window = new SubscriptionsWindow(manager);
        var content = (FrameworkElement)window.Content;
        void Layout()
        {
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (manager.Busy && DateTime.UtcNow < limit)
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (manager.Busy) throw new TimeoutException("Holiday fixture");
            var size = new Size(480, 606);
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
        }
        void Click(ButtonBase button)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Layout();
        }
        Button Favorite(int i) => WidgetChecks.Children(window.Favorites).OfType<Button>().ElementAt(i);
        void Export(FrameworkElement view, string name)
        {
            if (export == null) return;
            var size = view.RenderSize;
            var pixels = new RenderTargetBitmap((int)size.Width * 2, (int)size.Height * 2, 192, 192, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
                drawing.DrawRectangle(new VisualBrush(view), null, new Rect(size));
            pixels.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(pixels));
            using var output = File.Create(Path.Combine(export, name + ".png"));
            png.Save(output);
        }
        Layout();
        Click(window.More);
        check(feeds.Calls == 0 && WidgetChecks.Children(window.Regions).OfType<Button>().Count() ==
            AppleHolidayCalendar.Catalog.Count - 2, "Browse the catalog without contacting Apple");
        Click(Favorite(0));
        Click(Favorite(1));
        check(feeds.Calls == 2 && !Favorite(0).IsEnabled && !Favorite(1).IsEnabled && book.Events.Count == 4 &&
            manager.Rows[0].Mainland && manager.Rows[1].Holidays?.Code == "us_en", "Subscribe to two regions with one click each");
        Export(content, "subscriptions");
        var id = manager.Rows[0].Id;
        var state = new PanelState { Theme = ThemePreference.Light };
        var panel = new PanelWindow(book, state, () => { }, false);
        try
        {
            DependencyObject[] Render()
            {
                panel.RenderAt(day);
                var view = (Viewbox)panel.Content;
                panel.Content = null;
                view.Measure(panel.LogicalSize);
                view.Arrange(new Rect(panel.LogicalSize));
                view.UpdateLayout();
                if (!state.Privacy) Export((FrameworkElement)((Canvas)view.Child).Children[0], state.Theme.ToString());
                return WidgetChecks.Children(view).ToArray();
            }
            foreach (var theme in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                state.Theme = theme;
                var nodes = Render();
                var allMarks = nodes.OfType<TextBlock>().Where(t => t.Text is "休" or "班").ToArray();
                var marks = allMarks.Where(t => t.Parent is Grid).ToArray();
                check(marks.Select(t => t.Text).SequenceEqual(["休", "休", "休", "班"]) &&
                    nodes.OfType<Button>().Any(b => AutomationProperties.GetName(b).Contains("补班日") &&
                        AutomationProperties.GetName(b).Contains("示例补班")), "Multi-day marks end before the first workday " + theme);
                check(allMarks.Count(t => t.Text == "休" && t.Parent is StackPanel) >= 2,
                    "Large date and summary show the same holiday as the month " + theme);
                check(marks.All(m => m.ActualWidth > 0 && m.ActualHeight > 0 &&
                    m.TransformToAncestor((Grid)m.Parent).Transform(new Point()).X >= 13),
                    "Marks use the right edge without covering the date " + theme);
            }
            state.Privacy = true;
            check(!Render().OfType<TextBlock>().Any(t => t.Text is "休" or "班" || t.Text.Contains("示例")),
                "Privacy hides holiday markers and names");
        }
        finally { panel.Close(); }

        var terms = WidgetChecks.Children(window.Feeds).OfType<CheckBox>().First(c => c.Content as string == "显示节气");
        terms.IsChecked = false;
        Click(terms);
        var menu = window.ColorMenu(manager.Rows[0], SubscriptionColor.Calendar);
        menu.Items.OfType<MenuItem>().Single(i => i.Header as string == "紫色").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        manager.SetColorAsync(id, SubscriptionColor.DayOff, "#417842").GetAwaiter().GetResult();
        manager.SetColorAsync(id, SubscriptionColor.Workday, "#4B75C4").GetAwaiter().GetResult();
        check(feeds.Calls == 2 && book.Events.Count == 3 && book.Events.All(e => e.Holiday != HolidayKind.SolarTerm) &&
            book.Events.Single(e => e.Holiday == HolidayKind.DayOff) is { Accent: "#AF52DE", DayMarkColor: "#417842" } &&
            book.Events.Single(e => e.Holiday == HolidayKind.Workday).DayMarkColor == "#4B75C4" &&
            book.Events.Single(e => e.Title == "Example Day").Accent == "#007AFF", "Change colors and terms locally by feed");
        using (File.Open(Directory.GetFiles(directory, "subscriptions.*.dpapi").Single(), FileMode.Open, FileAccess.Read, FileShare.None))
            manager.SetColorAsync(id, SubscriptionColor.Calendar, "#123456").GetAwaiter().GetResult();
        check(manager.Rows[0].Color == "#AF52DE" && window.Notice.Text.Contains("保存"), "Failed color save preserves projection");
        manager.SetEnabledAsync(id, false).GetAwaiter().GetResult();
        Layout();
        check(Favorite(0).IsEnabled && book.Events.Single().Title == "Example Day", "Hiding removes day marks immediately");
        var proxy = WidgetChecks.Children(window.Feeds).OfType<CheckBox>().First(c => c.Content as string == "系统代理");
        check(proxy.IsChecked == false && window.DefaultProxy.IsChecked == false, "New and saved feeds default to direct");
        proxy.IsChecked = true;
        Click(proxy);
        Layout();
        check(manager.Rows[0] is { UseSystemProxy: true, ResolveAtProxy: false } &&
            !manager.Rows[1].UseSystemProxy && feeds.Calls == 2,
            "Change a hidden feed's proxy without pulling or changing another feed");
        CheckBox ProxyDns() => WidgetChecks.Children(window.Feeds).OfType<CheckBox>()
            .First(c => c.Content as string == "由代理解析域名");
        var dns = ProxyDns();
        check(dns.IsChecked == false && dns.Visibility == Visibility.Visible, "A saved feed keeps local DNS until selected");
        dns.IsChecked = true;
        Click(dns);
        check(manager.Rows[0].ResolveAtProxy && !manager.Rows[1].ResolveAtProxy && feeds.Calls == 2,
            "Changing DNS for a hidden feed does not trigger a read");
        Click(Favorite(0));
        check(feeds.Calls == 3 && manager.Rows.Count == 2, "Re-enable a hidden preset without adding a duplicate");
        dns = ProxyDns();
        dns.IsChecked = false;
        Click(dns);
        check(feeds.Calls == 4 && manager.Rows[0] is { UseSystemProxy: true, ResolveAtProxy: false },
            "Switching an enabled subscription back to IP routing refreshes just that feed");
        window.Close();
        manager.SetActiveAsync(false).GetAwaiter().GetResult();
        var reload = manager.SetActiveAsync(true);
        Layout();
        reload.GetAwaiter().GetResult();
        check(manager.Rows[0] is { UseSystemProxy: true, ResolveAtProxy: false, Color: "#AF52DE", ShowSolarTerms: false,
                DayOffColor: "#417842", WorkdayColor: "#4B75C4" } &&
            book.Events.Count == 3 && !book.SubscriptionsPartial, "Encrypted holiday preferences survive restarting the reader");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<SavedSubscription>(
            """{"Name":"Fixture","Url":"https://feed.example/calendar.ics","Enabled":true,"UseSystemProxy":true}""");
        check(legacy is { UseSystemProxy: true, ResolveAtProxy: false }, "Old proxy subscriptions never silently delegate DNS");
        manager.SetActiveAsync(false).GetAwaiter().GetResult();
        store.SaveSubscriptions([new("手动订阅", AppleHolidayCalendar.Catalog[0].Url.Replace("https:", "webcal:"), false)]);
        manager.SetActiveAsync(true).GetAwaiter().GetResult();
        var show = manager.SubscribeAsync(AppleHolidayCalendar.Catalog[0]);
        Layout();
        show.GetAwaiter().GetResult();
        check(manager.Rows.Single() is { Mainland: true, Enabled: true, Name: "手动订阅", ShowSolarTerms: true } &&
            book.Events.Count == 3, "Preserve an existing manual subscription to the same Apple URL");
    }
}
