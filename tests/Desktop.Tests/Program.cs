global using System.Net.Http;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud;

// Drive the WPF controls on an STA without showing a window or starting the desktop host.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--scope-fixture"]) { ScopeFixture.Run(); return; }
        if (args is ["--render-reminders"]) { ReminderChecks.Export(); return; }
        if (args is ["--render-widgets"]) { WidgetChecks.Export(); return; }
        if (args is ["--render-holidays"])
        {
            var path = System.IO.Directory.CreateDirectory($"artifacts/holidays-{Guid.NewGuid():N}").FullName;
            Console.WriteLine(path);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            SubscriptionChecks.Holidays(path, (ok, message) => { if (!ok) throw new InvalidOperationException(message); }, path);
            return;
        }
        if (args.Length != 0) throw new ArgumentException("Unknown test mode");
        int checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            checks++;
        }

        var today = DateTime.Today;
        string Series(string rule) => $"""
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:meeting
            SUMMARY:Fixture series
            DESCRIPTION:Private fixture note
            DTSTART:{SimpleEvent.Utc(today.AddDays(1).AddHours(8))}
            DTEND:{SimpleEvent.Utc(today.AddDays(1).AddHours(9))}
            RRULE:{rule}
            END:VEVENT
            END:VCALENDAR
            """;
        var fake = new FakeServer
        {
            ExpectedStart = SimpleEvent.Utc(today.AddDays(-30)),
            OriginalSeries = Series("FREQ=MINUTELY"),
            ExtraResources = Enumerable.Range(0, 6).Select(day => $"""
                BEGIN:VCALENDAR
                BEGIN:VEVENT
                UID:one-time-{day}
                SUMMARY:Fixture appointment
                DTSTART:{SimpleEvent.Utc(today.AddDays(day).AddHours(10))}
                DTEND:{SimpleEvent.Utc(today.AddDays(day).AddHours(11))}
                END:VEVENT
                END:VCALENDAR
                """).ToArray()
        };
        CalendarSnapshot? display = new([], 0);
        DateOnly from = default, until = default;
        var window = new ICloudWindow((data, start, end) => (display, from, until) = (data, start, end),
            () => display = null, (user, password, region) => new ICloudClient(user, password, region, fake));
        CheckBox Book(int index) => (CheckBox)window.Books.Children[index];
        void Proceed()
        {
            window.Proceed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!window.Proceed.IsEnabled && DateTime.UtcNow < timeout)
                window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            if (!window.Proceed.IsEnabled) throw new TimeoutException("Fixture did not finish");
        }

        window.Account.Text = "fixture";
        window.Secret.Password = "fixture-only";
        Proceed();
        Check(display is null && window.Books.Children.Count == 3, "A new connection clears old data");
        Check(window.Account.Text.Length == 0 && window.Secret.Password.Length == 0, "Clear credential inputs");
        Check(window.DefaultBook.SelectedIndex == 1 && window.Confirm.IsChecked == false, "Suggest without binding");
        Book(0).IsChecked = Book(1).IsChecked = true;
        window.Confirm.IsChecked = true;
        Proceed();
        Check(display?.Events.Select(e => e.Calendar.Id).Distinct().Count() == 2, "Both selected calendars");
        Check(from == DateOnly.FromDateTime(today.AddDays(-30)) && until == from.AddDays(211), "Read range");
        Check(window.Notice.Text.Contains("重复或多实例 1") && !window.Notice.Text.Contains("已取消"),
            "Only display nonzero reasons");
        Check(window.SkipDetails.Visibility == Visibility.Visible && !window.SkipDetails.IsExpanded &&
            window.SkippedRows.Items.Count == 1 &&
            window.SkippedRows.Items[0] is CalendarSkipDetail { Title: "Fixture series", CalendarName: "生活",
                Reason: SkipReason.Recurrence, Explanation.Length: > 0 } &&
            !window.Notice.Text.Contains("Fixture series"), "Skipped titles are confined to the collapsed details");
        window.SkipDetails.IsExpanded = true;
        var content = (FrameworkElement)window.Content;
        var small = new Size(374, 440);
        content.Measure(small);
        content.Arrange(new Rect(small));
        content.UpdateLayout();
        var lines = WidgetChecks.Children(window.SkippedRows).OfType<TextBlock>()
            .Select(t => new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text).ToArray();
        Check(lines.Any(line => line.Contains("生活") && line.Contains("Fixture series")) &&
            lines.Contains(display!.SkipDetails.Single().Explanation) && !lines.Any(line => line.Contains("Private fixture note")),
            "Expanded details render calendar, event title and cause without notes");
        Check(window.SkipScroll.ViewportHeight > 30 && window.Choices.ViewportHeight > 30 &&
            window.Proceed.ActualHeight > 20, "Skip details leave room to select calendars and refresh");
        Check(window.Confirm.IsChecked == true, "Keep a verified default on refresh");

        Book(1).IsChecked = false;
        Check(display is null && window.Notice.Text.Contains("隐藏"), "Hide old snapshot immediately");
        Check(window.SkipDetails.Visibility == Visibility.Collapsed && !window.SkipDetails.IsExpanded &&
            window.SkippedRows.Items.Count == 0, "A visibility change removes skipped titles immediately");
        fake.Queried.Clear();
        Proceed();
        Check(display is not null && fake.Queried.SetEquals([FakeServer.Home + "private/"]),
            "No report on hidden default");
        fake.Override = r => r.Method.Method == "REPORT" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
        Proceed();
        Check(display is null && window.Notice.Text.Contains("没有权限") && window.SkippedRows.Items.Count == 0,
            "Drop old data including skipped titles when report fails");
        fake.Override = null;
        fake.OriginalSeries = Series("FREQ=DAILY;INTERVAL=10;COUNT=18");
        fake.QueryTag = "\"supported\"";
        Proceed();
        Check(display?.Events.Count == 24 && display.Events.Count(e => e.Recurring && e.Title == "Fixture series") == 18 &&
            window.Notice.Text.Contains("24 条日程（普通日程 6 条，重复日程 18 次）") &&
            window.Notice.Text.Contains("跳过 0 项") && window.SkipDetails.Visibility == Visibility.Collapsed,
            "Recovered read separates normal events from occurrences without duplicating the master");
        Book(0).IsChecked = false;
        int sent = fake.Sent;
        Check(display is null, "Hiding all calendars clears the panel");
        Proceed();
        Check(fake.Sent == sent, "No remote calls for empty selection");
        Book(0).IsChecked = true;
        Proceed();
        fake.WorkId = "replacement";
        fake.Queried.Clear();
        Proceed();
        Check(window.Confirm.IsChecked == false && window.DefaultBook.SelectedItem == null &&
            window.Notice.Text.Contains("已失效"),
            "Never bind a replacement by name");
        Check(display is not null && fake.Queried.SetEquals([FakeServer.Home + "private/"]),
            "Losing the hidden target does not block visible calendars");
        window.DefaultBook.SelectedIndex = 0;
        window.Confirm.IsChecked = true;
        Book(1).IsChecked = true;
        Proceed();
        fake.WorkId = "another";
        fake.Queried.Clear();
        Proceed();
        Check(display is null && window.Confirm.IsChecked == true && window.DefaultBook.SelectedIndex == 0,
            "Clear disappeared selection without dropping a different verified default");
        Check(!fake.Queried.Any() && Book(1).IsChecked == false, "No report with changed visible identities");
        fake.OriginalSeries = Series("FREQ=MINUTELY");
        fake.QueryTag = "\"unsupported\"";
        Proceed();
        Check(window.SkippedRows.Items.Count == 1, "A new skipped item appears only after a fresh read");
        Check(fake.PutCount == 0, "Read-only desktop");
        window.Close();
        Check(window.SkippedRows.Items.Count == 0, "Closing the picker on privacy or pause drops skipped titles");
        AgendaChecks.Run(Check);
        FontChecks.Run(Check);
        WidgetChecks.Run(Check);
        PlacementChecks.Run(Check);
        AccountWorkspaceChecks.Run(Check);
        ReminderChecks.Run(Check);
        Console.WriteLine($"Passed {checks} isolated WPF checks");
    }
}
