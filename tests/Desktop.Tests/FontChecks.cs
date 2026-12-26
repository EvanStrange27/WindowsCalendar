using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;

internal static class FontChecks
{
    internal static void Run(Action<bool, string> check)
    {
        // No user font directory or actual panel settings are read by the default tests.
        var folder = Directory.CreateTempSubdirectory("CalendarFonts-");
        try
        {
            var catalog = new FontCatalog(folder.FullName);
            check(catalog.Find("Segoe UI") != null && catalog.Find("local:Missing") == null,
                "Only available font families are listed");
            var old = JsonSerializer.Deserialize<PanelState>("{}")!;
            check(old.Fonts == null, "Existing panels retain default typography");
            var unknown = new FontPreferences("local:Missing", "../#Unknown", "https://invalid.test/#Face", "local:Missing");
            WidgetFonts.Apply(unknown, catalog);
            check(WidgetFonts.Text.Source == WidgetFonts.DefaultText && WidgetFonts.Display.Source == WidgetFonts.DefaultDisplay
                && WidgetFonts.Numerals == null, "Missing names and custom paths fall back to built-in rendering");

            var book = new CalendarBook(true, new DateOnly(2031, 10, 1));
            using var updates = new UpdateCheck();
            var task = new TaskCard(book, old, () => { });
            var refreshes = 0;
            var window = new SettingsWindow(old, book, false, () => { }, () => { }, () => { }, () => { },
                () => { }, updates, default);
            window.BindFonts(catalog, () => { task.Render(); refreshes++; });
            window.FontOptions.IsExpanded = true;
            check(refreshes == 0 && window.DateFont.SelectedIndex == 0, "Opening font settings changes nothing");
            int ui = window.LatinFont.Items.IndexOf(catalog.Find("Segoe UI")!.Label);
            window.LatinFont.SelectedIndex = ui;
            window.DateFont.SelectedIndex = ui;
            check(refreshes == 2 && WidgetFonts.Numerals != null && WidgetFonts.Text.Source.StartsWith("Segoe UI,") &&
                task.FontFamily == WidgetFonts.Text && WidgetFonts.Display.Source.StartsWith("Segoe UI,"),
                "Selected font updates the existing task card, large text and date without restarting");
            var restored = JsonSerializer.Deserialize<PanelState>(JsonSerializer.Serialize(old))!;
            check(restored.Fonts == new FontPreferences(Latin: "Segoe UI", Numerals: "Segoe UI"),
                "Panel saves only the selected family keys");
            window.ResetFonts.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(refreshes == 3 && old.Fonts == null && WidgetFonts.Numerals == null &&
                task.FontFamily.Source == WidgetFonts.DefaultText, "Reset all fonts in one refresh");
            window.Close();
        }
        finally
        {
            WidgetFonts.Apply(null);
            folder.Delete();
        }
    }
}
