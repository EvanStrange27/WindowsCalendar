using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal enum FullApp { Calendar, Reminders, Notes }

internal sealed partial class PanelWindow
{
    internal event Action<FullApp, DateTime?>? FullRequested;
    private Action? pendingDay;
    private readonly DispatcherTimer singleClick = new()
        { Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime) };

    private void DeferDay(DateTime day, IReadOnlyList<Entry> entries)
    {
        singleClick.Stop();
        pendingDay = () => { if (!state.Privacy && (book.Demo || !state.Paused)) DayDetails(day, entries); };
        singleClick.Tick -= DispatchDay;
        singleClick.Tick += DispatchDay;
        singleClick.Start();
    }

    private void DispatchDay(object? sender, EventArgs e)
    {
        singleClick.Stop();
        var action = pendingDay;
        pendingDay = null;
        action?.Invoke();
    }

    internal static bool Interactive(object original, FrameworkElement root, bool allowDay = false)
    {
        DependencyObject? p = original as DependencyObject;
        while (p != null && p != root)
        {
            if (p is ButtonBase { Tag: DateTime } && allowDay) return false;
            if (p is ButtonBase or TextBoxBase or Selector or ScrollBar or Thumb or Hyperlink or
                FrameworkElement { Tag: Todo } || p is FrameworkElement { Cursor: { } cursor } && cursor == Cursors.SizeNS)
                return true;
            p = p is Visual ? VisualTreeHelper.GetParent(p) : LogicalTreeHelper.GetParent(p);
        }
        return false;
    }

    private void BindFullWindow(FrameworkElement root, FullApp app, CalendarCard? calendar = null)
    {
        root.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2 || FullRequested == null || state.Privacy || !book.Demo && state.Paused && app != FullApp.Notes ||
                Interactive(e.OriginalSource, root, app == FullApp.Calendar)) return;
            e.Handled = true;
            dragFrom = null;
            singleClick.Stop();
            pendingDay = null;
            FullRequested(app, calendar?.Hit(e.GetPosition(root)).Day);
        };
    }

    private void BindDayMenu(CalendarCard card)
    {
        var root = card.Root;
        var context = new AppMenu();
        var when = new CalendarHit(rendered.Date);
        var create = context.Add("新建日程", "\uE787", () =>
        {
            if (state.Privacy || !book.Demo && state.Paused) return;
            Edit?.Invoke(new(Day: when.Day, NewEvent: true, Clock: when.Clock));
        });
        root.ContextMenu = context;
        root.ContextMenuOpening += (_, e) =>
        {
            if (e.Handled) return;
            for (var node = e.OriginalSource as DependencyObject; node != null && node != root;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (ContextMenuService.GetContextMenu(node) != null) return;
            if (state.Privacy || !book.Demo && state.Paused) { e.Handled = true; return; }
            when = card.Hit(Mouse.GetPosition(root));
            create.Header = $"新建日程 · {when.Day:M月d日}" + (when.Clock is { } clock ? $" {clock:HH:mm}" : "");
        };
        root.Unloaded += (_, _) => context.IsOpen = false;
    }
}
