using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;
using static WindowsCalendar.Desktop.CalendarTimeline;

namespace WindowsCalendar.Desktop;

internal partial class CalendarWindow : Window
{
    internal enum Period { Day, Week, Month, Year }
    private readonly CalendarBook book;
    private readonly PanelState state;
    private readonly AccountWorkspace? accounts;
    private readonly Action<EditorRequest> edit;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly HashSet<string> hidden = [];
    private Appointment[] events = [];
    private DateTime miniMonth;
    private DateTime today = DateTime.Today;
    private bool dark, closed;
    private double sidebarWidth = 180;
    private Action? updateNow;
    private static readonly DateTime MinDay = new(2, 1, 1), MaxDay = new(9998, 12, 31);
    internal Period View { get; private set; } = Period.Month;
    internal DateTime SelectedDay { get; private set; }
    private bool Active => !closed && !state.Privacy && (book.Demo || !state.Paused);
    private Brush Ink => (Brush)Resources["MacText"];
    private Brush Muted => (Brush)Resources["MacMuted"];
    private Brush Rule => (Brush)Resources["MacBorder"];
    private Brush Red => Palette.Color(dark ? "#FF6961" : "#FF3B30");
    private Brush Blue => (Brush)Resources["MacBlue"];
    private Brush Weekend => Palette.Color(dark ? "#242426" : "#F8F8F9");

    internal CalendarWindow(CalendarBook book, PanelState state, AccountWorkspace? accounts,
        Action<EditorRequest> edit, Action settings, DateTime? day)
    {
        this.book = book;
        this.state = state;
        this.accounts = accounts;
        this.edit = edit;
        SelectedDay = Limit(day ?? DateTime.Today);
        miniMonth = MonthStart(SelectedDay);
        InitializeComponent();
        dark = Palette.ResolveDark(state.Theme);
        MacFrame.Prepare(this, 38, dark);
        OpenSettings.Click += (_, _) => { if (Active) settings(); };
        ShowSidebar.Click += (_, _) => ToggleSidebar();
        AddEvent.Click += (_, _) => Create(SelectedDay);
        Jump.Click += (_, _) => ShowJump(DateEntry.Visibility != Visibility.Visible);
        JumpGo.Click += (_, _) => NavigateDate();
        JumpCancel.Click += (_, _) => ShowJump(false);
        DateText.TextChanged += (_, _) => DateBorder.BorderBrush = ParseDate(out _) ? Blue : Red;
        CalendarRoot.SizeChanged += (_, _) => FitSidebar();
        Sidebar.SizeChanged += (_, _) => FitSidebar();
        Today.Click += (_, _) => GoTo(DateTime.Today);
        Back.Click += (_, _) => Step(-1);
        Forward.Click += (_, _) => Step(1);
        MiniBack.Click += (_, _) => StepMini(-1);
        MiniNext.Click += (_, _) => StepMini(1);
        MiniTitle.Click += (_, _) => ChangePeriod(Period.Month, miniMonth);
        foreach (RadioButton choice in Periods.Children)
            choice.Click += (_, _) => ChangePeriod((Period)Periods.Children.IndexOf(choice), SelectedDay);
        Search.TextChanged += (_, _) => { if (Active) { searchLimit = 80; ResultsScroll.ScrollToHome(); RenderSearch(); } };
        ClearSearch.Click += (_, _) => { Search.Clear(); Search.Focus(); };
        PreviewKeyDown += KeyPressed;
        edgeScroll.Tick += AutoScroll;
        Deactivated += (_, _) => StopDrag();
        Page.PreviewMouseWheel += PageWheel;
        Page.SizeChanged += (_, _) =>
        {
            if (View == Period.Month && (MonthLines() != monthLines || compactMonth != (Page.ActualWidth < 572)) ||
                View == Period.Year && YearColumns() != yearColumns) RenderPage();
        };
        clock.Tick += (_, _) =>
        {
            if (!Active) return;
            if (DateTime.Today != today) RefreshData();
            else updateNow?.Invoke();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { clock.Start(); return; }
            clock.Stop();
            StopDrag();
            if (openMenu != null) openMenu.IsOpen = false;
            if (!Active) RefreshData();
        };
        Closed += (_, _) => { closed = true; StopDrag(); clock.Stop(); updateNow = null; };
        RefreshData();
    }

    private static DateTime Limit(DateTime date) => date < MinDay ? MinDay : date > MaxDay ? MaxDay : date.Date;
    private static DateTime MonthStart(DateTime day) => new(day.Year, day.Month, 1);
    private static DateTime WeekStart(DateTime day) => day.Date.AddDays(-((int)day.DayOfWeek + 6) % 7);
    private static bool IsWeekend(DateTime day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    private static string ShortDate(DateTime day) => day.ToString("M月d日 dddd", Dates.Chinese);

    private void FitSidebar()
    {
        if (Found.Visibility != Visibility.Visible)
        {
            SidebarColumn.MaxWidth = 304;
            ResultsColumn.Width = new GridLength(0);
            return;
        }
        // Keep seven date targets usable when the search pane and a wide,
        // user-resized sidebar are both present on a small screen.
        double width = CalendarRoot.ActualWidth > 0 ? CalendarRoot.ActualWidth : Width;
        SidebarColumn.MaxWidth = Math.Clamp(width - 596, 168, 304);
        double left = Sidebar.Visibility == Visibility.Visible ? SidebarColumn.ActualWidth : 0;
        ResultsColumn.Width = new GridLength(Math.Clamp(width - left - 426, 170, 215));
    }

    private void ShowJump(bool show)
    {
        show &= Active;
        Heading.Visibility = show ? Visibility.Hidden : Visibility.Visible;
        DateEntry.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            DateText.Text = SelectedDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateText.Focus();
            DateText.SelectAll();
        }
        else if (DateEntry.IsKeyboardFocusWithin) Jump.Focus();
    }

    private bool ParseDate(out DateTime date) =>
        DateTime.TryParseExact(DateText.Text.Trim(), ["yyyy-M-d", "yyyy/M/d", "yyyy年M月d日", "yyyyMMdd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date) && date >= MinDay && date <= MaxDay;

    private void NavigateDate()
    {
        if (!Active) return;
        if (ParseDate(out var date)) GoTo(date);
        else { DateText.Focus(); DateText.SelectAll(); }
    }

    private void StepMini(int delta)
    {
        miniMonth = MonthStart(Limit(miniMonth.AddMonths(delta)));
        RenderMini();
    }

    internal void Step(int delta)
    {
        GoTo(View switch
        {
            Period.Day => SelectedDay.AddDays(delta),
            Period.Week => SelectedDay.AddDays(7 * delta),
            Period.Month => SelectedDay.AddMonths(delta),
            _ => SelectedDay.AddYears(delta)
        });
    }

    internal void GoTo(DateTime day) => ChangePeriod(View, day);

    internal void ChangePeriod(Period period, DateTime day)
    {
        if (!Active) return;
        ShowJump(false);
        wheel = 0;
        if (period != View) timeline = null;
        View = period;
        int previousYear = SelectedDay.Year;
        SelectedDay = Limit(day);
        miniMonth = MonthStart(SelectedDay);
        if (book.Demo && previousYear != SelectedDay.Year)
        {
            LoadVisibleEvents();
            RenderSearch();
        }
        RenderMini();
        RenderPage();
    }

    internal void RefreshData()
    {
        if (closed) return;
        StopDrag();
        dark = Palette.ResolveDark(state.Theme);
        MacFrame.Theme(this, dark);
        if (!Active)
        {
            if (openMenu != null) openMenu.IsOpen = false;
            ShowJump(false);
            Search.Clear();
            Found.Visibility = ClearSearch.Visibility = Visibility.Collapsed;
            FitSidebar();
            events = [];
            selections.Clear();
            timeline = null;
            CalendarSources.Children.Clear();
            MiniGrid.Children.Clear();
            Page.Children.Clear();
            Results.Children.Clear();
            Coverage.Text = ResultsCaption.Text = "";
            updateNow = null;
            return;
        }
        var current = DateTime.Today;
        if (current != today)
        {
            if (SelectedDay == today)
            {
                SelectedDay = current;
                if (miniMonth == MonthStart(today)) miniMonth = MonthStart(current);
            }
            today = current;
        }
        RenderSources();
        LoadVisibleEvents();
        RenderMini();
        RenderSearch();
        RenderPage();
    }

    private void LoadVisibleEvents() =>
        events = book.DisplayEvents(SelectedDay).Where(e => !hidden.Contains(e.SourceId)).ToArray();

    private void ToggleSidebar()
    {
        bool hide = Sidebar.Visibility == Visibility.Visible;
        if (hide && SidebarColumn.ActualWidth > 0) sidebarWidth = SidebarColumn.ActualWidth;
        SidebarColumn.MinWidth = hide ? 0 : 168;
        SidebarColumn.Width = new GridLength(hide ? 0 : sidebarWidth);
        Sidebar.Visibility = Divider.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        AddEvent.Margin = new Thickness(hide ? 144 : 0, 0, 0, 0);
        FitSidebar();
    }

    private int wheel;
    private void PageWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || !Active || gesture != null ||
            View != Period.Month && Keyboard.Modifiers != ModifierKeys.Shift) return;
        e.Handled = true;
        if (Math.Sign(wheel) != Math.Sign(e.Delta)) wheel = 0;
        wheel += e.Delta;
        if (Math.Abs(wheel) < Mouse.MouseWheelDeltaForOneLine) return;
        Step(-Math.Sign(wheel));
        wheel = 0;
    }

    internal void MoveSelection(int offset)
    {
        if (!Active) return;
        var target = Limit(SelectedDay.AddDays(offset));
        if (selections.ContainsKey(target) && (View != Period.Month || target.Month == SelectedDay.Month))
            SelectDate(target);
        else GoTo(target);
        if (View == Period.Year && selections.TryGetValue(target, out var cell)) cell.BringIntoView();
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (!Active || e.Handled) return;
        switch (Keyboard.Modifiers, e.Key)
        {
            case (ModifierKeys.None, Key.Escape) when gesture != null: StopDrag(); break;
            case (ModifierKeys.None, Key.Left) when Page.IsKeyboardFocused: MoveSelection(-1); break;
            case (ModifierKeys.None, Key.Right) when Page.IsKeyboardFocused: MoveSelection(1); break;
            case (ModifierKeys.None, Key.Up) when Page.IsKeyboardFocused && View is Period.Month or Period.Year: MoveSelection(-7); break;
            case (ModifierKeys.None, Key.Down) when Page.IsKeyboardFocused && View is Period.Month or Period.Year: MoveSelection(7); break;
            case (ModifierKeys.None, Key.Enter) when Page.IsKeyboardFocused: ChangePeriod(Period.Day, SelectedDay); break;
            case (ModifierKeys.Control, >= Key.D1 and <= Key.D4):
                ChangePeriod((Period)(e.Key - Key.D1), SelectedDay);
                break;
            case (ModifierKeys.Control, Key.G): ShowJump(true); break;
            case (ModifierKeys.None, Key.Enter) when DateText.IsKeyboardFocusWithin: NavigateDate(); break;
            case (ModifierKeys.None, Key.Escape) when DateEntry.Visibility == Visibility.Visible: ShowJump(false); break;
            case (ModifierKeys.Control, Key.T): GoTo(DateTime.Today); break;
            case (ModifierKeys.Control, Key.N): Create(SelectedDay); break;
            case (ModifierKeys.None, Key.Home) when !Search.IsKeyboardFocusWithin && !DateText.IsKeyboardFocusWithin: GoTo(DateTime.Today); break;
            case (ModifierKeys.Control, Key.F): Search.Focus(); Search.SelectAll(); break;
            case (ModifierKeys.Control, Key.B): ToggleSidebar(); break;
            case (ModifierKeys.None, Key.Escape) when Search.Text.Length > 0:
                Search.Clear(); Today.Focus(); break;
            case (ModifierKeys.None, Key.Enter) when Search.IsKeyboardFocusWithin:
                if (Results.Children.OfType<Button>().FirstOrDefault() is { } first)
                    first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case (ModifierKeys.Control, Key.Left) or (ModifierKeys.None, Key.PageUp)
                when !Search.IsKeyboardFocusWithin && !DateText.IsKeyboardFocusWithin: Step(-1); break;
            case (ModifierKeys.Control, Key.Right) or (ModifierKeys.None, Key.PageDown)
                when !Search.IsKeyboardFocusWithin && !DateText.IsKeyboardFocusWithin: Step(1); break;
            default: return;
        }
        e.Handled = true;
    }

    private void RenderPage()
    {
        StopDrag();
        Page.Children.Clear();
        selections.Clear();
        updateNow = null;
        if (!Active) return;
        ((RadioButton)Periods.Children[(int)View]).IsChecked = true;
        var start = View switch
        {
            Period.Week => WeekStart(SelectedDay),
            Period.Month => MonthStart(SelectedDay),
            Period.Year => new DateTime(SelectedDay.Year, 1, 1),
            _ => SelectedDay
        };
        var end = View switch
        {
            Period.Week => start.AddDays(7),
            Period.Month => start.AddMonths(1),
            Period.Year => start.AddYears(1),
            _ => start.AddDays(1)
        };
        Heading.Inlines.Clear();
        Heading.Inlines.Add(new Run($"{start:yyyy}年") { FontWeight = FontWeights.Normal });
        var caption = View switch
        {
            Period.Year => "",
            Period.Day => $"{start:M月d日}",
            Period.Week when end.AddDays(-1).Year != start.Year => $" {start:M月} – {end.AddDays(-1):yyyy年M月}",
            Period.Week when end.AddDays(-1).Month != start.Month => $" {start:M月} – {end.AddDays(-1):M月}",
            _ => $"{start:M月}"
        };
        Heading.Inlines.Add(new Run(caption) { FontWeight = FontWeights.SemiBold });
        if (View == Period.Day)
            Heading.Inlines.Add(new Run($"  {start.ToString("dddd", Dates.Chinese)}")
                { FontSize = 16, Foreground = Muted });
        var label = "日周月年"[(int)View];
        Back.ToolTip = "上一" + label + " (Ctrl+←)";
        Forward.ToolTip = "下一" + label + " (Ctrl+→)";
        RenderCoverage(start, end);
        switch (View)
        {
            case Period.Day: RenderTime(start, 1); break;
            case Period.Week: RenderTime(start, 7); break;
            case Period.Month: RenderMonth(start); break;
            case Period.Year: RenderYear(start); break;
        }
    }

    private void RenderCoverage(DateTime start, DateTime end)
    {
        var first = book.CoverageOn(DateOnly.FromDateTime(start));
        var last = book.CoverageOn(DateOnly.FromDateTime(end.AddDays(-1)));
        Coverage.Text = (first, last) switch
        {
            (CalendarCoverage.Complete, CalendarCoverage.Complete) => "",
            (CalendarCoverage.NotRead, _) => "尚未读取日历。可在左上角设置中连接账户。",
            (CalendarCoverage.OutsideRange, CalendarCoverage.OutsideRange)
                when book.CoverageOn(DateOnly.FromDateTime(SelectedDay)) == CalendarCoverage.OutsideRange
                    => "部分日期在已读取范围之外。",
            _ => "仅显示已读取的日程，部分日期可能不完整。"
        };
        Coverage.Visibility = Coverage.Text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    private TextBlock Text(string value, double size, Brush? color = null, FontWeight? weight = null) => new()
    {
        Text = value, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
        FontWeight = weight ?? FontWeights.Normal, Foreground = color ?? Ink, VerticalAlignment = VerticalAlignment.Center
    };

    private Button Clickable(object content, string name, Action action)
    {
        var button = new Button { Style = (Style)FindResource("CalendarButton"), Content = content };
        AutomationProperties.SetName(button, name);
        button.Click += (_, args) => { args.Handled = true; if (Active) action(); };
        return button;
    }

    private static void Place(Grid grid, UIElement element, int column, int row = 0, int columns = 1)
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        if (columns != 1) Grid.SetColumnSpan(element, columns);
        grid.Children.Add(element);
    }

    private static Grid Table(int columns, int rows = 1)
    {
        var grid = new Grid();
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new());
        return grid;
    }

    private void Create(DateTime day, TimeOnly? at = null, bool allDay = false)
    {
        if (Active && day >= MinDay && day <= MaxDay)
            edit(new EditorRequest(Day: day.Date, NewEvent: true, Clock: at, AllDay: allDay));
    }

    private ContextMenu? openMenu;
    private void TrackMenu(ContextMenu menu)
    {
        menu.Opened += (_, _) => { if (Active) openMenu = menu; else menu.IsOpen = false; };
        menu.Closed += (_, _) => { if (openMenu == menu) openMenu = null; };
    }

    private void BindCreation(FrameworkElement host, DateTime day, bool allDay = false, Func<double, TimeOnly>? time = null)
    {
        host.Tag = day;
        var menu = new AppMenu();
        TimeOnly? clockAtClick = null;
        var add = menu.Add($"新建日程 · {day:M月d日}", "\uE787", () => Create(day, clockAtClick, allDay));
        host.ContextMenu = menu;
        TrackMenu(menu);
        host.ContextMenuOpening += (_, e) =>
        {
            if (e.Handled || !Active) { e.Handled = true; return; }
            if (ButtonAt(e.OriginalSource)?.Tag is Appointment) return;
            clockAtClick = e.CursorTop < 0 ? null : time?.Invoke(Mouse.GetPosition(host).Y);
            add.Header = $"新建日程 · {day:M月d日}" + (clockAtClick is { } clock ? $" {clock:HH:mm}" : "");
        };
        host.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.Handled || !Active || ButtonAt(e.OriginalSource)?.Tag is Appointment || e.ClickCount != 2) return;
            e.Handled = true;
            Create(day, time?.Invoke(e.GetPosition(host).Y), allDay);
        };
        host.Unloaded += (_, _) => menu.IsOpen = false;
    }

    private static Button? ButtonAt(object source)
    {
        var node = source as DependencyObject;
        while (node != null)
        {
            if (node is Button button) return button;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : (node as FrameworkContentElement)?.Parent;
        }
        return null;
    }

    private Button EventButton(Appointment item, UIElement content, bool fromSearch = false)
    {
        bool IsCurrent() => Active && !hidden.Contains(item.SourceId) &&
            book.Events.Any(e => e.Id == item.Id && e.SourceId == item.SourceId && e.Revision == item.Revision);
        void Open(EditorRequest request)
        {
            if (!IsCurrent()) return;
            if (fromSearch)
            {
                GoTo(Start(item));
                if (!item.AllDay) timeline?.ScrollToVerticalOffset(Math.Max(0, Start(item).TimeOfDay.TotalHours - 1) * Hour);
            }
            edit(book.Demo && item.Recurring ? request with { Occurrence = Start(item) } : request);
        }
        string caption = $"{item.Title}\n{item.SourceName} · {TimeLabel(item)}";
        var button = Clickable(content, caption, () => Open(new(Id: item.Id, Revision: item.Revision)));
        button.Tag = item;
        button.ToolTip = caption;
        ToolTipService.SetInitialShowDelay(button, 480);
        // Calendar views can contain hundreds of events. Build the full actions
        // only for the item that is actually about to open a context menu.
        void PrepareMenu()
        {
            if (button.ContextMenu != null || !IsCurrent()) return;
            (bool Edit, bool Delete, bool Move) actions = book.Demo ? (!item.Recurring, !item.Recurring, !item.Recurring) :
                accounts?.CanOpenCalendars == true && !item.SourceId.StartsWith("ics:", StringComparison.Ordinal)
                    ? accounts.CalendarActions(item.Id) : default;
            ItemMenus.Attach(button, item.Id, item.Revision, item.Title, item.SourceId, true,
                actions.Edit, actions.Delete, actions.Move, Open, active: IsCurrent);
            if (button.ContextMenu != null) TrackMenu(button.ContextMenu);
        }
        button.PreviewMouseRightButtonDown += (_, _) => PrepareMenu();
        button.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) PrepareMenu();
        };
        return button;
    }

    private static string TimeLabel(Appointment item) => item.AllDay ? "全天" :
        item.Start == item.End ? $"{Start(item):HH:mm}" :
        Start(item).Date == End(item).Date ? $"{Start(item):HH:mm}–{End(item):HH:mm}" :
        $"{Start(item):M月d日 HH:mm} – {End(item):M月d日 HH:mm}";
}
