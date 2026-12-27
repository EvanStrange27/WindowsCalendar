using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud;
using WindowsCalendar.Storage;
using static WindowsCalendar.Desktop.CalendarTimeline;

internal static class MacCalendarChecks
{
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T element) yield return element;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Render(CalendarWindow window, string? path = null, string name = "month",
        double width = 935, double height = 598)
    {
        var element = (FrameworkElement)window.Content;
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        if (path == null) return;
        var image = new RenderTargetBitmap((int)width * 2, (int)height * 2, 192, 192, PixelFormats.Pbgra32);
        image.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(path, "mac-calendar-" + name + ".png"));
        encoder.Save(output);
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static void Toggle(CheckBox box) =>
        ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box)).Toggle();
    private static void Choose(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    internal static void Run(Action<bool, string> check, string? path)
    {
        var day = new DateTime(2030, 1, 1);
        Appointment Event(string id, int minute, int duration = 30, bool allDay = false)
        {
            DateTimeOffset start = DateTime.SpecifyKind(day.AddMinutes(minute), DateTimeKind.Local);
            return new(id, id, start, start.AddMinutes(duration), "fixture", "日历", allDay);
        }
        var events = new[]
        {
            Event("early", 0, 30), Event("cross", -15, 45), Event("all", 0, 1440, true),
            Event("point", 30, 0), Event("next", 1440, 60), Event("until", 1439, 1),
            Event("overlap", 10, 30), Event("touch", 60, 30)
        };
        var lanes = Arrange(events, day, day.AddDays(1), 60);
        check(lanes.Count == 6 && lanes.Single(l => l.Item.Id == "cross").Top == 0 &&
            lanes.Single(l => l.Item.Id == "point").Height == 17 &&
            lanes.Single(l => l.Item.Id == "until").Top + 17 == 1440, "Clip overnight and point events to a single day");
        check(lanes.Single(l => l.Item.Id == "early").Columns == 3 &&
            lanes.Single(l => l.Item.Id == "touch").Columns == 1 &&
            lanes.Single(l => l.Item.Id == "point").Span == 2, "Give back empty lanes after simultaneous events end");
        check(lanes.All(a => lanes.Where(b => a != b).All(b => a.Top >= b.Top + b.Height ||
            a.Top + a.Height <= b.Top || a.Column + a.Span <= b.Column || b.Column + b.Span <= a.Column)),
            "Short events never cover adjacent targets");
        var strips = Strips([Event("all", -1440, 3 * 1440, true), Event("timed", 23 * 60, 60),
            Event("late", 23 * 60 + 45, 60)], day, 7);
        check(strips[0].Day == 0 && strips[0].Days == 2 && strips.Count == 4 &&
            strips.Count(s => s.Item.Id == "late") == 2 && strips.Count(s => s.Item.Id == "timed") == 1,
            "Week strips continue overnight but stop at an exclusive midnight");
        check(CalendarWindow.TimeAt(0) == TimeOnly.MinValue &&
            CalendarWindow.TimeAt(56 * 14.74) == new TimeOnly(14, 30) &&
            CalendarWindow.TimeAt(24 * 56) == new TimeOnly(23, 45), "Quarter-hour pointer position stays in its own day");

        check(CalendarWindow.Slot(day, 7, new Point(250, 56 * 9.6), 700, false) == day.AddDays(2).AddMinutes(570) &&
            CalendarWindow.Slot(day, 7, new Point(700, 56 * 24), 700, false) == day.AddDays(6).AddMinutes(1425) &&
            CalendarWindow.Slot(day, 1, new Point(0, 56 * 24), 700, true) == day.AddDays(1),
            "Press within a civil date and extend the last quarter to midnight");
        var origin = new Point(50, 56 * 9 + 6);
        check(CalendarWindow.ShiftTarget(day, 7, origin, new Point(250, origin.Y + 2), 700) == day.AddDays(2).AddHours(9),
            "Moving sideways through a rounding boundary does not change the clock");
        var anchor = day.AddHours(10);
        var earlier = CalendarWindow.RangeRequest(anchor, day.AddHours(8), null, false);
        check(earlier is { NewEvent: true, Id: null, Direct: false } && earlier.Day == day &&
            earlier.Clock == new TimeOnly(8, 0) && earlier.Duration == TimeSpan.FromHours(2),
            "Select an interval backwards without writing");
        var overnight = CalendarWindow.RangeRequest(day.AddMinutes(1425), day.AddMinutes(1455), null, false);
        check(overnight is { NewEvent: true } && overnight.Clock == new TimeOnly(23, 45) &&
            overnight.Duration == TimeSpan.FromMinutes(30), "Extend a selection across midnight");
        var moving = Event("move", 600, 45) with { Revision = 7 };
        var moved = CalendarWindow.RangeRequest(anchor.AddMinutes(15), anchor.AddDays(1).AddMinutes(30), moving, false);
        check(moved is { Id: "move", Revision: 7, Direct: false, NewEvent: false } &&
            moved.Day == day.AddDays(1) && moved.Clock == new TimeOnly(10, 15) && moved.Duration == TimeSpan.FromMinutes(45),
            "Moving a timed event retains its offset, duration, revision and opens an editor preview");
        var longer = CalendarWindow.RangeRequest(anchor.AddMinutes(45), anchor.AddHours(2), moving, true);
        check(longer is { Id: "move", Direct: false } && longer.Day == day && longer.Clock == new TimeOnly(10, 0) &&
            longer.Duration == TimeSpan.FromHours(2), "Dragging the lower edge only changes the end time");
        check(CalendarWindow.RangeRequest(anchor, anchor, moving, false) == null &&
            CalendarWindow.RangeRequest(anchor, anchor.AddMinutes(45), moving, true) == null &&
            CalendarWindow.RangeRequest(anchor, anchor.AddDays(1), events[2], false) == null,
            "Ignore unchanged gestures and all-day items");

        var size = new Size(700, 500);
        check(CalendarWindow.DateAt(day, 7, 5, new Point(249, 251), size) == day.AddDays(16) &&
            CalendarWindow.DateAt(day, 7, 1, new Point(649, 56), size) == day.AddDays(6),
            "Locate the actual month row and the all-day column independently");
        var days = CalendarWindow.RangeRequest(day.AddDays(9), day.AddDays(5), null, false, true);
        check(days is { AllDay: true, NewEvent: true, Clock: null, Direct: false } &&
            days.Day == day.AddDays(5) && days.Duration == TimeSpan.FromDays(5),
            "All-day range creation includes the start and end cells of a backward cross-week drag");
        var segments = CalendarWindow.DateSegments(day, 7, 5, day.AddDays(5), day.AddDays(9));
        check(segments.SequenceEqual([(0, 5, 2), (1, 0, 3)]) &&
            CalendarWindow.DateSegments(day, 7, 1, day.AddDays(-2), day.AddDays(8)).Single() == (0, 0, 7),
            "A multi-day drag preview wraps between week rows and clips to the visible page");
        var retreat = Event("retreat", 0, 3 * 1440, true) with { Revision = 9 };
        var shift = CalendarWindow.RangeRequest(day.AddDays(1), day.AddDays(12), retreat, false, true);
        check(shift is { Id: "retreat", Revision: 9, Clock: null, AllDay: true, NewEvent: false, Direct: false } &&
            shift.Day == day.AddDays(11) && shift.Duration == TimeSpan.FromDays(3),
            "Move an entire multi-day event by grabbing its middle date");
        var evening = Event("evening", 1435, 75);
        var transferred = CalendarWindow.RangeRequest(day.AddDays(1), day.AddDays(6), evening, false, true);
        check(transferred is { Id: "evening", AllDay: false, Direct: false } && transferred.Day == day.AddDays(5) &&
            transferred.Clock == new TimeOnly(23, 55) && transferred.Duration == TimeSpan.FromMinutes(75),
            "Dragging the overnight continuation preserves the real start and duration");
        check(CalendarWindow.RangeRequest(day, day.AddDays(1), retreat with { End = retreat.Start }, false, true) == null &&
            CalendarWindow.RangeRequest(day, day.AddDays(1), retreat, true, true) == null &&
            CalendarWindow.RangeRequest(day, new DateTime(9998, 12, 31), retreat, false, true) == null &&
            CalendarWindow.RangeRequest(DateTime.MinValue, day, null, false, true) == null &&
            CalendarWindow.RangeRequest(day, DateTime.MaxValue, null, false, true) == null,
            "Reject malformed all-day spans and out-of-range date shifts before opening the editor");

        var state = new PanelState { Theme = ThemePreference.Light };
        var book = new CalendarBook(true, DateOnly.FromDateTime(DateTime.Today));
        var requests = new List<EditorRequest>();
        var window = new CalendarWindow(book, state, null, requests.Add, () => { }, DateTime.Today);
        Render(window, path);
        check(window.View == CalendarWindow.Period.Month && window.SelectedDay == DateTime.Today &&
            window.CalendarSources.Children.OfType<CheckBox>().Count() == 2, "Open the selected month with all local calendars");
        var firstEvent = Descendants<Button>(window.Page).First(b => b.Tag is Appointment);
        var appointment = (Appointment)firstEvent.Tag;
        Click(firstEvent);
        check(requests.Last().Id == appointment.Id && requests.Last().Revision == appointment.Revision &&
            !requests.Last().Direct, "Click opens details on the original local id and revision");
        firstEvent.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
            { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent });
        check(firstEvent.ContextMenu is AppMenu && firstEvent.ContextMenu.Items.OfType<MenuItem>()
            .Any(option => option.Header as string == "移至日历…"), "Event uses the shared action menu");
        var another = Descendants<Border>(window.Page).First(b => b.Tag is DateTime date && date != DateTime.Today);
        var menu = (AppMenu)another.ContextMenu;
        Choose(menu.Items.OfType<MenuItem>().Single());
        check(requests.Last().NewEvent && requests.Last().Day == (DateTime)another.Tag &&
            requests.Last().Clock == null, "Month context menu chooses the pointed date");
        Click(window.AddEvent);
        check(requests.Last().Day == DateTime.Today, "Toolbar add uses the selected day");
        Click((RadioButton)window.Periods.Children[1]);
        Render(window, path, "week");
        check(window.View == CalendarWindow.Period.Week &&
            Descendants<Grid>(window.Page).Count(c => c.Tag is DateTime && c.ContextMenu is AppMenu) == 7,
            "Week exposes seven independent time columns");
        var weekly = Descendants<Button>(window.Page).First(c => c.Tag is Appointment { AllDay: false });
        Click(weekly);
        check(requests.Last().Id == ((Appointment)weekly.Tag).Id && requests.Last().Duration == null &&
            requests.Last().Day == null, "A regular click on a weekly timed item opens details without moving it");
        var allDayArea = Descendants<Border>(window.Page).First(c => c.Tag is DateTime);
        var timeArea = Descendants<Grid>(window.Page).First(c => c.Tag is DateTime);
        check(Math.Abs(allDayArea.ActualWidth - timeArea.ActualWidth) <= 1,
            "All-day and timed column widths remain aligned at display scale");
        Choose(allDayArea.ContextMenu.Items.OfType<MenuItem>().Single());
        check(requests.Last().Day == (DateTime)allDayArea.Tag && requests.Last().AllDay, "All-day band presets all day");
        window.Step(1);
        check(window.SelectedDay == DateTime.Today.AddDays(7), "Week paging");
        Click(window.Today);
        window.ChangePeriod(CalendarWindow.Period.Day, DateTime.Today);
        Render(window, path, "day");
        check(Descendants<Grid>(window.Page).Single(c => c.Tag is DateTime).Tag.Equals(DateTime.Today),
            "Day view follows today");
        var daily = Descendants<Button>(window.Page).First(c => c.Tag is Appointment { AllDay: false });
        Click(daily);
        check(requests.Last().Id == ((Appointment)daily.Tag).Id && requests.Last().Duration == null &&
            requests.Last().Day == null, "A regular click on a daily timed item opens details without moving it");
        window.ChangePeriod(CalendarWindow.Period.Year, DateTime.Today);
        Render(window, path, "year");
        check(Descendants<Button>(window.Page).Count(c => c.Tag is DateTime) ==
            (DateTime.IsLeapYear(DateTime.Today.Year) ? 366 : 365), "Year contains each civil date once");
        var yearCell = Descendants<Button>(window.Page).First(c => c.Tag is DateTime date && date != DateTime.Today);
        Choose(yearCell.ContextMenu.Items.OfType<MenuItem>().Single());
        check(requests.Last().NewEvent && requests.Last().Day == (DateTime)yearCell.Tag,
            "Year context menu chooses the pointed date");
        Click(yearCell);
        Click(window.AddEvent);
        check(requests.Last().NewEvent && requests.Last().Day == (DateTime)yearCell.Tag,
            "A single click on a yearly date selects it for the toolbar");
        window.ChangePeriod(CalendarWindow.Period.Month, DateTime.Today);
        window.Search.Text = "摄影";
        Render(window, path, "search");
        window.SidebarColumn.Width = new GridLength(304);
        Render(window, path, "compact-search", 780, 520);
        check(window.Page.ActualWidth >= 424 && window.ResultsColumn.ActualWidth >= 169 &&
            window.SidebarColumn.ActualWidth >= 167, "Search preserves readable side panes and seven date targets");
        window.SidebarColumn.Width = new GridLength(180);
        var match = window.Results.Children.OfType<Button>().Single();
        check(match.Tag is Appointment { Id: "evt_plan" }, "Search only the visible calendar snapshot");
        Click(match);
        check(requests.Last().Id == "evt_plan" && window.SelectedDay == DateTime.Today.AddDays(1),
            "Search result navigates to its date and original details");
        var life = window.CalendarSources.Children.OfType<CheckBox>().Single(c =>
            c.Tag is CalendarSourceRow { Id: DemoWorkspace.Life });
        life.IsChecked = false;
        Click(life);
        check(!window.Results.Children.OfType<Button>().Any() && book.Events.Count == 6,
            "Sidebar filter changes search results without changing account state");
        Click(window.ClearSearch);
        Click(window.Jump);
        var selected = window.SelectedDay;
        window.DateText.Text = "2031-02-29";
        Click(window.JumpGo);
        check(window.SelectedDay == selected && window.DateEntry.Visibility == Visibility.Visible,
            "Reject an invalid leap date in the inline jump field");
        window.DateText.Text = "2032年2月29日";
        Click(window.JumpGo);
        check(window.SelectedDay == new DateTime(2032, 2, 29) && window.DateEntry.Visibility == Visibility.Collapsed,
            "Jump directly to a valid leap date");
        window.MoveSelection(1);
        check(window.SelectedDay == new DateTime(2032, 3, 1), "Move the selection to the next month by one day");
        window.MoveSelection(-1);
        window.Step(1);
        check(window.SelectedDay == new DateTime(2032, 3, 29), "Month paging through leap day");
        void Wheel(int delta) => window.Page.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
            { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        Wheel(-60);
        check(window.SelectedDay == new DateTime(2032, 3, 29), "Partial touchpad delta waits for the rest of the gesture");
        Wheel(-60);
        check(window.SelectedDay == new DateTime(2032, 4, 29), "A full wheel notch advances one month");
        window.ChangePeriod(CalendarWindow.Period.Year, new DateTime(2032, 4, 29));
        Render(window, width: 1180, height: 860);
        Wheel(-120);
        check(window.SelectedDay == new DateTime(2033, 4, 29), "A full-year viewport pages into the next year");
        window.ChangePeriod(CalendarWindow.Period.Month, DateTime.Today);
        state.Theme = ThemePreference.Dark;
        window.RefreshData();
        Render(window, path, "dark", 780, 520);
        Click(window.ShowSidebar);
        check(window.Sidebar.Visibility == Visibility.Collapsed, "Fold sidebar in compact mode");
        int prior = requests.Count;
        state.Privacy = true;
        window.RefreshData();
        Click(firstEvent);
        Choose(menu.Items.OfType<MenuItem>().Single());
        Click(window.AddEvent);
        check(requests.Count == prior && window.Page.Children.Count == 0 &&
            window.CalendarSources.Children.Count == 0 && window.Results.Children.Count == 0,
            "Privacy clears content and invalidates detached commands");
        window.Close();
        SourceChecks(check, path);
        DisplayChecks(check, path);
    }

    private static void SourceChecks(Action<bool, string> check, string? path)
    {
        var root = Directory.CreateTempSubdirectory("WindowsCalendar-CalendarWindow-");
        try
        {
            var date = new DateTime(2032, 2, 16);
            var day = DateOnly.FromDateTime(date);
            var book = new CalendarBook(false, day);
            using var owner = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(root.FullName, "fixture.sqlite")));
            var a = new CloudCalendar("a", new Uri("https://example.invalid/a/"), "工作", "#007AFF", true);
            var b = new CloudCalendar("b", new Uri("https://example.invalid/b/"), "工作", "#FF9500", false);
            var c = new CloudCalendar("c", new Uri("https://example.invalid/c/"), "个人", "#34C759", true);
            CloudCalendar.LabelCatalog([a, c], "账户 1");
            CloudCalendar.LabelCatalog([b], "账户 2");
            var original = new Dictionary<string, List<RemoteItem>> { [a.Id] = [], [b.Id] = [], [c.Id] = [] };
            void Add(CloudCalendar source, string title, double hour, double length, bool allDay = false, string? location = null)
            {
                DateTimeOffset start = DateTime.SpecifyKind(date.AddHours(hour), DateTimeKind.Local);
                var item = new ItemData(source.Id, title,
                    When: new(start, start.AddHours(length), DemoWorkspace.Zone, allDay), Location: location);
                original[source.Id].Add(new(Guid.NewGuid().ToString("N"), "v1", item, source.CanWrite));
            }
            Add(a, "春季项目回顾", 9, 1.75, location: "三楼会议室");
            Add(c, "取书", 9.5, .5);
            Add(a, "同步会", 9.5, 1);
            Add(c, "线上讲座", 0, 48, true);
            Add(c, "午休散步", 12.5, .5);
            Add(a, "拍摄日程确认", 12.5, .25);
            Add(a, "归档", 15.75, 0);
            Add(c, "跑步", 16, 1);
            Add(c, "阅读交流", 19, 1);
            owner.ReadCalendars(new CalendarSelection([a, c, b]), new CalendarSnapshot([], 0) { Resources = original },
                day.AddDays(-30), day.AddDays(181));
            var state = new PanelState { Theme = ThemePreference.Light };
            var opened = new List<EditorRequest>();
            var calendar = new CalendarWindow(book, state, owner, opened.Add, () => { }, date);
            Render(calendar, path, "overlapping-month");
            var sources = calendar.CalendarSources.Children.OfType<CheckBox>().Select(x => (CalendarSourceRow)x.Tag).ToArray();
            check(sources.Length == 3 && sources.DistinctBy(s => s.Id).Count() == 3 &&
                sources.Any(s => s is { Name: "工作", Group: "账户 2", ReadOnly: true }),
                "Empty calendars retain stable ids, account groups and read-only status");
            calendar.ChangePeriod(CalendarWindow.Period.Day, date);
            Render(calendar, path, "overlapping-day");
            check(Descendants<Button>(calendar.Page).Count(b => b.Tag is Appointment) == 9,
                "Full day includes simultaneous and point events");
            var writable = book.Events.Single(e => e.Title == "春季项目回顾");
            calendar.PreviewRange(date.AddHours(9), date.AddHours(10), writable, false);
            check(opened.Single() is { Direct: false } preview && preview.Id == writable.Id &&
                preview.Clock == new TimeOnly(10, 0) && preview.Duration == TimeSpan.FromMinutes(105) &&
                preview.Revision == writable.Revision && Start(writable) == date.AddHours(9) &&
                owner.CalendarActions(writable.Id).Edit,
                "A writable account event opens a preview with no queued operation or draft");
            calendar.PreviewRange(date.AddHours(9), date.AddHours(11), writable with { Revision = writable.Revision + 1 }, false);
            check(opened.Count == 1, "A stale target cannot start a move");
            calendar.PreviewRange(date.AddHours(8), date.AddHours(9), null, false);
            check(opened.Last() is { NewEvent: true, Direct: false } create && create.Day == date &&
                create.Clock == new TimeOnly(8, 0), "Selecting empty hours opens a creation preview");
            calendar.Search.Text = "会议室";
            check(calendar.Results.Children.OfType<Button>().Single().Tag is Appointment { Title: "春季项目回顾" },
                "Search by location");
            var overnight = book.Events.Single(e => e.Title == "线上讲座");
            calendar.PreviewRange(date.AddDays(1), date.AddDays(4), overnight, false, true);
            check(opened.Last() is { Direct: false, AllDay: true, Clock: null, NewEvent: false } other &&
                other.Id == overnight.Id && other.Day == date.AddDays(3) && other.Duration == TimeSpan.FromDays(2) &&
                owner.CalendarActions(overnight.Id).Edit, "The account permits all-day preview without writing");
            calendar.PreviewRange(date.AddDays(2), date.AddDays(5), null, false, true);
            check(opened.Last() is { Direct: false, AllDay: true, Clock: null, NewEvent: true } span &&
                span.Day == date.AddDays(2) && span.Duration == TimeSpan.FromDays(4),
                "A cross-day blank selection opens an all-day creation preview");
            Add(b, "只读日程", 10, 1);
            owner.ReadCalendars(new CalendarSelection([a, c, b]), new CalendarSnapshot([], 0) { Resources = original },
                day.AddDays(-30), day.AddDays(181));
            calendar.RefreshData();
            var readOnly = book.Events.Single(e => e.Title == "只读日程");
            calendar.PreviewRange(date.AddHours(10), date.AddHours(12), readOnly, false);
            check(opened.Count == 4, "A read-only calendar does not offer a rescheduling preview");
            Click(calendar.ClearSearch);
            Render(calendar, path, "inspector", 1180, 800);
            var workButton = Descendants<Button>(calendar.Page).First(b => b.Tag is Appointment e && e.Id == writable.Id);
            Click(workButton);
            Render(calendar, path, "inspector-selected", 1180, 800);
            check(opened.Count == 4 && Descendants<TextBlock>(calendar.Page).Any(b => b.Text == writable.Location),
                "A wide day view opens an inline inspector before editing");
            var edit = Descendants<Button>(calendar.Page).Single(b => AutomationProperties.GetName(b) == "编辑日程");
            Click(edit);
            check(opened.Count == 5 && opened.Last().Id == writable.Id && opened.Last().StartEditing,
                "Inline edit targets the inspected writable event");
            CheckBox Group(int index) => calendar.CalendarSources.Children.OfType<DockPanel>().ElementAt(index)
                .Children.OfType<CheckBox>().Single();
            var work = calendar.CalendarSources.Children.OfType<CheckBox>().Single(c =>
                c.Tag is CalendarSourceRow row && row.Id == writable.SourceId);
            work.IsChecked = false;
            Click(work);
            Render(calendar, width: 1180, height: 800);
            Click(edit);
            Click(workButton);
            check(Group(0).IsChecked == null && Group(1).IsChecked == true && opened.Count == 5 &&
                !Descendants<TextBlock>(calendar.Page).Any(b => b.Text.Contains(writable.Title)) &&
                owner.CalendarActions(writable.Id).Edit && book.Events.Count == 10,
                "Hiding a source clears inspector and stale actions without revoking permissions or losing data");
            Toggle(Group(0));
            check(Group(0).IsChecked == true && state.CalendarDisplay.Visible(writable.SourceId),
                "Clicking a mixed account restores its full group");
            Toggle(Group(0));
            check(Group(0).IsChecked == false && state.CalendarDisplay.Events(book, date).Single().Id == readOnly.Id,
                "Account display choices isolate same-named calendars and read-only calendars");
            var fold = calendar.CalendarSources.Children.OfType<DockPanel>().First().Children.OfType<Button>().Single();
            Click(fold);
            check(calendar.CalendarSources.Children.OfType<CheckBox>().Single().IsChecked == true && Group(0).IsChecked == false,
                "Folding an account leaves its check state intact");
            state.Paused = true;
            calendar.RefreshData();
            calendar.PreviewRange(date.AddHours(10), date.AddHours(12), null, false);
            check(opened.Count == 5 && calendar.Page.Children.Count == 0, "Pause cancels a pending time selection");
            calendar.Close();
        }
        finally
        {
            foreach (var file in root.EnumerateFiles()) file.Delete();
            root.Delete();
        }
    }

    private static void DisplayChecks(Action<bool, string> check, string? path)
    {
        var root = Directory.CreateTempSubdirectory("WindowsCalendar-Display-");
        try
        {
            var store = new SavedConnections(root.FullName);
            var date = new DateTime(2032, 12, 30);
            var first = DateOnly.FromDateTime(date);
            var state = new PanelState { Theme = ThemePreference.Light, CalendarDisplay = new CalendarVisibility(store) };
            var book = new CalendarBook(false, first);
            const string feed = "ics:holiday-fixture", project = "fixture-office-calendar";
            var start = new DateTimeOffset(date, TimeSpan.Zero);
            var rest = new Appointment("rest", "新年假期", start, start.AddDays(2), feed, "地区节假日", true, "#77BE52")
                { Holiday = HolidayKind.DayOff, DayMarkColor = "#417842" };
            var work = rest with { Id = "work", Title = "示例补班", Start = rest.End, End = rest.End.AddDays(1),
                Holiday = HolidayKind.Workday, DayMarkColor = "#4B75C4" };
            var projectEvent = new Appointment("project", "整理项目清单", date.AddHours(9), date.AddHours(10), project, "项目");
            book.DisplayCalendarSnapshot([projectEvent], 0, first.AddDays(-30), first.AddDays(181));
            book.DisplaySubscriptions([rest, work], first.AddDays(-30), first.AddDays(181), DateTimeOffset.UtcNow, false);
            var pending = new Todo("pending", "取样品", first, List: "样例", SourceId: "sample", IsReminder: true);
            book.DisplayReminders([pending, pending with { Id = "ready", Title = "留样", Completed = true },
                pending with { Id = "undated", DueDate = null }, pending with { Id = "alarm", Title = "确认时间", RemindAt = date.AddHours(13) }],
                new Dictionary<string, string> { ["sample"] = "样例" }, DateTimeOffset.UtcNow);
            var window = new CalendarWindow(book, state, null, _ => { }, () => { }, date);
            CheckBox Source(string id) => window.CalendarSources.Children.OfType<CheckBox>().Single(c =>
                c.Tag is CalendarSourceRow row && row.Id == id);
            var display = state.CalendarDisplay;
            check(display.Reminders(book).Count() == 2 && display.Reminders(book).Single(r => !r.AllDay).Start.LocalDateTime.Hour == 13 &&
                book.Events.Count == 3, "Scheduled reminders project dates and times without copying undated tasks into the calendar");
            Toggle(window.CalendarSources.Children.OfType<CheckBox>().Single(c => c.Tag as string == "completed"));
            check(display.Reminders(book).Count() == 3 && book.Tasks.Count == 4, "Completed reminders have a separate display switch");
            display.BeginWeekOnMonday(true);
            Render(window);
            check(Descendants<TextBlock>(window.Page).First().Text == "周一" &&
                Descendants<TextBlock>(window.MiniGrid).First().Text == "一" && new CalendarVisibility(store).MondayFirst,
                "Calendar and sidebar follow the saved first weekday");
            display.BeginWeekOnMonday(false);
            foreach (var period in new[] { CalendarWindow.Period.Month, CalendarWindow.Period.Week, CalendarWindow.Period.Day })
            {
                window.ChangePeriod(period, date);
                Render(window, path, "holiday-" + period, 1180, 800);
                var markers = Descendants<TextBlock>(window.Page).Where(t => t.Text is "休" or "班").ToArray();
                check(markers.Count(t => t.Text == "休") == 2 && markers.Count(t => t.Text == "班") == 1 &&
                    markers.All(t => t.Foreground == Palette.Color(t.Text == "休" ? "#417842" : "#4B75C4")),
                    "Visible day markers honor the exclusive end, year boundary and user colors in " + period);
            }
            window.ChangePeriod(CalendarWindow.Period.Day, date);
            Render(window, path, "holiday-compact", 780, 520);
            check(Descendants<Button>(window.Page).Where(b => b.Tag is DateTime).Select(b => ((DateTime)b.Tag).DayOfWeek)
                .SequenceEqual(Enum.GetValues<DayOfWeek>()), "A narrow day strip preserves a Sunday-first week");
            Click(window.Jump);
            window.DateText.Text = "12月29日";
            Click(window.JumpGo);
            check(window.SelectedDay == date.AddDays(-1), "Jump accepts a date in the focused year");
            window.ChangePeriod(CalendarWindow.Period.Year, date);
            Render(window, path, "holiday-year", 1180, 800);
            check(Descendants<TextBlock>(window.Page).Count(t => t.Text == "休") == 2 &&
                !Descendants<TextBlock>(window.Page).Any(t => t.Text == "班"), "The year shows only markers in this year");
            window.ChangePeriod(CalendarWindow.Period.Month, date);
            window.Search.Text = "新年";
            Toggle(Source(feed));
            Render(window);
            check(!Descendants<TextBlock>(window.Page).Concat(Descendants<TextBlock>(window.MiniGrid)).Any(t => t.Text is "休" or "班") &&
                !window.Results.Children.OfType<Button>().Any() && book.SubscriptionsReadAt != null,
                "Sidebar hiding removes search, month and mini-month markers while keeping the feed connected");
            Click(window.ClearSearch);
            Click(window.ShowList);
            check(window.Results.Children.OfType<Button>().Count() == 4, "List includes all visible upcoming calendar and reminder entries");
            Toggle(Source(CalendarVisibility.Scheduled));
            check(window.Results.Children.OfType<Button>().Single().Tag is Appointment { Id: "project" } &&
                book.Tasks.Count == 4 && book.ReminderLists.Count == 1, "Hiding reminders does not disconnect a task list");
            Toggle(Source(project));
            check(!window.Results.Children.OfType<Button>().Any() && !display.Events(book, date).Any() &&
                !display.Reminders(book).Any() && book.Events.Count == 3, "It is valid to hide every visible calendar");
            var savedInstant = book.SubscriptionsReadAt;
            book.ClearCalendarSnapshot();
            window.RefreshData();
            window.Close();
            var reloaded = new CalendarVisibility(store);
            check(!reloaded.Visible(project) && !reloaded.Visible(feed) && reloaded.CompletedReminders &&
                reloaded.Visible("brand-new") && !reloaded.Visible(CalendarVisibility.Scheduled) &&
                book.SubscriptionsReadAt == savedInstant, "Encrypted display preferences survive temporary missing sources and a restart");
            check(!System.Text.Json.JsonSerializer.Serialize(state).Contains(project) &&
                !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root.FullName, "calendar-display.dpapi"))).Contains(project),
                "Calendar identities stay out of panel preferences and are encrypted on disk");
            book.DisplayCalendarSnapshot([projectEvent], 0, first.AddDays(-30), first.AddDays(181));
            state.CalendarDisplay = reloaded;
            window = new CalendarWindow(book, state, null, _ => { }, () => { }, date);
            check(Source(project).IsChecked == false && Source(feed).IsChecked == false, "Reopened window restores source checks");
            Choose(Source(project).ContextMenu.Items.OfType<MenuItem>().Single(m => m.Header as string == "仅显示此日历"));
            check(reloaded.Events(book, date).Single().Id == projectEvent.Id && !reloaded.Reminders(book).Any(),
                "Show only keeps the selected source and resets no connections");
            Choose(Source(project).ContextMenu.Items.OfType<MenuItem>().Single(m => m.Header as string == "显示全部日历"));
            check(reloaded.Events(book, date).Length == 3 && reloaded.Reminders(book).Count() == 3, "Restore all including reminder overlay");
            window.Close();
            var preferenceFile = Path.Combine(root.FullName, "calendar-display.dpapi");
            byte[] invalid = [0, 1, 2, 3];
            File.WriteAllBytes(preferenceFile, invalid);
            var temporary = new CalendarVisibility(store);
            temporary.Show([project], false);
            check(temporary.Warning != null && !temporary.Visible(project) &&
                File.ReadAllBytes(preferenceFile).SequenceEqual(invalid), "A damaged display file stays intact while filters work in memory");
            VerifyPanels(check, root);
        }
        finally { root.Delete(true); }
    }

    private static void VerifyPanels(Action<bool, string> check, DirectoryInfo root)
    {
        var today = DateTime.Today;
        var book = new CalendarBook(true, DateOnly.FromDateTime(today));
        using var store = new WorkspaceStore(Path.Combine(root.FullName, "projection.sqlite"));
        var model = new DemoWorkspace(book, store);
        var state = new PanelState { Theme = ThemePreference.Light };
        var panel = new PanelWindow(book, state, () => { }, false, notes: new NotesStore(Path.Combine(root.FullName, "notes")));
        var agenda = new AgendaWindow(model, () => { }) { CalendarDisplay = state.CalendarDisplay };
        try
        {
            agenda.Open(new());
            int rows = agenda.Items.Children.OfType<Button>().Count();
            var previous = agenda.Items.Children.OfType<Button>().First(b => AutomationProperties.GetName(b).Contains("开放日"));
            Click(previous);
            check(agenda.Form.Visibility == Visibility.Visible, "Open a visible agenda row before changing the calendar filter");
            int hidden = book.Events.Count(e => e.SourceId == DemoWorkspace.Work);
            var oldPanel = panel.Content;
            state.CalendarDisplay.Show([DemoWorkspace.Work], false);
            Click(previous);
            check(agenda.Form.Visibility != Visibility.Visible, "Hiding a source clears its saved agenda form and ignores a stale row");
            check(oldPanel != panel.Content && agenda.Items.Children.OfType<Button>().Count() == rows - hidden &&
                book.Events.Count == 6 && book.Tasks.Count == 4, "Sidebar immediately refreshes open panels and agenda without changing the book");
            agenda.Search.Text = "展览";
            check(!agenda.Items.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b).Contains("开放日")),
                "Agenda search cannot reintroduce hidden appointments");
            for (int layout = 0; layout <= 5; layout++)
            {
                state.Layout = layout;
                panel.RenderAt(today.AddHours(8));
                var view = (Viewbox)panel.Content!;
                panel.Content = null;
                view.Measure(panel.LogicalSize);
                view.Arrange(new Rect(panel.LogicalSize));
                view.UpdateLayout();
                check(!Descendants<TextBlock>(view).Any(t => t.Text.Contains("开放日") || t.Text.Contains("设计评审")),
                    "Widget projection keeps hidden all-day and timed entries out of layout " + layout);
            }
            state.CalendarDisplay.ShowAll();
            check(agenda.Items.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b).Contains("开放日")),
                "Showing all restores matches while the agenda search is active");
            Click(agenda.Items.Children.OfType<Button>().First(b => AutomationProperties.GetName(b).Contains("开放日")));
            agenda.Subject.Text = "未保存的修改";
            state.CalendarDisplay.Show([DemoWorkspace.Work], false);
            check(agenda.Form.Visibility == Visibility.Visible && agenda.Subject.Text == "未保存的修改",
                "Changing calendar visibility does not discard a pending agenda edit");
        }
        finally { agenda.Close(); panel.Close(); }
    }

    internal static void VerifyReminders(Action<bool, string> check, AccountWorkspace owner, CalendarBook book)
    {
        var state = new PanelState { Theme = ThemePreference.Light, CalendarPeriod = CalendarWindow.Period.Day };
        var calendar = new CalendarWindow(book, state, owner, _ => throw new Exception("No calendar edits"), () => { }, DateTime.Today);
        try
        {
            var previous = book.Tasks.ToArray();
            Render(calendar);
            var chips = Descendants<Button>(calendar.Page)
                .Where(b => b.Tag is Appointment { SourceId: CalendarVisibility.Scheduled }).ToArray();
            var marks = Descendants<Button>(calendar.Page)
                .Where(b => AutomationProperties.GetName(b).StartsWith("标记为完成 · ", StringComparison.Ordinal)).ToArray();
            check(chips.Any(b => b.Tag is Appointment { AllDay: true }) && chips.Any(b => b.Tag is Appointment { AllDay: false }) &&
                chips.All(b => b.ContextMenu != null) && marks.Length == chips.Length,
                "Timed and all-day reminders use reminder actions without turning into editable calendar events");
            state.CalendarDisplay.Show([CalendarVisibility.Scheduled], false);
            Render(calendar);
            foreach (var mark in marks) Click(mark);
            check(owner.ReminderUI!.Pending == null && !Descendants<Button>(calendar.Page).Any(b => b.Tag is Appointment) &&
                book.Tasks.SequenceEqual(previous), "Hidden reminder controls cannot queue writes");
        }
        finally { calendar.Close(); }
    }
}
