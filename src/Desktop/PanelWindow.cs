using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed partial class PanelWindow : Window
{
    private readonly CalendarBook book;
    private readonly PanelState state;
    private readonly TaskCard tasks;
    internal TaskCard Tasks => tasks;
    private readonly NotesStore notes;
    internal event Action<string?, bool>? NoteRequested;
    private readonly AccountWorkspace? accounts;
    private bool CanBrowseCalendar => !state.Privacy && (book.Demo || !state.Paused && accounts?.CanOpenCalendars == true);
    private readonly Action menu;
    private DateTime month = DateTime.Today;
    private DateTime rendered;
    private bool dark;
    private const int TasksTop = 424;
    public Size LogicalSize => new(state.Layout == 4 ? 819 : 395, TasksTop + tasks.CardHeight);
    public bool OnDesktop { get; private set; }
    internal bool Dragging { get; private set; }
    public event Action? Changed;
    public event Action<EditorRequest>? Edit;
    public event Action<Todo>? ToggleTask;
    internal event Action<SourceKind>? Connect;

    public PanelWindow(CalendarBook book, PanelState state, Action menu, bool allowDesktop, AccountWorkspace? accounts = null,
        SavedConnections? preferences = null, NotesStore? notes = null)
    {
        this.notes = notes ?? new NotesStore();
        this.accounts = accounts;
        this.book = book;
        this.state = state;
        this.menu = menu;
        Title = book.Demo ? "WindowsCalendar · 离线演示" : "WindowsCalendar";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = !allowDesktop;
        ShowActivated = false;
        tasks = new TaskCard(book, state, menu, accounts, preferences);
        tasks.SortChanged += () => Changed?.Invoke();
        tasks.CardSizeChanged += () =>
        {
            RefreshView();
            Changed?.Invoke();
        };
        tasks.Edit += request => Edit?.Invoke(request);
        tasks.ToggleTask += item => ToggleTask?.Invoke(item);
        tasks.ConnectRequested += () => RequestConnection(SourceKind.Outlook);
        tasks.ConnectRemindersRequested += () => RequestConnection(SourceKind.Reminders);
        SourceInitialized += (_, _) =>
        {
            OnDesktop = allowDesktop && !state.Compatibility && DesktopLayer.Attach(this);
            RefreshView();
        };
        MouseRightButtonUp += (_, e) =>
        {
            for (var node = e.OriginalSource as DependencyObject; node is Visual; node = VisualTreeHelper.GetParent(node))
                if (node is FrameworkElement { ContextMenu: not null }) return;
            e.Handled = true;
            menu();
        };
        MouseLeftButtonDown += BeginPanelDrag;
        MouseMove += DragPanel;
        PreviewMouseLeftButtonUp += (_, _) => dragFrom = null;
        BindFullWindow(tasks, FullApp.Reminders);
        state.CalendarDisplay.Changed += RefreshCalendars;
        Closed += (_, _) =>
        {
            state.CalendarDisplay.Changed -= RefreshCalendars;
            singleClick.Stop();
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (new WindowInteropHelper(this).Handle != 0) state.Position(this);
        });
        StateChanged += (_, _) =>
        {
            if (OnDesktop && WindowState == WindowState.Minimized)
                Dispatcher.BeginInvoke(() => { WindowState = WindowState.Normal; DesktopLayer.Lower(this); });
        };
        state.Position(this);
        new WindowInteropHelper(this).EnsureHandle();
    }

    private void RequestConnection(SourceKind kind)
    {
        if (book.Demo || state.Privacy || state.Paused) return;
        if (kind == SourceKind.ICloud ? book.EventsReadAt == null : book.TaskList == null)
            Connect?.Invoke(kind);
    }

    private Point? dragFrom;
    private void BeginPanelDrag(object sender, MouseButtonEventArgs e)
    {
        dragFrom = state.Locked || e.ClickCount != 1 || Interactive(e.OriginalSource, this) ? null : e.GetPosition(this);
    }

    private void DragPanel(object sender, MouseEventArgs e)
    {
        if (dragFrom is not { } start || state.Locked || e.LeftButton != MouseButtonState.Pressed || Mouse.Captured != null) return;
        var movement = e.GetPosition(this) - start;
        if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragFrom = null;
        Dragging = true;
        try { DragMove(); }
        finally { Dragging = false; }
        state.Capture(this);
        state.Position(this);
        if (OnDesktop) DesktopLayer.Lower(this);
        Changed?.Invoke();
    }

    private int missedShellChecks;
    public void CheckLayer()
    {
        if (!OnDesktop) return;
        if (DesktopLayer.Lower(this)) missedShellChecks = 0;
        else if (++missedShellChecks >= 12)
        {
            DesktopLayer.Detach(this);
            OnDesktop = false;
            RefreshView();
        }
    }

    public void Tick()
    {
        var now = DateTime.Now;
        if (now.Date != rendered.Date && month.Year == rendered.Year && month.Month == rendered.Month)
            month = now.Date;
        if (now.Date != rendered.Date || now.Minute != rendered.Minute || now.Hour != rendered.Hour ||
            dark != Palette.ResolveDark(state.Theme)) RefreshView();
    }

    public void RefreshView() => RenderAt(DateTime.Now);

    private void RefreshCalendars()
    {
        singleClick.Stop();
        pendingDay = null;
        RefreshView();
    }

    internal void RenderAt(DateTime now)
    {
        if (state.Privacy || state.Paused) ItemMenus.ClearCut();
        else if (tasks.IsReordering) return;
        rendered = now;
        dark = Palette.ResolveDark(state.Theme);
        var emptyMessage = book.CoverageOn(DateOnly.FromDateTime(rendered)) switch
        {
            CalendarCoverage.NotRead => state.Privacy ? "已隐藏内容" : state.Paused ? "已暂停读取" : "iCloud 未读取",
            CalendarCoverage.OutsideRange => "今天未读取",
            CalendarCoverage.Partial => "本次有日程未显示",
            _ => null
        };
        var display = state.CalendarDisplay;
        var entries = display.Events(book, rendered).Concat(display.Reminders(book)).Select(e => new Entry(state.Privacy ? "忙碌" :
            e.SourceId == CalendarVisibility.Scheduled ? (accounts?.Reminders?.Item(e.Id)?.Completed == true ? "◉ " : "○ ") + e.Title :
            e.Recurring && e.Holiday == HolidayKind.None ? "↻ " + e.Title : e.Title,
            e.AllDay ? e.Start.Date : e.Start.LocalDateTime, e.AllDay ? e.End.Date : e.End.LocalDateTime,
            e.AllDay, new Source(e.SourceId, state.Privacy ? "日历" : e.SourceName,
                e.Accent ?? (e.SourceId == "cal_work" ? "#2489DC" : "#E12648")), e.Id,
                state.Privacy ? "" : e.Location ?? "",
                state.Privacy || e.Holiday != HolidayKind.None ? "" :
                    ReminderText.Describe(e.ReminderMinutes, e.UnresolvedReminder, e.Recurring),
                e.Recurring ? e.SeriesId : null)
            {
                Kind = state.Privacy ? HolidayKind.None : e.Holiday,
                DayMarkColor = state.Privacy ? null : e.DayMarkColor
            }).ToArray();
        var canvas = new Canvas { Width = LogicalSize.Width, Height = LogicalSize.Height };
        void Place(FrameworkElement element, double x, double y)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, y);
            canvas.Children.Add(element);
        }
        void Add(Variant variant, double x = 0, double y = 0)
        {
            var connect = !book.Demo && !state.Privacy && !state.Paused && book.EventsReadAt == null && entries.Length == 0 &&
                variant is Variant.Summary or Variant.Agenda or Variant.ShortTimeline or Variant.Week;
            var widget = new CalendarCard(variant, month, rendered, entries,
                day =>
                {
                    if (variant == Variant.Month && FullRequested != null) DeferDay(day, entries);
                    else DayDetails(day, entries);
                }, item =>
                {
                    if (state.Privacy || !book.Demo && state.Paused || !display.Visible(item.Source.Scope)) return;
                    if (item.Source.Scope == CalendarVisibility.Scheduled)
                    {
                        if (accounts?.Reminders?.Item(item.Id) is { } reminder && (!reminder.Completed || display.CompletedReminders))
                            accounts.ReminderUI?.Open(reminder);
                        return;
                    }
                    Edit?.Invoke(new(Id: item.Id, Occurrence: book.Demo ? item.Start : null));
                },
                delta => { month = month.AddMonths(delta); RefreshView(); }, menu, dark,
                showMonthDots: !state.Privacy && !book.Demo && entries.Length > 0,
                opacity: state.Opacity, emptyDay: emptyMessage, mondayFirst: display.MondayFirst,
                connection: connect ? new SourcePrompt(SourceKind.ICloud, dark,
                    () => RequestConnection(SourceKind.ICloud), accounts?.CloudHint) : null,
                entryMenu: (button, item) =>
                {
                    if (state.Privacy) return;
                    if (item.Source.Scope == CalendarVisibility.Scheduled)
                    {
                        if (accounts?.Reminders?.Item(item.Id) is { } current && accounts.ReminderUI is { } ui)
                        {
                            button.ContextMenuOpening += (_, args) =>
                            {
                                if (state.Privacy || state.Paused || !display.Visible(CalendarVisibility.Scheduled) ||
                                    current.Completed && !display.CompletedReminders || accounts.Reminders.Item(item.Id) != current)
                                    args.Handled = true;
                            };
                            ui.Attach(button, current);
                        }
                        return;
                    }
                    bool available = CanBrowseCalendar && !IsSubscription(item);
                    var eventItem = book.Events.First(e => e.Id == item.Id);
                    (bool Edit, bool Delete, bool Move) actions = book.Demo ?
                        (eventItem.Options?.Repeat == null ? (true, true, true) : default) :
                        available ? accounts!.CalendarActions(item.Id) : default;
                    ItemMenus.Attach(button, item.Id, eventItem.Revision, item.Title, item.Source.Scope, true,
                        actions.Edit, actions.Delete, actions.Move, request =>
                        {
                            if (display.Visible(item.Source.Scope) && (available || !request.Direct && !state.Privacy && !state.Paused))
                                Edit?.Invoke(book.Demo ? request with { Occurrence = item.Start } : request);
                        }, active: () => !state.Privacy && display.Visible(item.Source.Scope) && (!available || CanBrowseCalendar));
                }, openToday: () => TodayRequested?.Invoke());
            var size = CalendarCard.Sizes[(int)variant];
            widget.Root.Width = size.Width;
            widget.Root.Height = size.Height;
            BindDayMenu(widget);
            if (variant == Variant.Month) BindFullWindow(widget.Root, FullApp.Calendar, widget);
            Place(widget.Root, x, y);
        }
        switch (state.Layout)
        {
            case 5:
                Add(Variant.Month);
                Place(CreateNotesCard(), 212, 0);
                Add(Variant.Summary, 0, 212);
                break;
            case 2: Add(Variant.Agenda); break;
            case 3: Add(Variant.ShortTimeline); break;
            case 4:
                Add(Variant.Week);
                Add(Variant.Month, 0, 424);
                Add(Variant.Date, 212, 424);
                break;
            default:
                Add(Variant.Month);
                Add(state.Layout == 1 ? Variant.Compact : Variant.Date, 212);
                Add(Variant.Summary, 0, 212);
                break;
        }
        if (tasks.Parent is Canvas previous) previous.Children.Remove(tasks);
        Place(tasks, LogicalSize.Width - 395, TasksTop);
        Content = new Viewbox { Child = canvas };
        tasks.Render();
        state.Position(this);
    }

    internal event Action? TodayRequested;

    private NotesCard CreateNotesCard()
    {
        WindowsCalendar.ICloud.Reminders.CloudNote[]? archived = null;
        var owner = accounts?.Reminders?.DisplayOrder().FirstOrDefault(a => a.Number == 1).Account?.Saved?.Account;
        if (!state.Privacy && !state.Paused && owner != null && notes.Archive != null)
        {
            try { archived = notes.Archive.Preview(owner).Rows; }
            catch (Exception e) when (App.IsStorageError(e)) { }
        }
        var result = new NotesCard(notes, dark, state.Privacy, state.Opacity, (id, create) =>
        {
            if (state.Privacy || !book.Demo && (state.Paused ||
                accounts?.Reminders?.DisplayOrder().FirstOrDefault(a => a.Number == 1).Account?.Saved?.Account != owner)) return;
            NoteRequested?.Invoke(id, create);
        }, archived);
        BindFullWindow(result, FullApp.Notes);
        var menu = new AppMenu();
        if (!state.Privacy)
        {
            menu.Add("新建备忘录", "\uE70F", () => NoteRequested?.Invoke(null, true), notes.Available || archived != null);
            menu.Add("打开备忘录", "\uE8A5", () => FullRequested?.Invoke(FullApp.Notes, null));
            menu.Divide();
        }
        menu.Add("设置", "\uE713", this.menu);
        result.ContextMenu = menu;
        result.Unloaded += (_, _) => menu.IsOpen = false;
        return result;
    }

    internal void RefreshNotes()
    {
        if (state.Layout != 5 || Content is not Viewbox { Child: Canvas canvas } ||
            canvas.Children.OfType<NotesCard>().FirstOrDefault() is not { } existing) return;
        var card = CreateNotesCard();
        Canvas.SetLeft(card, 212);
        Canvas.SetTop(card, 0);
        canvas.Children.Remove(existing);
        canvas.Children.Add(card);
    }

    private static bool IsSubscription(Entry item) => item.Source.Scope.StartsWith("ics:", StringComparison.Ordinal);

    private void DayDetails(DateTime day, IReadOnlyList<Entry> entries)
    {
        if (state.Privacy) return;
        var coverage = book.CoverageOn(DateOnly.FromDateTime(day));
        bool reminders = entries.Any(item => item.Source.Scope == CalendarVisibility.Scheduled && item.On(day));
        if (CanBrowseCalendar && !reminders && !entries.Any(item => IsSubscription(item) && item.On(day)) &&
            (book.Demo || coverage is CalendarCoverage.Complete or CalendarCoverage.Partial))
        {
            Edit?.Invoke(new(Day: day, Partial: coverage == CalendarCoverage.Partial));
            return;
        }
        if (!reminders && coverage == CalendarCoverage.NotRead) { menu(); return; }
        var lines = entries.Where(e => e.On(day)).OrderBy(e => e.Start)
            .Select(e => $"{e.TimeRange}    {e.Title}  ·  {e.Source.Name}" +
                (e.Reminder.Length > 0 ? $"  ·  {e.Reminder}" : "")).ToList();
        if (coverage == CalendarCoverage.OutsideRange)
            lines.Add("此日期超出上次读取的范围。");
        else if (coverage == CalendarCoverage.Partial)
            lines.Add("部分日程未显示，请检查日历与订阅的读取状态。");
        MessageBox.Show(string.Join("\n", lines.DefaultIfEmpty("当日没有日程")), day.ToString("D", Dates.Chinese));
    }
}
