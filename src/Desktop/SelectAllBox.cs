using System.Windows.Controls;

namespace WindowsCalendar.Desktop;

// The list owns its selection. A partial selection always expands on the next click.
internal sealed class SelectAllBox : CheckBox
{
    public string? Caption { get; set; }
    internal event Action<bool>? SelectionRequested;

    public SelectAllBox() => UpdateSelection(0, 0);

    internal void UpdateSelection(int selected, int total)
    {
        IsEnabled = total > 0;
        IsChecked = selected == 0 ? false : selected == total ? true : null;
        string summary = total == 0 ? "全选" : $"{(IsChecked == true ? "取消全选" : "全选")}  {selected}/{total}";
        Content = Caption ?? summary;
        if (Caption != null) ToolTip = $"{Caption} · {summary}";
    }

    protected override void OnToggle() => ToggleSelection();

    internal void ToggleSelection()
    {
        if (IsEnabled) SelectionRequested?.Invoke(IsChecked != true);
    }
}
