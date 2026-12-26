global using System;
global using System.Linq;
global using System.Windows;
global using WindowsCalendar.Core;

namespace WindowsCalendar.Desktop;

internal sealed class App : Application
{
    [STAThread]
    private static int Main(string[] args)
    {
        var book = new CalendarBook(args.Contains("--demo"), DateOnly.FromDateTime(DateTime.Today));
        return new App().Run(new PanelWindow(book));
    }
}
