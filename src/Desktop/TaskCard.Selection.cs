using System.Windows.Controls;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

public partial class TaskCard
{
    private bool selecting;
    private readonly HashSet<string> selectedItems = [];
    private Todo[] shown = [];

    private void BindSelection()
    {
        FinishSelection.Click += (_, _) => SelectMode(false);
        SelectAll.Click += (_, _) =>
        {
            if (selectedItems.Count == shown.Length) selectedItems.Clear();
            else selectedItems.UnionWith(shown.Select(t => t.Id));
            Render();
        };
        CopySelection.Click += (_, _) =>
        {
            if (state.Privacy || !selecting || selectedItems.Count == 0) return;
            try { Clipboard.SetText(string.Join(Environment.NewLine, shown.Where(t => selectedItems.Contains(t.Id)).Select(t => t.Title))); }
            catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show("暂时无法使用剪贴板。", "待办"); }
        };
        CheckSelection.Click += async (_, _) =>
        {
            if (state.Privacy || !selecting || state.Paused && !book.Demo) return;
            var chosen = shown.Where(t => selectedItems.Contains(t.Id) && !t.Completed).ToArray();
            if (chosen.Length == 0) return;
            if (book.Demo)
            {
                foreach (var task in chosen) ToggleTask?.Invoke(task);
                SelectMode(false);
            }
            else if (accounts?.ReminderUI is { } ui && accounts.Reminders is { } reminders && chosen.All(t => t.IsReminder))
            {
                var items = chosen.Select(t => reminders.Item(t.Id)).OfType<ReminderItem>().ToArray();
                if (items.Length == chosen.Length && await ui.CompleteSelectedAsync(items)) SelectMode(false);
            }
        };
    }

    private void SelectMode(bool enable)
    {
        if (!CloseInline()) return;
        selecting = enable;
        selectedItems.Clear();
        Render();
    }

    private void SyncSelection()
    {
        if (!selecting) return;
        selectedItems.IntersectWith(shown.Select(t => t.Id));
        SelectAll.Content = shown.Length > 0 && selectedItems.Count == shown.Length ? "取消全选" : "全选";
        SelectAll.IsEnabled = shown.Length > 0;
        SelectionCount.Text = $"已选 {selectedItems.Count} 项";
        CopySelection.IsEnabled = selectedItems.Count > 0;
        var incomplete = shown.Where(t => selectedItems.Contains(t.Id) && !t.Completed).ToArray();
        CheckSelection.IsEnabled = incomplete.Length != 0 && (book.Demo || incomplete.All(t =>
            t.IsReminder && accounts?.Reminders?.Item(t.Id) is { Recurring: false } item && accounts.ReminderUI?.CanEdit(item) == true));
    }
}
