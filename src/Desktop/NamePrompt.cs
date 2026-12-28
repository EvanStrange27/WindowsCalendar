using System.Windows.Automation;
using System.Windows.Controls;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

// Used for list, section and folder names. The selected account always accompanies the name.
internal sealed class NamePrompt : Window
{
    internal readonly TextBox Input;
    internal readonly ComboBox Choices;
    internal string Value => Input.Text.Trim();

    internal NamePrompt(string title, string label, string current, string[]? options = null, int index = 0,
        int maxLength = 64, Func<string, bool>? validate = null)
    {
        Title = title;
        Width = 370;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = WidgetFonts.Text;
        FontSize = 14;
        Background = Palette.Color("#F2F2F7");
        Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/WindowsCalendar;component/ConnectionControls.xaml", UriKind.Relative) });
        var body = new StackPanel { Margin = new(22, 16, 22, 20) };
        Content = body;
        body.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap,
            Foreground = Palette.Color("#636366"), Margin = new(0, 8, 0, 10) });
        Choices = new ComboBox { ItemsSource = options, Margin = new(0, 0, 0, 10), Padding = new(8, 6, 8, 6),
            SelectedIndex = index, Visibility = options is { Length: > 1 } ? Visibility.Visible : Visibility.Collapsed };
        AutomationProperties.SetName(Choices, "账户");
        body.Children.Add(Choices);
        Input = new TextBox { Text = current, MaxLength = maxLength, FontSize = 16, BorderThickness = new(0), Padding = new(4) };
        AutomationProperties.SetName(Input, "名称");
        body.Children.Add(new Border { Child = Input, CornerRadius = new(11), Padding = new(8, 4, 8, 4), Background = System.Windows.Media.Brushes.White });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 18, 0, 0) };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 72 });
        var save = new Button { Content = "完成", MinWidth = 72, Margin = new(8, 0, 0, 0), IsDefault = true,
            Background = Palette.Color("#007AFF"), Foreground = System.Windows.Media.Brushes.White };
        buttons.Children.Add(save);
        body.Children.Add(buttons);
        void Validate() => save.IsEnabled = Value.Length > 0 && Value.Length <= maxLength &&
            !Input.Text.Any(char.IsControl) && (validate == null || validate(Value));
        Input.TextChanged += (_, _) => Validate();
        Validate();
        save.Click += (_, _) => DialogResult = true;
        Loaded += (_, _) => { Input.Focus(); Input.SelectAll(); };
    }
}
