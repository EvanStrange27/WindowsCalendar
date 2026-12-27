using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderActions
{
    internal bool CanCreateList => manager.Accounts.Any(a => a.CanManage) && Pending == null;

    internal async void Manage(string action, string? source, Action<string?> select)
    {
        if (sectionWindow != null || !manager.Active || suspended || Pending != null) return;
        if (editor != null) { editor.Activate(); return; }
        var target = manager.Target(source);
        var choices = manager.DisplayOrder().Where(pair => pair.Account.CanManage).ToArray();
        if (choices.Length == 0 || action != "createList" &&
            target is not { Writable: true, Account.CanManage: true, List.Version: not null }) return;
        var token = interaction();
        ReminderChange change;
        string? undo = null;
        if (action == "deleteList")
        {
            var list = target!.List;
            var batch = target.Account.Batch!;
            if (batch.Lists.Length < 2) { MessageBox.Show(ReminderInfo.Message("lastList"), "提醒事项"); return; }
            var number = batch.Tasks.Count(t => t.SourceId == list.Id);
            if (MessageBox.Show($"从 iCloud 删除「{target.Label}」？\n\n这也会删除列表内的 {number} 个提醒事项和 {list.Sections.Length} 个分区，并同步到其他设备。",
                "删除列表", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            change = ReminderChange.DeleteList(list);
            undo = "删除列表 · " + target.Label;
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
                : account.Batch!.Lists.Any(l => (action != "renameList" || l.Id != source) &&
                    l.Name.Equals(prompt.Value, StringComparison.CurrentCultureIgnoreCase));
            if (duplicate) { MessageBox.Show("这个名称已在使用，请换一个名称。", heading); return; }
            change = action switch
            {
                "createSection" => ReminderChange.CreateSection(target!.List, prompt.Value),
                "renameList" => ReminderChange.RenameList(target!.List, prompt.Value),
                _ => ReminderChange.CreateList(account.Saved!.Account, prompt.Value)
            };
        }

        Pending = change.SourceId;
        try
        {
            token.ThrowIfCancellationRequested();
            if (undo != null && !await waitForUndo(undo, token)) return;
            var result = await WriteAsync(change, token);
            if (!token.IsCancellationRequested)
                select(action == "createList" ? result.ChangedId : action == "deleteList" ? null : source);
        }
        catch (OperationCanceledException) { }
        catch (ReminderException e)
        {
            if (manager.Active && !token.IsCancellationRequested) MessageBox.Show(ReminderInfo.Message(e.Code), "iCloud 提醒事项");
        }
        finally
        {
            Pending = null;
            if (manager.Active) redraw();
        }
    }

    internal async Task<bool> SaveTextAsync(ReminderItem item, string title, string notes)
    {
        if (!CanEdit(item) || suspended) return false;
        if (editor != null) { editor.Activate(); return false; }
        Pending = item.Id;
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
        finally
        {
            Pending = null;
            if (manager.Active) redraw();
        }
    }

    internal async Task<bool> CompleteSelectedAsync(ReminderItem[] items)
    {
        if (items.Length == 0 || suspended || items.Any(i => !CanEdit(i) || i.Completed || i.Recurring)) return false;
        if (editor != null) { editor.Activate(); return false; }
        var token = interaction();
        if (MessageBox.Show($"将选中的 {items.Length} 个提醒事项标记为已完成？", "提醒事项",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        int confirmed = 0;
        try
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                Pending = item.Id;
                await WriteAsync(ReminderChange.Edit(item, new Dictionary<string, object?> { ["completed"] = true }), token);
                confirmed++;
            }
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ReminderException e)
        {
            if (manager.Active && !token.IsCancellationRequested)
                MessageBox.Show($"已确认 {confirmed} 项，其余项目请核对后再操作。\n{ReminderInfo.Message(e.Code)}", "提醒事项");
            return false;
        }
        finally
        {
            Pending = null;
            if (manager.Active) redraw();
        }
    }
}
