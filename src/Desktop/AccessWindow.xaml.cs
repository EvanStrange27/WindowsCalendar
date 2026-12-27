using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace WindowsCalendar.Desktop;

internal partial class AccessWindow : Window
{
    private readonly AccountPermissions permissions;
    private bool updating;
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
        SelectAllSources.SelectionRequested += value => SetAll(Choices, value);
        SelectAllWrites.SelectionRequested += value => SetAll(WriteChoices, value);
        SelectAllDeletes.SelectionRequested += value => SetAll(DeleteChoices, value);
        SelectAllFields.SelectionRequested += value => SetAll(FieldChoices, value);
        SelectAllApprovals.SelectionRequested += value => SetAll(ApprovalChoices, value);
        Options.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler(ChoiceChanged));
        Options.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler(ChoiceChanged));
        Reload();
    }

    private void ChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && e.OriginalSource is not SelectAllBox) UpdateChoices();
    }

    private void SetAll(StackPanel panel, bool selected)
    {
        updating = true;
        try
        {
            foreach (CheckBox box in panel.Children)
                if (box.IsEnabled) box.IsChecked = selected;
        }
        finally { updating = false; }
        UpdateChoices();
    }

    // A second provider can finish connecting while the dialog is open. Keep
    // in-progress choices across ordinary scans, but never display a stale target.
    internal void RefreshSources()
    {
        if (Suspended) return;
        static object Target(AccessSource s) => (s.Id, s.Kind, s.Name, s.DisplayName, s.IsDefault, s.CanWrite,
            s.HasDuplicateName, s.SupportsDelete);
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
        updating = true;
        try { Populate(); }
        finally { updating = false; }
        UpdateChoices();
    }

    private void Populate()
    {
        var scope = permissions.Scope;
        scope.Reconcile();
        Choices.Children.Clear();
        WriteChoices.Children.Clear();
        DeleteChoices.Children.Clear();
        var choices = scope.Available;
        var grantable = scope.Grantable;
        var granted = scope.Granted.Select(s => s.Id).ToHashSet();
        foreach (var source in choices)
        {
            var provider = source.Kind switch { SourceKind.ICloud => "iCloud", SourceKind.Reminders => "提醒事项", _ => "Outlook" };
            string name = $"{provider}  ›  {source.DisplayName}";
            bool unique = grantable.ContainsKey(source.Id);
            var box = new CheckBox { Content = new TextBlock { Text = unique ? name : name + "（重名，请先区分）",
                TextWrapping = TextWrapping.Wrap }, Tag = source, Margin = new Thickness(0, 10, 0, 0),
                IsEnabled = unique, IsChecked = unique && granted.Contains(source.Id) };
            Choices.Children.Add(box);
            if (!source.CanWrite) continue;
            var label = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap };
            var write = new CheckBox
            {
                Tag = source.Id, IsEnabled = box.IsChecked == true, IsChecked = unique && scope.CanWrite(source.Id),
                Margin = new Thickness(0, 10, 0, 0), Content = label
            };
            if (source.IsDefault)
            {
                const string marker = "  默认";
                label.Inlines.Add(new Run(marker)
                {
                    Foreground = new SolidColorBrush(Color.FromRgb(0, 100, 203)),
                    FontWeight = FontWeights.SemiBold, FontSize = 12
                });
                AutomationProperties.SetName(write, name + marker);
            }
            box.Checked += (_, _) => write.IsEnabled = true;
            box.Unchecked += (_, _) => { write.IsChecked = false; write.IsEnabled = false; };
            var delete = new CheckBox
            {
                Tag = source.Id, IsEnabled = source.SupportsDelete && write.IsChecked == true,
                IsChecked = unique && scope.CanDelete(source.Id),
                Margin = new Thickness(0, 10, 0, 0),
                Content = new TextBlock { Text = source.SupportsDelete ? name : name + "（来源未提供删除权限）",
                    TextWrapping = TextWrapping.Wrap }
            };
            write.Checked += (_, _) => delete.IsEnabled = source.SupportsDelete;
            write.Unchecked += (_, _) => { delete.IsChecked = false; delete.IsEnabled = false; };
            WriteChoices.Children.Add(write);
            DeleteChoices.Children.Add(delete);
        }
        AutoApprove.IsChecked = scope.AutoApprove;
        AutoApproveDeletes.IsChecked = scope.AutoApproveDeletes;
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
            _ when scope.AutoApproveDeletes => $"已授权 {active} 个来源 · 已开启自动批准" +
                (scope.AutoApprove ? "修改和删除" : "删除，修改需逐条批准"),
            _ when scope.AutoApprove => $"已授权 {active} 个来源 · 已开启自动批准修改（不含删除）",
            _ when scope.HasWrite => $"已授权 {active} 个来源 · 修改需逐条批准",
            _ => $"已授权只读查询 · {active} 个来源"
        };
        if (inactive > 0)
            Status.Text += $"。有 {inactive} 个已保存的来源未连接或已变更。" +
                (Apply.IsEnabled ? "应用选择会替换全部授权。" : "");
    }

    private void UpdateChoices()
    {
        static bool UpdateGroup(StackPanel panel, SelectAllBox header)
        {
            int total = 0, selected = 0;
            foreach (CheckBox box in panel.Children)
            {
                if (!box.IsEnabled) continue;
                total++;
                if (box.IsChecked == true) selected++;
            }
            header.UpdateSelection(selected, total);
            return selected > 0;
        }
        updating = true;
        try
        {
            UpdateGroup(Choices, SelectAllSources);
            AutoApprove.IsEnabled = UpdateGroup(WriteChoices, SelectAllWrites);
            AutoApproveDeletes.IsEnabled = UpdateGroup(DeleteChoices, SelectAllDeletes);
            if (!AutoApprove.IsEnabled) AutoApprove.IsChecked = false;
            if (!AutoApproveDeletes.IsEnabled) AutoApproveDeletes.IsChecked = false;
            UpdateGroup(ApprovalChoices, SelectAllApprovals);
            UpdateGroup(FieldChoices, SelectAllFields);
        }
        finally { updating = false; }
    }

    private void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (Suspended || !Apply.IsEnabled) return;
        var chosen = Choices.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (AccessSource)c.Tag).ToArray();
        static string[] Selected(StackPanel panel) => panel.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (string)c.Tag).ToArray();
        try
        {
            permissions.Apply(chosen, Notes.IsChecked == true, Location.IsChecked == true,
                Selected(WriteChoices), AutoApprove.IsChecked == true, Selected(DeleteChoices), AutoApproveDeletes.IsChecked == true);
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
