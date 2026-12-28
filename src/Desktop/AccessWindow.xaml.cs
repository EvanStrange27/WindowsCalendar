using System.Windows.Automation;
using System.Windows.Controls;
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
        if (!shown.SequenceEqual(permissions.Groups().Select(Target))) Reload();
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
        AccountNames.Children.Clear();
        Choices.Children.Clear();
        WriteChoices.Children.Clear();
        DeleteChoices.Children.Clear();
        var choices = permissions.Groups();
        var grantable = scope.Grantable;
        var granted = scope.Granted.Select(s => s.Id).ToHashSet();
        foreach (var source in choices)
        {
            var provider = source.Kind switch { SourceKind.ICloud => "日历", SourceKind.Reminders => "提醒事项",
                SourceKind.Notes => "备忘录", _ => "Outlook 待办" };
            string name = $"{provider}  ›  {source.DisplayName}";
            var members = grantable.Values.Where(s => AccountPermissions.Member(source, s)).ToArray();
            bool unique = members.Length > 0;
            bool partial = permissions.Legacy(source);
            var detail = source.DisplayName + (!unique ? " · 请先区分重名来源" : partial ? " · 旧版局部授权" :
                source.IsDefault ? " · 默认" : "");
            var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0), Height = 46, ToolTip = name };
            row.Children.Add(new TextBlock { Text = provider, FontWeight = FontWeights.SemiBold, FontSize = 14 });
            row.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5,
                Foreground = new SolidColorBrush(partial ? Color.FromRgb(150, 96, 10) : Color.FromRgb(99, 99, 108)) });
            AccountNames.Children.Add(row);
            CheckBox Option(string action, object tag, bool enabled, bool? value)
            {
                var label = $"{action} · {name}" + (source.IsDefault ? "  默认" : "");
                var option = new CheckBox { Tag = tag, IsEnabled = enabled, IsChecked = value,
                    HorizontalAlignment = HorizontalAlignment.Center, Height = 52,
                    ToolTip = label, Margin = new Thickness(7, 0, 0, 0) };
                AutomationProperties.SetName(option, label);
                return option;
            }
            var box = Option("查询", source, unique, partial ? null : unique && members.All(s => granted.Contains(s.Id)));
            Choices.Children.Add(box);
            var write = Option("修改", source.Id, source.CanWrite && box.IsChecked == true,
                unique && members.Any(s => scope.CanWrite(s.Id)));
            var delete = Option("删除", source.Id, source.SupportsDelete && write.IsEnabled && write.IsChecked == true,
                unique && members.Any(s => scope.CanDelete(s.Id)));
            box.Unchecked += (_, _) => { write.IsChecked = false; write.IsEnabled = false; };
            box.Checked += (_, _) =>
            {
                write.IsEnabled = source.CanWrite;
                if (partial) write.IsChecked = delete.IsChecked = false;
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
        ReminderDetails.IsChecked = scope.ReminderDetails;
        CalendarLinks.IsChecked = scope.CalendarLinks;
        Attachments.IsChecked = scope.Attachments;
        DesktopAccess.IsChecked = scope.App.Desktop;
        SubscriptionAccess.IsChecked = scope.App.Subscriptions;
        RecoveryAccess.IsChecked = scope.App.Recovery;
        SubscriptionWrites.IsChecked = scope.App.ManageSubscriptions;
        LocalAutomatic.IsChecked = scope.App.Automatic;
        Revoke.IsEnabled = permissions.CanRevoke;
        Guide.Visibility = choices.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LegacyHint.Visibility = choices.Any(permissions.Legacy) ? Visibility.Visible : Visibility.Collapsed;
        int active = choices.Count(g => scope.Granted.Any(s => AccountPermissions.Member(g, s)));
        int inactive = permissions.SavedCount - active - choices.Where(permissions.Legacy)
            .Sum(g => scope.Granted.Count(s => AccountPermissions.Member(g, s)) - 1);
        Status.Text = permissions.Problem ?? active switch
        {
            0 => inactive > 0 ? "当前未共享" : "当前未授权",
            _ when scope.AutoApproveDeletes => $"已授权 {active} 个账户 · 已开启自动批准" +
                (scope.AutoApprove ? "修改和删除" : "删除，修改需逐条批准"),
            _ when scope.AutoApprove => $"已授权 {active} 个账户 · 已开启自动批准修改（不含删除）",
            _ when scope.HasWrite => $"已授权 {active} 个账户 · 修改需逐条批准",
            _ => $"已授权只读查询 · {active} 个账户"
        };
        if (scope.App.Enabled && permissions.Problem == null)
            Status.Text = (active == 0 ? "" : Status.Text + " · ") + "已授权本机操作";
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
                if (!box.IsEnabled && box.IsChecked != true) continue;
                total++;
                if (box.IsChecked == true) selected++;
            }
            header.UpdateSelection(selected, total);
            return selected > 0;
        }
        updating = true;
        try
        {
            RecoveryAccess.IsEnabled = DesktopAccess.IsChecked == true;
            if (!RecoveryAccess.IsEnabled) RecoveryAccess.IsChecked = false;
            SubscriptionWrites.IsEnabled = SubscriptionAccess.IsChecked == true;
            if (!SubscriptionWrites.IsEnabled) SubscriptionWrites.IsChecked = false;
            LocalAutomatic.IsEnabled = DesktopAccess.IsChecked == true || SubscriptionWrites.IsChecked == true;
            if (!LocalAutomatic.IsEnabled) LocalAutomatic.IsChecked = false;
            Apply.IsEnabled = !Suspended && (Choices.Children.OfType<CheckBox>().Any(b => b.IsEnabled) ||
                LocalAutomatic.IsEnabled || SubscriptionAccess.IsChecked == true || permissions.Scope.App.Enabled);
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
        var chosen = Choices.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked != false)
            .Select(c => (AccessSource)c.Tag).ToArray();
        var preserve = Choices.Children.OfType<CheckBox>().Where(c => c.IsChecked == null)
            .Select(c => ((AccessSource)c.Tag).Id).ToArray();
        static string[] Selected(StackPanel panel) => panel.Children.OfType<CheckBox>().Where(c => c.IsEnabled && c.IsChecked == true)
            .Select(c => (string)c.Tag).ToArray();
        try
        {
            permissions.ApplyGroups(chosen, Notes.IsChecked == true, Location.IsChecked == true,
                Selected(WriteChoices), AutoApprove.IsChecked == true, Selected(DeleteChoices), AutoApproveDeletes.IsChecked == true, preserve,
                Attachments.IsChecked == true, ReminderDetails.IsChecked == true, CalendarLinks.IsChecked == true,
                new AppAccess(DesktopAccess.IsChecked == true, LocalAutomatic.IsChecked == true,
                    SubscriptionAccess.IsChecked == true, SubscriptionWrites.IsChecked == true, RecoveryAccess.IsChecked == true));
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
