using System.Windows.Controls;

namespace WindowsCalendar.Desktop;

internal partial class AccessWindow : Window
{
    private readonly AccountPermissions permissions;
    internal bool Suspended { get; }
    internal event Action? Changed;

    internal AccessWindow(AccountPermissions permissions, bool suspended = false)
    {
        this.permissions = permissions;
        Suspended = suspended;
        InitializeComponent();
        if (Suspended)
        {
            Options.Visibility = Approvals.Visibility = Refresh.Visibility = Apply.Visibility =
                Lifetime.Visibility = Visibility.Collapsed;
            Apply.IsEnabled = false;
            Notice.Text = "暂停或隐私模式下不会共享内容。撤销全部会清除本机保存的所有自动化授权。";
        }
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        Reload();
    }

    // A second provider can finish connecting while the dialog is open. Keep
    // in-progress choices across ordinary scans, but never display a stale target.
    internal void RefreshSources()
    {
        if (Suspended) return;
        static object Target(AccessSource s) => (s.Id, s.Kind, s.Name, s.DisplayName, s.IsDefault, s.CanWrite, s.HasDuplicateName);
        var shown = Choices.Children.OfType<CheckBox>().Select(box => Target((AccessSource)box.Tag));
        if (!shown.SequenceEqual(permissions.Scope.Available.Select(Target))) Reload();
    }

    internal void Reload()
    {
        if (Suspended)
        {
            Revoke.IsEnabled = permissions.CanRevoke;
            Status.Text = permissions.Problem ?? (Revoke.IsEnabled ? "共享已暂停" : "当前未授权");
            return;
        }
        var scope = permissions.Scope;
        scope.Reconcile();
        Choices.Children.Clear();
        WriteChoices.Children.Clear();
        var choices = scope.Available;
        var grantable = scope.Grantable;
        var granted = scope.Granted.Select(s => s.Id).ToHashSet();
        foreach (var source in choices)
        {
            var provider = source.Kind == SourceKind.ICloud ? "iCloud" : "Outlook";
            string name = $"{provider}  ›  {source.DisplayName}";
            bool unique = grantable.ContainsKey(source.Id);
            var box = new CheckBox { Content = new TextBlock { Text = unique ? name : name + "（重名，请先区分）",
                TextWrapping = TextWrapping.Wrap }, Tag = source, Margin = new Thickness(0, 10, 0, 0),
                IsEnabled = unique, IsChecked = unique && granted.Contains(source.Id) };
            Choices.Children.Add(box);
            if (!source.CanWrite) continue;
            var write = new CheckBox
            {
                Tag = source.Id, IsEnabled = box.IsChecked == true, IsChecked = unique && scope.CanWrite(source.Id),
                Margin = new Thickness(0, 10, 0, 0),
                Content = new TextBlock { Text = name + (source.IsDefault ? "（可新增）" : "（仅原日程）"),
                    TextWrapping = TextWrapping.Wrap }
            };
            box.Checked += (_, _) => write.IsEnabled = true;
            box.Unchecked += (_, _) => { write.IsChecked = false; write.IsEnabled = false; };
            WriteChoices.Children.Add(write);
        }
        Notes.IsChecked = scope.Notes;
        Location.IsChecked = scope.Locations;
        Apply.IsEnabled = grantable.Count > 0;
        Revoke.IsEnabled = permissions.CanRevoke;
        Guide.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int active = granted.Count;
        int inactive = permissions.SavedCount - active;
        Status.Text = permissions.Problem ?? active switch
        {
            0 => inactive > 0 ? "当前未共享" : "当前未授权",
            _ when scope.HasWrite => $"已授权 {active} 个来源 · 修改需逐条批准",
            _ => $"已授权只读查询 · {active} 个来源"
        };
        if (inactive > 0)
            Status.Text += $"。有 {inactive} 个已保存的来源未连接或已变更。" +
                (Apply.IsEnabled ? "应用选择会替换全部授权。" : "");
    }

    private void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (Suspended || !Apply.IsEnabled) return;
        var chosen = Choices.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (AccessSource)c.Tag).ToArray();
        var writable = WriteChoices.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (string)c.Tag).ToArray();
        try
        {
            permissions.Apply(chosen, Notes.IsChecked == true, Location.IsChecked == true, writable);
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
        permissions.Revoke();
        Reload();
        Changed?.Invoke();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => Reload();
}
