using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderActions
{
    internal bool CanCreateList => manager.Accounts.Any(a => a.CanManage);

    internal async void Manage(string action, string? source, Action<string?> select)
    {
        if (sectionWindow != null || !manager.Active || suspended) return;
        if (editor != null) { editor.Activate(); return; }
        var target = manager.Target(source);
        var choices = manager.DisplayOrder().Where(pair => pair.Account.CanManage).ToArray();
        if (choices.Length == 0 || action != "createList" &&
            target is not { Writable: true, Account.CanManage: true, List.Version: not null }) return;
        var token = interaction();
        ReminderChange change;
        if (action == "deleteList")
        {
            var list = target!.List;
            var batch = target.Account.View!;
            if (batch.Lists.Length < 2) { MessageBox.Show(ReminderInfo.Message("lastList"), "提醒事项"); return; }
            change = ReminderChange.DeleteList(list);
        }
        else
        {
            var names = choices.Select(c => $"账户 {c.Number} · {c.Login ?? c.Account.Name}").ToArray();
            int index = Math.Max(0, Array.FindIndex(choices, c => c.Account == target?.Account));
            var heading = action switch { "renameList" => "重命名列表", "createSection" => "新建分区", _ => "新建列表" };
            var prompt = new NamePrompt(heading, action == "createList" ?
                names.Length > 1 ? "选择 iCloud 账户并输入列表名称" : names[0] : target!.Label,
                action == "renameList" ? target!.List.Name : "", action == "createList" ? names : null, index);
            sectionWindow = prompt;
            try { if (prompt.ShowDialog() != true || token.IsCancellationRequested) return; }
            finally { sectionWindow = null; }
            if (action == "renameList" && prompt.Value == target?.List.Name) return;
            var account = action == "createList" ? choices[Math.Max(0, prompt.Choices.SelectedIndex)].Account : target!.Account;
            if (!account.CanManage) return;
            bool duplicate = action == "createSection"
                ? target!.List.Sections.Any(s => s.Name.Equals(prompt.Value, StringComparison.CurrentCultureIgnoreCase))
                : account.View!.Lists.Any(l => (action != "renameList" || l.Id != source) &&
                    l.Name.Equals(prompt.Value, StringComparison.CurrentCultureIgnoreCase));
            if (duplicate) { MessageBox.Show("这个名称已在使用，请换一个名称。", heading); return; }
            change = action switch
            {
                "createSection" => ReminderChange.CreateSection(target!.List, prompt.Value),
                "renameList" => ReminderChange.RenameList(target!.List, prompt.Value),
                _ => ReminderChange.CreateList(account.Saved!.Account, prompt.Value)
            };
        }

        try
        {
            var result = await WriteAsync(change, token);
            if (!token.IsCancellationRequested)
                select(action == "createList" ? result.ChangedId : action == "deleteList" ? null : source);
        }
        catch (OperationCanceledException) { }
        catch (ReminderException e)
        {
            if (!token.IsCancellationRequested) MessageBox.Show(ReminderInfo.Message(e.Code), "提醒事项");
        }
    }

    internal async Task<bool> SaveTextAsync(ReminderItem item, string title, string notes)
    {
        if (!CanEdit(item) || suspended) return false;
        if (editor != null) { editor.Activate(); return false; }
        var token = interaction();
        try
        {
            var changes = ReminderFields.TextChanges(item, title, notes);
            if (changes.Count != 0) await WriteAsync(ReminderChange.Edit(item, changes), token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ReminderException e)
        {
            if (manager.Active && !token.IsCancellationRequested) MessageBox.Show(ReminderInfo.Message(e.Code), "保存提醒事项");
            return false;
        }
    }

    internal async Task<bool> CompleteSelectedAsync(ReminderItem[] items)
    {
        if (items.Length == 0 || suspended || items.Any(i => !CanEdit(i) || i.Completed || i.Recurring)) return false;
        if (editor != null) { editor.Activate(); return false; }
        var token = interaction();
        try
        {
            foreach (var item in items)
                await WriteAsync(ReminderChange.Edit(item, new Dictionary<string, object?> { ["completed"] = true }), token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ReminderException e)
        {
            if (e.Code == "storage") MessageBox.Show(ReminderInfo.Message(e.Code), "提醒事项");
            return false;
        }
    }
}
