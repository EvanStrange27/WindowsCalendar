using System.IO;
using System.Text;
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
        var work = new AccessSource(Guid.NewGuid().ToString("N"), "Fixture work", SourceKind.ICloud, true, now, CanWrite: true);
        var list = new AccessSource(Guid.NewGuid().ToString("N"), "Fixture tasks", SourceKind.Outlook, true, now, CanWrite: true);
        var live = new List<AccessSource> { work, list };
        AccountPermissions Open() => new(new AccountScope(() => live), new SavedConnections(directory));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var initial = Open();
        var dialog = new AccessWindow(initial);
        check(!Directory.Exists(directory) && !dialog.Revoke.IsEnabled, "Opening the permission window never opts in");
        foreach (CheckBox choice in dialog.Choices.Children) choice.IsChecked = true;
        ((CheckBox)dialog.WriteChoices.Children[0]).IsChecked = true;
        dialog.Location.IsChecked = dialog.Notes.IsChecked = true;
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
        check(scope.Granted.Count == 0 && !scope.HasWrite && !scope.Notes, "Saved choices alone never enable access");
        dialog = new AccessWindow(restored);
        check(!dialog.Apply.IsEnabled && dialog.Revoke.IsEnabled, "Offline permissions remain removable");
        live.Add(list);
        restored.Restore();
        dialog.RefreshSources();
        check(scope.Granted.Single().Id == list.Id && !scope.HasWrite && scope.Notes, "Restore a verified list independently");
        live.Add(work);
        restored.Restore();
        dialog.RefreshSources();
        check(dialog.Choices.Children.Count == 2 && dialog.Choices.Children.OfType<CheckBox>().All(c => c.IsChecked == true),
            "Live permission window shows a delayed source");
        dialog.Notes.IsChecked = false;
        check(scope.Granted.Count == 2 && scope.CanWrite(work.Id) && !scope.CanWrite(list.Id) &&
            scope.Notes && scope.Locations, "Late calendar restores only selected approval and field permissions");
        int changes = 0;
        scope.PermissionsChanged += () => changes++;
        live[1] = work with { LastRead = now.AddMinutes(1) };
        restored.Restore();
        dialog.RefreshSources();
        check(dialog.Notes.IsChecked == false, "An identical poll preserves unsaved choices in the dialog");
        dialog.Close();
        check(changes == 0 && scope.Granted.Single(s => s.Id == work.Id).LastRead > now,
            "A regular scan must not cancel pending approvals or pulls");
        foreach (var changed in new[] { work with { IsDefault = false }, work with { CanWrite = false } })
        {
            live[1] = changed;
            restored.Restore();
            check(scope.Granted.Count == 2 && !scope.HasWrite, "No write approval on a changed default or capability");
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
        check(((TextBlock)Choice(work.Id).Content).Text.Contains(live[1].DisplayName) && Choice(work.Id).IsChecked == true,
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
        Click(dialog.Apply);
        dialog.Close();
        live.Add(list);
        restored = Open();
        restored.Restore();
        check(restored.Scope.Granted.Single().Id == work.Id && !restored.Scope.Locations &&
            !restored.Scope.Notes && !restored.Scope.HasWrite, "Narrower permissions replace the entire original set");
        live.Clear();
        restored.Restore();
        dialog = new AccessWindow(restored, suspended: true);
        check(dialog.Revoke.IsEnabled && !dialog.Apply.IsEnabled && dialog.Choices.Children.Count == 0,
            "Can revoke while paused without showing private sources");
        Click(dialog.Revoke);
        dialog.Close();
        live.Add(work);
        var empty = Open();
        empty.Restore();
        check(!File.Exists(file) && empty.Scope.Granted.Count == 0, "Offline revocation survives a restart");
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
            Click(dialog.Apply);
            check(broken.Scope.Granted.Count == 0 && !broken.Scope.Notes && dialog.Status.Text.Contains("旧授权"),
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
