using System.Windows.Controls;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed class AppMenu : ContextMenu
{
    private static readonly ResourceDictionary design = new()
    {
        Source = new Uri("/WindowsCalendar;component/MenuControls.xaml", UriKind.Relative)
    };

    internal AppMenu() => Apply(this);

    internal static void Apply(ContextMenu menu)
    {
        if (!menu.Resources.MergedDictionaries.Contains(design)) menu.Resources.MergedDictionaries.Add(design);
        menu.Style = (Style)design[typeof(ContextMenu)];
        menu.FontFamily = WidgetFonts.Text;
        menu.MaxHeight = Math.Max(200, SystemParameters.WorkArea.Height - 24);
    }

    internal static void IncludeSystemMenus() =>
        EventManager.RegisterClassHandler(typeof(ContextMenu), OpenedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is ContextMenu menu && menu.Style != design[typeof(ContextMenu)]) Apply(menu);
        }));

    internal static readonly FontFamily Symbols = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    internal static TextBlock Symbol(string glyph, double size = 16) => new()
    {
        Text = glyph, FontFamily = Symbols, FontSize = size, VerticalAlignment = VerticalAlignment.Center
    };

    internal MenuItem Add(string label, string? icon = null, Action? run = null, bool enabled = true, bool destructive = false)
    {
        var item = new MenuItem { Header = label, IsEnabled = enabled, Icon = icon == null ? null : Symbol(icon) };
        if (destructive) item.Foreground = Palette.Color("#FF3B30");
        if (run != null) item.Click += (_, args) => { args.Handled = true; run(); };
        Items.Add(item);
        return item;
    }

    internal MenuItem HeaderRow(FrameworkElement content)
    {
        var row = new MenuItem { Header = content, Style = (Style)design["MenuHeader"] };
        Items.Add(row);
        return row;
    }

    internal void Divide() => Items.Add(new Separator());
}
