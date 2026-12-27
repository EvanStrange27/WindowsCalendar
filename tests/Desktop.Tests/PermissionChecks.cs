using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;

internal static class PermissionChecks
{
    internal static void Run(string directory, Action<bool, string> check)
    {
        var saved = new SavedConnections(directory);
        var now = DateTimeOffset.UtcNow;
        var work = new AccessSource(Guid.NewGuid().ToString("N"), "Fixture work", SourceKind.ICloud, true, now,
            CanWrite: true, SupportsDelete: true);
        var list = new AccessSource(Guid.NewGuid().ToString("N"), "Fixture tasks", SourceKind.Outlook, true, now,
            CanWrite: true, SupportsDelete: true);
        var live = new List<AccessSource> { work, list };
        AccountPermissions Open() => new(new AccountScope(() => live), new SavedConnections(directory));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var initial = Open();
        var dialog = new AccessWindow(initial);
        check(!Directory.Exists(directory) && !dialog.Revoke.IsEnabled, "Opening the permission window never opts in");
        check(dialog.WriteChoices.Children.OfType<CheckBox>().Select(System.Windows.Automation.AutomationProperties.GetName)
            .SequenceEqual(["修改 · 日历  ›  Fixture work  默认", "修改 · Outlook 待办  ›  Fixture tasks  默认"]),
            "Screen readers can identify the default calendar and task list");
        check(!dialog.AutoApprove.IsEnabled && dialog.AutoApprove.IsChecked == false,
            "Automatic approval starts disabled without a writable source");
        check(!dialog.AutoApproveDeletes.IsEnabled && dialog.AutoApproveDeletes.IsChecked == false &&
            dialog.DeleteChoices.Children.OfType<CheckBox>().All(c => !c.IsEnabled && c.IsChecked == false),
            "No deletion permission or automatic deletion on first launch");
        dialog.SelectAllSources.ToggleSelection();
        check(dialog.SelectAllSources.IsChecked == true && dialog.SelectAllWrites.IsChecked == false &&
            !dialog.SelectAllDeletes.IsEnabled && !dialog.SelectAllApprovals.IsEnabled,
            "Select all query sources does not grant modifications or deletion");
        ((CheckBox)dialog.Choices.Children[0]).IsChecked = false;
        check(dialog.SelectAllSources.IsChecked == null && dialog.SelectAllSources.ToolTip.ToString()!.Contains("1/2"),
            "Partial query selection is reflected in the group count");
        dialog.SelectAllWrites.ToggleSelection();
        check(dialog.SelectAllWrites.IsChecked == true && ((CheckBox)dialog.WriteChoices.Children[0]).IsChecked == false &&
            !dialog.AutoApproveDeletes.IsEnabled, "Select all skips disabled targets");
        dialog.SelectAllSources.ToggleSelection();
        check(dialog.SelectAllSources.IsChecked == true && dialog.SelectAllWrites.IsChecked == null,
            "Expanding a partial selection leaves new write permissions unchecked");
        dialog.SelectAllWrites.ToggleSelection();
        dialog.SelectAllDeletes.ToggleSelection();
        dialog.SelectAllApprovals.ToggleSelection();
        dialog.SelectAllFields.ToggleSelection();
        check(dialog.AutoApprove.IsChecked == true && dialog.AutoApproveDeletes.IsChecked == true &&
            dialog.Notes.IsChecked == true && dialog.Location.IsChecked == true && !Directory.Exists(directory),
            "Each group can be selected independently without applying the draft");
        dialog.SelectAllSources.ToggleSelection();
        check(!dialog.SelectAllWrites.IsEnabled && !dialog.SelectAllDeletes.IsEnabled &&
            !dialog.SelectAllApprovals.IsEnabled && dialog.AutoApproveDeletes.IsChecked == false &&
            dialog.AutoApprove.IsChecked == false && dialog.SelectAllFields.IsChecked == true,
            "Clearing query sources clears dependent permissions but leaves the fields group unchanged");
        dialog.SelectAllFields.ToggleSelection();
        foreach (CheckBox choice in dialog.Choices.Children) choice.IsChecked = true;
        ((CheckBox)dialog.WriteChoices.Children[0]).IsChecked = true;
        check(dialog.AutoApprove.IsEnabled && dialog.AutoApprove.IsChecked == false,
            "Granting write access does not opt into automatic approval");
        dialog.Location.IsChecked = dialog.Notes.IsChecked = true;
        Click(dialog.Apply);
        var manual = saved.LoadAccess()!;
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new {
            Sources = manual.Sources.Select(s => new { s.Id, s.Kind, s.Name, s.IsDefault, s.Write }),
            manual.Notes, manual.Locations });
        check(!manual.AutoApprove && JsonSerializer.Deserialize<SavedAccess>(legacy) is
            { AutoApprove: false, AutoApproveDeletes: false } old && old.Sources.All(s => !s.Delete) &&
            dialog.Status.Text.Contains("逐条批准"), "New and legacy write grants default to manual approval");
        dialog.AutoApprove.IsChecked = true;
        check(!initial.Scope.AutoApprove && !saved.LoadAccess()!.AutoApprove, "Only Apply enables automatic approval");
        Click(dialog.Apply);
        check(initial.Scope.AutoApprove && saved.LoadAccess()!.AutoApprove && dialog.Status.Text.Contains("已开启自动批准"),
            "Automatic approval is explicitly enabled and persisted with the selected grant");
        check(!initial.Scope.AutoApproveDeletes && !initial.Scope.CanDelete(work.Id) &&
            !dialog.AutoApproveDeletes.IsEnabled, "Automatic edits do not grant deletion");
        dialog.AutoApprove.IsChecked = false;
        ((CheckBox)dialog.DeleteChoices.Children[0]).IsChecked = true;
        check(dialog.AutoApproveDeletes.IsEnabled && dialog.AutoApproveDeletes.IsChecked == false,
            "Granting deletion still defaults to manual review");
        Click(dialog.Apply);
        check(initial.Scope.CanWrite(work.Id) && !initial.Scope.AutoApprove && !saved.LoadAccess()!.AutoApprove,
            "Opting out preserves write access with manual approval");
        check(initial.Scope.CanDelete(work.Id) && !initial.Scope.AutoApproveDeletes && !initial.Scope.CanDelete(list.Id),
            "Manual deletion is granted only on the selected calendar");
        dialog.AutoApproveDeletes.IsChecked = true;
        Click(dialog.Apply);
        check(initial.Scope.AutoApproveDeletes && !initial.Scope.AutoApprove && saved.LoadAccess()!.AutoApproveDeletes,
            "Automatic deletion and automatic edits can be configured independently");
        dialog.AutoApprove.IsChecked = true;
        Click(dialog.Apply);
        dialog.Close();
        var file = Directory.GetFiles(directory).Single();
        var encrypted = File.ReadAllBytes(file);
        check(encrypted.AsSpan().IndexOf(Encoding.UTF8.GetBytes(work.Name)) < 0 &&
            encrypted.AsSpan().IndexOf(Encoding.UTF8.GetBytes(list.Id)) < 0, "No plaintext names or IDs");
        live.Clear();
        var restored = Open();
        restored.Restore();
        var scope = restored.Scope;
        check(scope.Granted.Count == 0 && !scope.HasWrite && !scope.Notes && !scope.AutoApprove,
            "Saved choices alone never enable access");
        dialog = new AccessWindow(restored);
        check(!dialog.Apply.IsEnabled && dialog.Revoke.IsEnabled, "Offline permissions remain removable");
        live.Add(list);
        restored.Restore();
        dialog.RefreshSources();
        check(scope.Granted.Single().Id == list.Id && !scope.HasWrite && scope.Notes, "Restore a verified list independently");
        check(!scope.AutoApprove && !dialog.AutoApprove.IsEnabled && dialog.AutoApprove.IsChecked == false &&
            !scope.AutoApproveDeletes && !dialog.AutoApproveDeletes.IsEnabled && !scope.CanDelete(list.Id),
            "No automatic approval when only the read-only list has reconnected");
        live.Add(work);
        restored.Restore();
        dialog.RefreshSources();
        check(dialog.Choices.Children.Count == 2 && dialog.Choices.Children.OfType<CheckBox>().All(c => c.IsChecked == true),
            "Live permission window shows a delayed source");
        dialog.Notes.IsChecked = false;
        check(scope.Granted.Count == 2 && scope.CanWrite(work.Id) && !scope.CanWrite(list.Id) &&
            scope.Notes && scope.Locations, "Late calendar restores only selected approval and field permissions");
        check(scope.AutoApprove && dialog.AutoApprove.IsChecked == true && dialog.AutoApprove.IsEnabled,
            "Reconnecting the verified writable source restores automatic approval after restart");
        check(scope.AutoApproveDeletes && dialog.AutoApproveDeletes.IsChecked == true && scope.CanDelete(work.Id) &&
            !scope.CanDelete(list.Id), "Only the original source recovers deletion and its approval policy");
        dialog.AutoApprove.IsChecked = false;
        int changes = 0;
        scope.PermissionsChanged += () => changes++;
        live[1] = work with { LastRead = now.AddMinutes(1) };
        restored.Restore();
        dialog.RefreshSources();
        check(dialog.Notes.IsChecked == false && dialog.AutoApprove.IsChecked == false && scope.AutoApprove,
            "An identical poll preserves unsaved choices in the dialog");
        dialog.Close();
        check(changes == 0 && scope.Granted.Single(s => s.Id == work.Id).LastRead > now,
            "A regular scan must not cancel pending approvals or pulls");
        live[1] = work with { SupportsDelete = false };
        restored.Restore();
        check(scope.AutoApprove && scope.CanWrite(work.Id) && !scope.CanDelete(work.Id) && !scope.AutoApproveDeletes,
            "Losing delete rights leaves ordinary write permissions intact");
        foreach (var changed in new[] { work with { IsDefault = false }, work with { CanWrite = false } })
        {
            live[1] = changed;
            restored.Restore();
            check(scope.Granted.Count == 2 && !scope.HasWrite && !scope.AutoApprove,
                "No write approval on a changed default or capability");
        }
        foreach (var changed in new[] { work with { Name = "Renamed" }, work with { Id = Guid.NewGuid().ToString("N") },
            work with { Kind = SourceKind.Outlook } })
        {
            live[1] = changed;
            restored.Restore();
            check(scope.Granted.Single().Id == list.Id, "No grant by name, ID or provider alone");
        }
        live[1] = work with { Label = "账户 1 · Fixture work" };
        var twin = work with { Id = Guid.NewGuid().ToString("N"), Label = "账户 2 · Fixture work", IsDefault = false };
        live.Add(twin);
        restored.Restore();
        check(scope.Granted.Count == 2 && scope.CanWrite(work.Id) && scope.Granted.All(s => s.Id != twin.Id),
            "A namesake never inherits an existing calendar grant or revokes the original");
        check(scope.AutoApproveDeletes && scope.CanDelete(work.Id) && !scope.CanDelete(twin.Id),
            "An identically named calendar cannot inherit delete authorization");
        dialog = new AccessWindow(restored);
        CheckBox Choice(string id) => dialog.Choices.Children.OfType<CheckBox>().Single(b => ((AccessSource)b.Tag).Id == id);
        Choice(twin.Id).IsChecked = true;
        (live[1], live[2]) = (live[1] with { Label = twin.Label }, twin with { Label = live[1].Label });
        Click(dialog.Apply);
        check(scope.Granted.Count == 2 && scope.CanWrite(work.Id) && Choice(twin.Id).IsChecked == false &&
            saved.LoadAccess()!.Sources.All(s => s.Id != twin.Id) && dialog.Status.Text.Contains("重新核对"),
            "A stale dialog cannot grant a different account under a reused label");
        live[1] = live[1] with { Label = "账户 3 · Fixture work" };
        dialog.RefreshSources();
        check(System.Windows.Automation.AutomationProperties.GetName(Choice(work.Id)).Contains(live[1].DisplayName) &&
            Choice(work.Id).IsChecked == true,
            "A label-only change refreshes the dialog but leaves the saved grant on its original ID");
        dialog.Close();
        var duplicateList = list with { Id = Guid.NewGuid().ToString("N") };
        live.Add(duplicateList);
        restored.Restore();
        check(scope.Granted.Single().Id == work.Id && scope.Grantable.Values.All(s => s.Kind != SourceKind.Outlook),
            "Separate calendar grants do not relax Outlook's duplicate list protection");
        live.Clear();
        restored.Restore();
        live.Add(work);
        restored.Restore();
        dialog = new AccessWindow(restored);
        check(dialog.Status.Text.Contains("替换全部"), "Warn that reapplying replaces even an offline source");
        dialog.Location.IsChecked = dialog.Notes.IsChecked = false;
        ((CheckBox)dialog.WriteChoices.Children[0]).IsChecked = false;
        check(!dialog.AutoApprove.IsEnabled && dialog.AutoApprove.IsChecked == false,
            "Clearing the last writable choice turns off automatic approval");
        check(!dialog.AutoApproveDeletes.IsEnabled && dialog.AutoApproveDeletes.IsChecked == false &&
            ((CheckBox)dialog.DeleteChoices.Children[0]).IsChecked == false,
            "Clearing the parent permission also clears deletion");
        Click(dialog.Apply);
        dialog.Close();
        live.Add(list);
        restored = Open();
        restored.Restore();
        check(restored.Scope.Granted.Single().Id == work.Id && !restored.Scope.Locations &&
            !restored.Scope.Notes && !restored.Scope.HasWrite && !restored.Scope.AutoApprove && !saved.LoadAccess()!.AutoApprove,
            "Narrower permissions replace the entire original set");
        restored.Apply([work, list], false, false, [work.Id, list.Id], autoApprove: true,
            deletable: [list.Id], autoApproveDeletes: true);
        check(restored.Scope.CanDelete(list.Id) && !restored.Scope.CanDelete(work.Id) && restored.Scope.CanWrite(work.Id),
            "Deletion can be isolated to one of two writable sources");
        restored.Scope.Revoke(SourceKind.Outlook);
        check(!restored.Scope.AutoApproveDeletes && restored.Scope.AutoApprove && restored.Scope.CanWrite(work.Id),
            "Revoking the last source with delete rights leaves automatic updates on another source intact");
        live.Clear();
        restored.Restore();
        dialog = new AccessWindow(restored, suspended: true);
        check(dialog.Revoke.IsEnabled && !dialog.Apply.IsEnabled && dialog.Choices.Children.Count == 0,
            "Can revoke while paused without showing private sources");
        Click(dialog.Revoke);
        dialog.Close();
        live.AddRange([work, list]);
        var empty = Open();
        empty.Restore();
        check(!File.Exists(file) && empty.Scope.Granted.Count == 0 && !empty.Scope.AutoApprove &&
            !empty.Scope.AutoApproveDeletes && !empty.Scope.CanDelete(list.Id),
            "Offline revocation survives a restart");
        File.WriteAllBytes(file, [1, 2, 3]);
        var broken = Open();
        broken.Restore();
        dialog = new AccessWindow(broken);
        check(broken.Scope.Granted.Count == 0 && dialog.Revoke.IsEnabled && dialog.Status.Text.Contains("无法"),
            "Unreadable permission files fail closed and remain removable");
        Click(dialog.Revoke);
        ((CheckBox)dialog.Choices.Children[0]).IsChecked = true;
        Click(dialog.Apply);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            dialog.Notes.IsChecked = true;
            ((CheckBox)dialog.WriteChoices.Children[0]).IsChecked = true;
            dialog.AutoApprove.IsChecked = true;
            Click(dialog.Apply);
            check(broken.Scope.Granted.Count == 0 && !broken.Scope.Notes && !broken.Scope.AutoApprove &&
                dialog.Status.Text.Contains("旧授权"),
                "Failed save cannot leave a wider live grant or conceal the old file");
            Click(dialog.Revoke);
            broken.Restore();
            check(broken.Scope.Granted.Count == 0 && dialog.Status.Text.Contains("重试") && dialog.Revoke.IsEnabled,
                "A blocked deletion disables this session, reports the risk and permits retry");
        }
        Click(dialog.Revoke);
        dialog.Close();
        check(saved.LoadAccess() == null, "Retry clears the saved grant");
    }
}
