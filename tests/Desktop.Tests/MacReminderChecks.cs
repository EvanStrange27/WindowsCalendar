using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Desktop.Widgets;
using WindowsCalendar.ICloud.Reminders;

internal static class MacReminderChecks
{
    private sealed class Lists : IRemindersClient
    {
        public bool Installed => true;
        internal readonly ReminderList Home = new(Key(), "提醒", "#FF9500", true)
        {
            Version = Key(), SectionsLoaded = true, Sections = [new(Key(), "周末", Key()), new(Key(), "稍后", Key())]
        };
        internal readonly ReminderList Work = new(Key(), "工作", "#2084EB", true) { Version = Key() };
        private static string Key() => Guid.NewGuid().ToString("N");
        public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
        {
            if (request.Change != null) throw new InvalidOperationException("No writes from a view check");
            var today = DateOnly.FromDateTime(DateTime.Today);
            ReminderItem Item(ReminderList list, string title, int? days = null, string note = "", bool done = false,
                bool flagged = false, bool urgent = false, string? section = null, string[]? tags = null) =>
                new()
                {
                    Id = Key(), Version = Key(), Title = title, SourceId = list.Id, Notes = note, Tags = tags ?? [],
                    Completed = done, Flagged = flagged, Urgent = urgent, Editable = true, SectionId = section,
                    Time = urgent ? DateTime.Today.AddHours(14) : null, DueDate = days == null ? null : today.AddDays(days.Value),
                    CanSchedule = true, CanUrgent = true, CanSection = true, CanTags = true, CanLocation = true
                };
            return Task.FromResult(new ReminderBatch
            {
                Account = Key(), Backend = "cloudkit", Session = "fixture", Lists = [Home, Work],
                Tasks =
                [
                    Item(Home, "去图书馆还书", -1, "顺便取预订的《植物图谱》", flagged: true),
                    Item(Home, "预约周五的摄影课", 0, urgent: true, tags: ["摄影"]),
                    Item(Home, "准备周末野餐", 1, "带上餐垫、水和水果", section: Home.Sections[0].Id, tags: ["出行"]),
                    Item(Home, "检查自行车胎压", done: true),
                    Item(Work, "整理春季展览的设计评审笔记", 0, "核对展厅和设备清单"),
                    Item(Work, "确认海报样稿", 2, flagged: true)
                ]
            });
        }
    }

    internal static void Run(Action<bool, string> check, string? path)
    {
        var location = Directory.CreateTempSubdirectory("WindowsCalendar-RemindersView-");
        try
        {
            var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
            var state = new PanelState { Theme = ThemePreference.Light };
            var preferences = new SavedConnections(location.FullName);
            var lists = new Lists();
            using var owner = new AccountWorkspace(book, () => throw new Exception("No Outlook access"), preferences, lists);
            var manager = owner.Reminders!;
            manager.SetActiveAsync(true).GetAwaiter().GetResult();
            manager.ConnectAsync(new("import", "CN", Session: "fixture"), null, default).GetAwaiter().GetResult();
            owner.ReminderUI = new ReminderActions(manager, new(1, 1), () => default, (_, _) => Task.FromResult(false), () => { });
            book.DisplayOutlookSnapshot("我的任务", [new(Guid.NewGuid().ToString("N"), "确认差旅预算", null, SourceId: "office-list")],
                lists: new Dictionary<string, string> { ["office-list"] = "我的任务" });
            var view = new RemindersWindow(book, state, owner, preferences, () => { });
            var card = view.Card;
            IEnumerable<DockPanel> Rows() => card.Rows.Children.OfType<DockPanel>().Where(row => row.Tag is Todo);
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Tile(int index) => Click((Button)view.SmartTiles.Children[index]);
            void Draw(string? name = null, int width = 933, int height = 623)
            {
                var root = view.Surface;
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
                if (name == null || path == null) return;
                var image = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
                image.Render(root);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(Path.Combine(path, name + ".png"));
                png.Save(file);
            }
            Draw("mac-reminders");
            check(view.SideWidth.ActualWidth == 280 && view.Query.ActualHeight == 32 &&
                view.ContentPane.TranslatePoint(default, view.Surface) == new Point(281, 105) &&
                view.ContentPane.ActualWidth == 652 && view.SmartTiles.Children.Count == 6,
                "Reminders matches the observed sidebar, toolbar and scroll area");
            check(view.Heading.Text == "全部" && view.Count.Text == "6" && Rows().Count() == 6 &&
                card.HeaderBar.Visibility == Visibility.Collapsed && !card.ContextMenu.Items.OfType<MenuItem>()
                    .Any(m => m.Header is UniformGrid), "Full view counts active reminders and omits widget controls");
            Click(card.Rows.Children.OfType<Button>().First());
            check(Rows().Count() == 3 && Rows().All(r => ((Todo)r.Tag).SourceId != lists.Home.Id) &&
                view.Count.Text == "6", "Collapsing a list leaves unrelated rows and total intact");
            Tile(0);
            check(Rows().Count() == 3 && view.Heading.Text == "今天", "Today includes overdue entries");
            Tile(1);
            check(Rows().Count() == 5 && view.Heading.Text == "计划", "Scheduled is grouped by calendar date");
            Tile(3);
            check(Rows().Count() == 2 && view.Heading.Text == "已标旗", "Flagged items");
            Tile(4);
            check(Rows().Count() == 1 && view.Heading.Text == "紧急", "Urgent items");
            Tile(5);
            check(Rows().Count() == 1 && ((Todo)Rows().Single().Tag).Completed && view.Count.Text == "1" &&
                !view.Create.IsEnabled, "Completed is an independent smart view");
            view.Query.Text = "自行车";
            check(Rows().Count() == 1 && card.CompletedOnly, "Searching completed tasks retains completed results");
            view.Query.Clear();
            var home = view.ListRows.Children.OfType<Button>().Single(b => Equals(b.Tag, lists.Home.Id));
            check(home.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header).SequenceEqual(["重命名列表", "新建分区", "删除列表"]),
                "List context menu supports guarded management");
            Click(home);
            check(view.Section.IsEnabled && view.Create.IsEnabled && Rows().Count() == 3 &&
                card.Rows.Children.OfType<TextBlock>().Any(t => t.Text == "稍后"), "Writable lists retain empty sections");
            card.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "选择提醒事项"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Click(card.SelectAll);
            check(card.SelectionBar.Visibility == Visibility.Visible && card.SelectionCount.Text == "已选 3 项" &&
                card.CheckSelection.IsEnabled && card.CopySelection.IsEnabled, "Selection is scoped to the visible list");
            Click(card.FinishSelection);
            card.ToggleCompleted();
            check(view.Count.Text == "3" && Rows().Count() == 4 && ((Todo)Rows().Last().Tag).Completed,
                "Shown completed items occupy a separate group without increasing the active count");
            card.ToggleCompleted();
            view.Query.Text = "展厅";
            check(Rows().Count() == 1 && ((Todo)Rows().Single().Tag).SourceId == lists.Work.Id, "Search notes across lists");
            view.Query.Text = "#摄影";
            check(Rows().Count() == 1 && ((Todo)Rows().Single().Tag).Urgent == true, "Tag search");
            view.Query.Clear();
            check(card.CurrentList == lists.Home.Id && view.Heading.Foreground.ToString() == "#FFFF9500",
                "Clearing search restores the selected list and color");
            Click(Rows().First().Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single());
            Draw("mac-reminders-expanded");
            var box = WidgetChecks.Children(card.Rows).OfType<TextBox>().Single();
            var original = box.Text;
            box.Text = "草稿";
            view.RefreshData();
            Draw();
            check(WidgetChecks.Children(card.Rows).OfType<TextBox>().Single().Text == "草稿" && card.NoteChanged,
                "Refreshing active reminders preserves the note being edited");
            state.Privacy = true;
            view.RefreshData();
            check(!view.CanExit() && view.ListRows.Children.Count == 0 && card.Rows.Children.Count == 0 &&
                view.Heading.Text == "" && view.Suspended.Visibility == Visibility.Visible, "Privacy hides a draft without discarding it");
            state.Privacy = false;
            state.Theme = ThemePreference.Dark;
            view.RefreshData();
            Draw("mac-reminders-dark", 740, 480);
            box = WidgetChecks.Children(card.Rows).OfType<TextBox>().Single();
            check(box.Text == "草稿" && view.ContentPane.ActualWidth >= 338, "A draft survives privacy and resizing");
            manager.Select(manager.Account("CN"), [lists.Work.Id], false);
            view.RefreshData();
            Draw();
            box = WidgetChecks.Children(card.Rows).OfType<TextBox>().Single();
            check(box.Text == "草稿" && box.IsReadOnly && card.NoteChanged && !view.Section.IsEnabled,
                "Unavailable source keeps an unsaved note available for copying only");
            manager.Select(manager.Account("CN"), [lists.Home.Id, lists.Work.Id], false);
            view.RefreshData();
            Draw();
            box = WidgetChecks.Children(card.Rows).OfType<TextBox>().Single();
            check(box.Text == "草稿" && !box.IsReadOnly, "Restoring the same item recovers the local draft");
            box.Text = original;
            state.TaskSort = TaskOrder.Manual;
            view.GoTo(lists.Home.Id, TaskFilter.All);
            var ungrouped = Rows().Take(2).Select(r => (Todo)r.Tag).ToArray();
            card.Reorder(ungrouped[0], ungrouped[1], ungrouped);
            view.RefreshData();
            check(((Todo)Rows().First().Tag) == ungrouped[1] && ((Todo)Rows().Last().Tag).Title == "准备周末野餐",
                "Manual order survives a reload and keeps sections separate");
            view.GoTo("office-list", TaskFilter.All);
            check(!view.Section.IsEnabled && !view.Create.IsEnabled && Rows().Count() == 1, "A disconnected source is read-only");
            book.DisplayOutlookSnapshot("我的任务", Enumerable.Range(1, 121)
                .Select(i => new Todo(Guid.NewGuid().ToString("N"), $"示例 {i}", null, SourceId: "office-list")),
                lists: new Dictionary<string, string> { ["office-list"] = "我的任务" });
            view.RefreshData();
            check(view.Count.Text == "121" && Rows().Count() == 120, "Large lists load a bounded first page");
            Click(card.Rows.Children.OfType<Button>().Single());
            check(Rows().Count() == 121, "More results opens the remaining page");
            Click(view.ToggleSidebar);
            Draw();
            check(view.SideWidth.ActualWidth == 0, "Sidebar can be hidden");
            Click(view.ToggleSidebar);
            Draw();
            check(view.SideWidth.ActualWidth == 280 && view.CanExit(), "Sidebar width restored");
            view.Close();
        }
        finally { location.Delete(true); }
    }
}
