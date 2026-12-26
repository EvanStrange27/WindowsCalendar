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
        if (args is ["--render-widgets"]) { WidgetChecks.Export(); return; }
        if (args.Length != 0) throw new ArgumentException("Unknown test mode");
        int checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            checks++;
        }

        var today = DateTime.Today;
        var fake = new FakeServer
        {
            ExpectedStart = SimpleEvent.Utc(today.AddDays(-30)),
            ExtraResources = [
                $"BEGIN:VEVENT\nDTSTART:{SimpleEvent.Utc(today)}\nDTEND:{SimpleEvent.Utc(today.AddHours(1))}\nEND:VEVENT"
            ]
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
        Check(window.Confirm.IsChecked == true, "Keep a verified default on refresh");

        Book(1).IsChecked = false;
        Check(display is null && window.Notice.Text.Contains("隐藏"), "Hide old snapshot immediately");
        fake.Queried.Clear();
        Proceed();
        Check(display is not null && fake.Queried.SetEquals([FakeServer.Home + "private/"]),
            "No report on hidden default");
        fake.Override = r => r.Method.Method == "REPORT" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
        Proceed();
        Check(display is null && window.Notice.Text.Contains("没有权限"), "Drop old data when report fails");
        fake.Override = null;
        Proceed();
        Check(display is not null, "Recover after a failed report");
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
        Check(fake.PutCount == 0, "Read-only desktop");
        window.Close();
        AgendaChecks.Run(Check);
        FontChecks.Run(Check);
        WidgetChecks.Run(Check);
        PlacementChecks.Run(Check);
        AccountWorkspaceChecks.Run(Check);
        Console.WriteLine($"Passed {checks} isolated WPF checks");
    }
}
