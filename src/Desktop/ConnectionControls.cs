using System.Windows.Automation;
using System.Windows.Controls;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal static class ConnectionControls
{
    internal static string Label(int number, string name) => $"账户 {number} · {name}";

    internal static CheckBox Row(object tag, string name, string? color, bool writable, bool selected)
    {
        string accent = color?.Length is 7 or 9 && color[0] == '#' && color[1..].All(Uri.IsHexDigit)
            ? color[..7] : "#007AFF";
        var row = new DockPanel { LastChildFill = true };
        var flag = new TextBlock { Text = writable ? "可写" : "只读", Foreground = Palette.Color("#8A8A8D"),
            FontSize = 13, Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(flag, Dock.Right);
        row.Children.Add(flag);
        row.Children.Add(new Border { Background = Palette.Color(accent), Width = 9, Height = 9,
            Margin = new(6, 0, 7, 0), CornerRadius = new(5), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center });
        // The custom checkbox template has no padding presenter. Give the entire hit target a height.
        var choice = new CheckBox { Content = row, Tag = tag, IsChecked = selected, MinHeight = 32,
            ToolTip = name, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(choice, name);
        return choice;
    }
}
