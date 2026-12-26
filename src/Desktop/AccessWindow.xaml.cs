using System.Windows.Controls;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class AccessWindow : Window
{
    private readonly AccountScope scope;
    internal event Action? Changed;

    internal AccessWindow(AccountScope scope)
    {
        this.scope = scope;
        InitializeComponent();
        FontFamily = WidgetFonts.Text;
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        Reload();
    }

    internal void Reload()
    {
        scope.Reconcile();
        Choices.Children.Clear();
        var choices = scope.Available;
        foreach (var source in choices)
        {
            var provider = source.Kind == SourceKind.ICloud ? "iCloud" : "Outlook";
            string name = $"{provider}  ›  {source.Name}";
            bool unique = choices.Count(c => c.Kind == source.Kind && c.Name == source.Name) == 1;
            var box = new CheckBox { Content = new TextBlock { Text = unique ? name : name + "（重名，请先区分）",
                TextWrapping = TextWrapping.Wrap }, Tag = source, Margin = new Thickness(0, 10, 0, 0),
                IsEnabled = unique, IsChecked = unique && scope.Granted.Any(g => g.Id == source.Id) };
            Choices.Children.Add(box);
        }
        Notes.IsChecked = scope.Notes;
        Location.IsChecked = scope.Locations;
        Apply.IsEnabled = choices.Count > 0;
        Revoke.IsEnabled = scope.Granted.Count > 0;
        Guide.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Status.Text = scope.Granted.Count == 0 ? "当前未授权" : $"已授权只读查询 · {scope.Granted.Count} 个来源";
    }

    private void ApplyClick(object sender, RoutedEventArgs e)
    {
        var chosen = Choices.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (AccessSource)c.Tag).ToArray();
        try
        {
            if (chosen.Length == 0) scope.Revoke();
            else scope.Grant(chosen, Notes.IsChecked == true, Location.IsChecked == true);
            Reload();
            Changed?.Invoke();
        }
        catch (ChangeRejected)
        {
            Reload();
            Status.Text = "来源已改变，请重新核对。";
        }
    }

    private void RevokeClick(object sender, RoutedEventArgs e)
    {
        scope.Revoke();
        Reload();
        Changed?.Invoke();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => Reload();
}
