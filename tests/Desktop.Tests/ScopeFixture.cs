using System.Windows.Controls;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;

// A control channel on test stdin drives only this synthetic host. No account pipe, provider or user storage.
internal static class ScopeFixture
{
    internal static void Run()
    {
        if (DesktopPipe.DemoScope == "Demo") throw new InvalidOperationException("Select an isolated fixture session");
        var day = new DateOnly(2031, 1, 2);
        var start = new DateTimeOffset(2031, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var now = DateTimeOffset.UtcNow;
        var book = new CalendarBook(false, day);
        var sources = new[] {
            new AccessSource("work", "Work", SourceKind.ICloud, true, now),
            new AccessSource("private", "Private", SourceKind.ICloud, false, now),
            new AccessSource("tasks", "Tasks", SourceKind.Outlook, true, now)
        };
        var scope = new AccountScope(() => sources);
        var window = new AccessWindow(scope);
        book.DisplayCalendarSnapshot([
            new("first", "Fixture event", start, start.AddHours(1), "work", "Work", Location: "Fixture room",
                Notes: "Fixture text", Zone: "UTC"),
            new("second", "Another event", start, start.AddHours(2), "private", "Private", Zone: "UTC")
        ], 0, day, day.AddDays(2));
        book.DisplayOutlookSnapshot("Tasks", [new("todo", "Fixture task", day, SourceId: "tasks")]);
        var service = new ReadService(book, scope: scope);
        var gate = new object();
        using var stop = new CancellationTokenSource();
        var server = new PipeHost(true, (request, _) =>
        {
            lock (gate) return Task.FromResult(service.Handle(request, false, false));
        });
        var running = Task.Run(() => server.ListenAsync(stop.Token));
        try
        {
            Console.WriteLine("ready");
            while (Console.ReadLine() is { } step)
            {
                if (step is not ("work" or "details" or "off")) throw new InvalidOperationException();
                lock (gate)
                {
                    if (step == "off") Click(window.Revoke);
                    else
                    {
                        ((CheckBox)window.Choices.Children[0]).IsChecked = true;
                        ((CheckBox)window.Choices.Children[2]).IsChecked = step == "details";
                        window.Notes.IsChecked = window.Location.IsChecked = step == "details";
                        Click(window.Apply);
                    }
                }
                Console.WriteLine("ok");
            }
        }
        finally
        {
            stop.Cancel();
            running.GetAwaiter().GetResult();
            window.Close();
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
}
