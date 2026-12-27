using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
        var menu = new AppMenu { MinWidth = 251 };
        if (!full)
        {
            var sizes = new UniformGrid { Columns = 3, MinWidth = 233 };
            AutomationProperties.SetName(sizes, "卡片大小");
            foreach (var (value, name) in new[] { (TaskCardSize.Medium, "中"), (TaskCardSize.Large, "大"), (TaskCardSize.Long, "列表") })
            {
                var button = new ToggleButton { Style = (Style)menu.FindResource("SizeOption"), Content = name, IsChecked = state.TaskSize == value };
                AutomationProperties.SetName(button, "卡片大小 · " + name);
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    menu.IsOpen = false;
                    button.IsChecked = true;
                    if (state.TaskSize == value) return;
                    state.TaskSize = value;
                    if (CardSizeChanged == null) Render();
                    else CardSizeChanged.Invoke();
                };
                sizes.Children.Add(button);
            }
            menu.HeaderRow(sizes);
        }
        if (!allowSorting) return menu;
        if (!full) menu.Divide();
        var ui = accounts?.ReminderUI;
        ui?.AddRecovery(menu);
        var selected = CurrentList;
        var target = accounts?.Reminders?.Target(selected);
        var create = menu.Add("新建列表", "\uE8F4", () => ManageList("createList", selected), ui?.CanCreateList == true);
        if (!create.IsEnabled) create.ToolTip = "需要已接入的新版 iCloud 个人清单";
        menu.Add(selecting ? "取消选择" : "选择提醒事项", "\uE930", () => SelectMode(!selecting));
        if (selected != null)
        {
            var section = menu.Add("新建分区", "\uE8FD", () => ManageList("createSection", selected),
                target is { Writable: true, Account.CanManage: true, List.SectionsLoaded: true, List.Version: not null });
            if (!section.IsEnabled) section.ToolTip = "当前清单不支持原生分区";
        }
        var sort = menu.Add("排序方式", "\uE8CB");
        foreach (var (mode, name) in new[] { (TaskOrder.Manual, "手动"), (TaskOrder.Due, "截止日期"),
            (TaskOrder.Created, "创建日期"), (TaskOrder.Priority, "优先级"), (TaskOrder.Title, "标题") })
        {
            var choice = new MenuItem { Header = name, IsChecked = state.TaskSort == mode };
            choice.Click += (_, _) =>
            {
                state.TaskSort = mode;
                state.ReverseTaskSort = false;
                Render();
                SortChanged?.Invoke();
            };
            sort.Items.Add(choice);
        }
        if (state.TaskSort != TaskOrder.Manual)
        {
            sort.Items.Add(new Separator());
            var reverse = new MenuItem { Header = "反向排序", IsChecked = state.ReverseTaskSort };
            reverse.Click += (_, _) => { state.ReverseTaskSort = !state.ReverseTaskSort; Render(); SortChanged?.Invoke(); };
            sort.Items.Add(reverse);
        }
        if (!CompletedOnly)
            menu.Add(expanded ? "隐藏完成项目" : "显示完成项目", expanded ? "\uED1A" : "\uE7B3", ToggleCompleted);
        if (full && smartList == TaskFilter.Today)
            menu.Add("按时段分组", run: () =>
            {
                if (!CloseInline()) return;
                splitToday = !splitToday;
                ResetGroups();
                Render();
            }).IsChecked = splitToday;
        if (selected != null)
        {
            menu.Divide();
            menu.Add("删除列表", "\uE74D", () => ManageList("deleteList", selected),
                target is { Writable: true, Account.CanManage: true, List.Version: not null }, destructive: true);
        }
        return menu;
    }

    internal void ToggleCompleted()
    {
        if (full && (CompletedOnly || !CloseInline())) return;
        expanded = !expanded;
        Render();
        if (full) NavigationChanged?.Invoke();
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
                return sorted.ThenBy(t => ScheduledDay(t) == null)
                    .ThenBy(t => (reverse ? -1 : 1) * ScheduledDay(t)?.DayNumber)
                    .ThenBy(t => (reverse ? -1 : 1) *
                        (t.UnresolvedReminder ? 0L : t.RemindAt?.LocalDateTime.TimeOfDay.Ticks ?? 0L));
        }
    }

    private Action? cancelDrag;
    private bool redrawAfterDrag;
    internal bool IsReordering => cancelDrag != null;

    private void AddGrip(DockPanel row, Todo item, Todo[] group)
    {
        var grip = new TextBlock { Text = "⠿", Width = 16, Cursor = Cursors.SizeNS, Focusable = true,
            Foreground = (Brush)Resources["Secondary"], VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent, TextAlignment = TextAlignment.Center, Padding = new(0, 8, 0, 8),
            ToolTip = "拖动或按上、下键调整顺序" };
        AutomationProperties.SetName(grip, "调整顺序 · " + item.Title);
        row.Children.Add(grip);
        if (group.Length < 2) { grip.Visibility = Visibility.Hidden; return; }
        grip.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (cancelDrag != null) return;
            grip.Focus();
            if (!grip.CaptureMouse()) return;
            var rows = Rows.Children.OfType<DockPanel>().Where(p => p.Tag is Todo task && group.Contains(task)).ToArray();
            int start = Array.IndexOf(rows, row), current = start;
            if (start < 0) { grip.ReleaseMouseCapture(); return; }
            double initial = e.GetPosition(Rows).Y;
            double[] tops = rows.Select(r => r.TranslatePoint(new Point(), Rows).Y).ToArray();
            var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            bool moving = false;
            void Position(double pointer)
            {
                double delta = pointer - initial;
                if (!moving && Math.Abs(delta) < SystemParameters.MinimumVerticalDragDistance) return;
                if (!moving)
                {
                    moving = true;
                    Panel.SetZIndex(row, 10);
                    row.Background = (Brush)Resources["Hover"];
                }
                double top = Math.Clamp(tops[start] + delta, tops[0],
                    Math.Max(tops[0], tops[^1] + rows[^1].ActualHeight - row.ActualHeight));
                row.RenderTransform = new TranslateTransform(0, top - tops[start]);
                var next = start;
                while (next > 0 && top < tops[next - 1] + rows[next - 1].ActualHeight / 2) next--;
                while (next < rows.Length - 1 && top + row.ActualHeight > tops[next + 1] + rows[next + 1].ActualHeight / 2) next++;
                if (current == next) return;
                current = next;
                for (int i = 0; i < rows.Length; i++)
                {
                    if (i == start) continue;
                    double offset = i >= current && i < start ? row.ActualHeight : i > start && i <= current ? -row.ActualHeight : 0;
                    var transform = new TranslateTransform(0, offset);
                    var old = rows[i].RenderTransform as TranslateTransform;
                    rows[i].RenderTransform = transform;
                    if (SystemParameters.ClientAreaAnimation)
                        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(old?.Y ?? 0, offset, TimeSpan.FromMilliseconds(125))
                            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                }
            }
            void Scroll(object? _, EventArgs args)
            {
                if (!grip.IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed) { End(false); return; }
                var y = Mouse.GetPosition(Viewport).Y;
                double speed = y < 22 ? y - 22 : y > Viewport.ActualHeight - 22 ? y - Viewport.ActualHeight + 22 : 0;
                if (moving && speed != 0)
                {
                    Viewport.ScrollToVerticalOffset(Viewport.VerticalOffset + Math.Clamp(speed * .4, -14, 14));
                    Position(Mouse.GetPosition(Rows).Y);
                }
            }
            void Move(object sender, MouseEventArgs args) { Position(args.GetPosition(Rows).Y); args.Handled = true; }
            void Up(object sender, MouseButtonEventArgs args) { args.Handled = true; End(true); }
            void Lost(object sender, MouseEventArgs args) => End(false);
            void End(bool commit)
            {
                if (cancelDrag == null) return;
                cancelDrag = null;
                timer.Stop();
                timer.Tick -= Scroll;
                grip.MouseMove -= Move;
                grip.MouseLeftButtonUp -= Up;
                grip.LostMouseCapture -= Lost;
                grip.ReleaseMouseCapture();
                Panel.SetZIndex(row, 0);
                row.Background = Brushes.Transparent;
                foreach (var p in rows) p.RenderTransform = Transform.Identity;
                if (redrawAfterDrag) { redrawAfterDrag = false; Render(); }
                if (commit && moving && current != start && rows[current].Tag is Todo target)
                    Reorder(item, target, group);
            }
            cancelDrag = () => End(false);
            grip.MouseMove += Move;
            grip.MouseLeftButtonUp += Up;
            grip.LostMouseCapture += Lost;
            timer.Tick += Scroll;
            timer.Start();
        };
        grip.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { cancelDrag?.Invoke(); e.Handled = true; return; }
            if (e.Key is not (Key.Up or Key.Down) || cancelDrag != null) return;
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
        if (book.Demo || accounts?.CanOpenTasks == true || accounts?.Reminders?.Active == true)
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
        SortChanged?.Invoke();
        Rows.Children.OfType<DockPanel>().FirstOrDefault(p => p.Tag is Todo t && t.Id == item.Id)?.Children[0].Focus();
    }
}
