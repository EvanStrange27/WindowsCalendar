using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WindowsCalendar.Desktop;

internal enum TaskOrder { Manual, Due, Created, Priority, Title }

public partial class TaskCard
{
    private readonly SavedConnections? preferences;
    private List<string>? order;
    private bool orderError;

    private ContextMenu SortMenu(bool allowSorting)
    {
        var menu = new ContextMenu { FontSize = 14, FontFamily = FontFamily, MinWidth = 162 };
        var size = new MenuItem { Header = "卡片大小", MinHeight = 30 };
        foreach (var (value, name) in new[] { (TaskCardSize.Medium, "中"), (TaskCardSize.Large, "大"), (TaskCardSize.Long, "长") })
        {
            var item = new MenuItem { Header = name, IsChecked = state.TaskSize == value, MinHeight = 30 };
            item.Click += (_, _) =>
            {
                if (state.TaskSize == value) return;
                state.TaskSize = value;
                if (CardSizeChanged == null) Render();
                else CardSizeChanged.Invoke();
            };
            size.Items.Add(item);
        }
        menu.Items.Add(size);
        if (!allowSorting) return menu;
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "排序方式", IsEnabled = false });
        foreach (var (mode, name) in new[] { (TaskOrder.Manual, "手动"), (TaskOrder.Due, "截止日期"),
            (TaskOrder.Created, "创建日期"), (TaskOrder.Priority, "优先级"), (TaskOrder.Title, "标题") })
        {
            var choice = new MenuItem { Header = name, IsChecked = state.TaskSort == mode, MinHeight = 30 };
            choice.Click += (_, _) =>
            {
                state.TaskSort = mode;
                state.ReverseTaskSort = false;
                Render();
                SortChanged?.Invoke();
            };
            menu.Items.Add(choice);
        }
        if (state.TaskSort != TaskOrder.Manual)
        {
            menu.Items.Add(new Separator());
            var reverse = new MenuItem { Header = "反向排序", IsChecked = state.ReverseTaskSort, MinHeight = 30 };
            reverse.Click += (_, _) => { state.ReverseTaskSort = !state.ReverseTaskSort; Render(); SortChanged?.Invoke(); };
            menu.Items.Add(reverse);
        }
        return menu;
    }

    internal IEnumerable<Todo> Sorted(IEnumerable<Todo> items)
    {
        bool reverse = state.ReverseTaskSort;
        var sorted = items.OrderBy(t => t.Completed);
        switch (state.TaskSort)
        {
            case TaskOrder.Title:
                return reverse ? sorted.ThenByDescending(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                    : sorted.ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase);
            case TaskOrder.Priority:
                return sorted.ThenBy(t => t.Priority == null)
                    .ThenBy(t => (reverse ? 1 : -1) * (int)(t.Priority ?? TaskPriority.Normal));
            case TaskOrder.Created:
                return sorted.ThenBy(t => !t.CreatedAt.HasValue).ThenBy(t => (reverse ? 1 : -1) * t.CreatedAt?.Ticks);
            case TaskOrder.Manual:
                if (order == null)
                {
                    try { order = preferences?.LoadOrder().ToList() ?? []; }
                    catch (Exception e) when (App.IsStorageError(e)) { order = []; orderError = true; }
                }
                var ranks = order.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
                return sorted.ThenBy(t => ranks.GetValueOrDefault(t.Id, int.MaxValue));
            default:
                return sorted.ThenBy(t => !t.DueDate.HasValue).ThenBy(t => (reverse ? -1 : 1) * t.DueDate?.DayNumber);
        }
    }

    private void AddGrip(DockPanel row, Todo item, Todo[] group)
    {
        var grip = new TextBlock { Text = "⠿", Width = 15, Cursor = Cursors.SizeNS, Focusable = true,
            Foreground = (Brush)Resources["Secondary"], VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "拖动或按上、下键调整顺序" };
        row.Children.Add(grip);
        grip.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            grip.Focus();
            grip.CaptureMouse();
        };
        grip.MouseLeftButtonUp += (_, e) =>
        {
            if (!grip.IsMouseCaptured) return;
            e.Handled = true;
            grip.ReleaseMouseCapture();
            var nearest = Rows.Children.OfType<DockPanel>()
                .Where(p => p.Tag is Todo t && t.Completed == item.Completed)
                .MinBy(p => Math.Abs(e.GetPosition(p).Y - p.ActualHeight / 2));
            if (nearest?.Tag is Todo target) Reorder(item, target, group);
        };
        grip.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down)) return;
            e.Handled = true;
            int index = Array.IndexOf(group, item);
            Reorder(item, group[Math.Clamp(index + (e.Key == Key.Up ? -1 : 1), 0, group.Length - 1)], group);
        };
    }

    internal void Reorder(Todo item, Todo target, Todo[] group)
    {
        if (state.Privacy || state.TaskSort != TaskOrder.Manual || item == target || order == null) return;
        // Change only the slots visible in this filter, keeping the other lists in place.
        var slots = order.Concat(book.Tasks.Select(t => t.Id)).Distinct().ToList();
        var visible = group.Select(t => t.Id).ToList();
        var members = visible.ToHashSet();
        var positions = slots.Select((id, i) => (id, i)).Where(x => members.Contains(x.id)).Select(x => x.i).ToList();
        int index = visible.IndexOf(target.Id);
        if (index < 0 || !visible.Remove(item.Id) || positions.Count != group.Length) return;
        visible.Insert(index, item.Id);
        for (int i = 0; i < visible.Count; i++) slots[positions[i]] = visible[i];
        if (book.Demo || accounts?.CanOpenTasks == true)
        {
            try
            {
                if (orderError) throw new System.IO.InvalidDataException();
                preferences?.SaveOrder(slots.ToArray());
            }
            catch (Exception e) when (App.IsStorageError(e))
            {
                MessageBox.Show("无法保存手动顺序，已保留原设置。", "WindowsCalendar");
                return;
            }
        }
        order = slots;
        Render();
        Rows.Children.OfType<DockPanel>().FirstOrDefault(p => p.Tag is Todo t && t.Id == item.Id)?.Children[0].Focus();
    }
}
