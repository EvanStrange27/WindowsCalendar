using System.IO;
using System.Windows;
using System.Windows.Automation;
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
        internal bool Family;
        internal bool LongText;
        internal const string LongNotes = "检查一层大厅的入口和指引标志，确认无障碍路线。\n" +
            "整理需要重新印刷的标签，核对布展图和备用照明设备。\n最后把现场反馈带回工作室。";
        private readonly string identity = Key();
        private static string Key() => Guid.NewGuid().ToString("N");
        public Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
        {
            if (request.Change != null) throw new InvalidOperationException("No writes from a view check");
            var today = DateOnly.FromDateTime(DateTime.Today);
            ReminderItem Item(ReminderList list, string title, int? days = null, string note = "", bool done = false,
                bool flagged = false, bool urgent = false, string? section = null, string[]? tags = null, string? parent = null) =>
                new()
                {
                    Id = Key(), Version = Key(), Title = title, SourceId = list.Id, Notes = note, Tags = tags ?? [],
                    Completed = done, Flagged = flagged, Urgent = urgent, Editable = true, SectionId = section, ParentId = parent,
                    Time = urgent ? DateTime.Today.AddHours(14) : null, DueDate = days == null ? null : today.AddDays(days.Value),
                    CanSchedule = true, CanUrgent = true, CanSection = true, CanTags = true, CanLocation = true
                };
            var picnic = Item(Home, "准备周末野餐", 1, "带上餐垫、水和水果", section: Home.Sections[0].Id, tags: ["出行", "周末"]);
            var work = LongText ? Work with { Name = "春季展览布置及开幕前的现场协调工作" } : Work;
            return Task.FromResult(new ReminderBatch
            {
                Account = identity, Backend = "cloudkit", Session = "fixture", Lists = [Home, work],
                Tasks =
                [
                    Item(Home, "去图书馆还书", -1, "顺便取预订的《植物图谱》", flagged: true),
                    Item(Home, "预约周五的摄影课", 0, urgent: true, tags: ["摄影", "周末"]),
                    picnic,
                    .. Family ? new[] { Item(Home, "洗水果", 0, parent: picnic.Id), Item(Home, "准备餐具", parent: picnic.Id) } : [],
                    Item(Home, "检查自行车胎压", done: true) with { CompletedAt = DateTime.Today.AddHours(11) },
                    LongText ? Item(work, "整理春季展览的设计评审笔记，与各个展厅的负责人逐项核对", 0,
                        LongNotes, flagged: true, urgent: true, tags: ["核对", "展览", "开幕", "标识"]) :
                        Item(Work, "整理春季展览的设计评审笔记", 0, "核对展厅和设备清单"),
                    Item(Work, "确认海报样稿", 2, flagged: true)
                ]
            });
        }
    }

    internal static void Run(Action<bool, string> check, string? path)
    {
        ReminderAutomationChecks.Run(check);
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
            MacCalendarChecks.VerifyReminders(check, owner, book);
            book.DisplayOutlookSnapshot("我的任务", [new(Guid.NewGuid().ToString("N"), "确认差旅预算", null, SourceId: "office-list")],
                lists: new Dictionary<string, string> { ["office-list"] = "我的任务" });
            var view = new RemindersWindow(book, state, owner, preferences, () => { });
            var card = view.Card;
            IEnumerable<DockPanel> Rows() => card.Rows.Children.OfType<DockPanel>().Where(row => row.Tag is Todo);
            TextBox Field(string title) => WidgetChecks.Children(card.Rows).OfType<TextBox>()
                .Single(field => AutomationProperties.GetName(field) == title);
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Tile(int index) => Click((Button)view.SmartTiles.Children[index]);
            void Tag(string label) => Click(view.ListRows.Children.OfType<WrapPanel>().Single()
                .Children.OfType<Button>().Single(b => Equals(b.Tag, label)));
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
            // MacFrame rounds to device pixels. At 150% both odd coordinates
            // land on half pixels and WPF may round in opposite directions.
            var origin = view.ContentPane.TranslatePoint(default, view.Surface);
            var dpi = VisualTreeHelper.GetDpi(view.Surface);
            check(view.SideWidth.ActualWidth == 280 && view.Query.ActualHeight == 32 &&
                Math.Abs(origin.X * dpi.DpiScaleX - 281 * dpi.DpiScaleX) <= 0.500001 &&
                Math.Abs(origin.Y * dpi.DpiScaleY - 111 * dpi.DpiScaleY) <= 0.500001 &&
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
            Draw("reminders-today");
            check(card.Rows.Children.OfType<Button>().Any(b => Equals(b.ToolTip, "折叠 · 下午")) &&
                Rows().Count() == 3, "A timed reminder can be grouped by part of day");
            card.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "按时段分组"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            check(!card.Rows.Children.OfType<Button>().Any(b => Equals(b.ToolTip, "折叠 · 下午")),
                "Part-of-day grouping is optional");
            Tile(1);
            Draw("reminders-scheduled");
            check(Rows().Count() == 5 && view.Heading.Text == "计划", "Scheduled is grouped by calendar date");
            check(card.Rows.Children.OfType<Button>().Count(b => b.Tag is ValueTuple<DateOnly, TimeOnly?>) == 7,
                "A full week of dated insertion points includes empty days");
            Tile(3);
            check(Rows().Count() == 2 && view.Heading.Text == "旗标", "Flagged items");
            Tile(4);
            check(Rows().Count() == 1 && view.Heading.Text == "紧急", "Urgent items");
            Tile(5);
            check(Rows().Count() == 1 && ((Todo)Rows().Single().Tag).Completed && view.Count.Text == "1" &&
                !view.Create.IsEnabled, "Completed is an independent smart view");
            view.Query.Text = "自行车";
            check(Rows().Count() == 1 && card.CompletedOnly, "Searching completed tasks retains completed results");
            view.Query.Clear();
            var office = book.Tasks.Where(t => !t.IsReminder).ToArray();
            var names = new Dictionary<string, string> { ["office-list"] = "我的任务" };
            var day = DateOnly.FromDateTime(DateTime.Today);
            Todo Done(string id, string title, int? hour = null, int offset = 0) =>
                new(id, title, day.AddDays(-offset), true, SourceId: "office-list")
                { CompletedAt = hour is { } h ? new DateTimeOffset(DateTime.Today.AddDays(offset).AddHours(h)) : null };
            var past = Enumerable.Range(1, 122).Select(i => Done($"past{i}", $"已归档 {i}", 17, -i)).ToArray();
            book.DisplayOutlookSnapshot("我的任务", [
                Done("no-date", "历史任务"), Done("morning", "取包裹", 9), .. past.Reverse(),
                Done("date", "整理发票") with { CompletedDate = day }, Done("recent", "整理书架", 16)
            ], lists: names);
            var previousSort = state.TaskSort;
            state.TaskSort = TaskOrder.Manual;
            view.RefreshData();
            Draw("mac-completed");
            Todo[] Visible() => Rows().Select(r => (Todo)r.Tag).ToArray();
            check(Visible().Length == 120 && Visible()[1].Title == "检查自行车胎压" &&
                Visible().Take(5).Select(t => t.Id).SequenceEqual(["recent", Visible()[1].Id, "morning", "date", "past1"]) &&
                !WidgetChecks.Children(card.Rows).Any(x => x is TextBlock { Cursor: var c } && c == System.Windows.Input.Cursors.SizeNS),
                "Completed combines lists by time before paging and ignores the manual order");
            check(WidgetChecks.Children(card.Rows).OfType<TextBlock>().Any(t => t.Text == "完成时间　今天 11:00") &&
                WidgetChecks.Children(card.Rows).OfType<TextBlock>().Any(t => t.Text == "完成日期　今天"),
                "Completion and date-only precision are visible alongside the source");
            Click(card.Rows.Children.OfType<Button>().Single(b => b.Content is string s && s.StartsWith("再显示")));
            check(Visible().Skip(4).Select(t => t.Id).SequenceEqual(past.Select(t => t.Id).Append("no-date")),
                "Older completions continue in order on the next page with unknown dates last");
            view.Query.Text = "整理";
            check(Visible().Select(t => t.Id).SequenceEqual(["recent", "date"]), "Completion order survives a search");
            view.Query.Clear();
            state.TaskSort = previousSort;
            book.DisplayOutlookSnapshot("我的任务", office, lists: names);
            view.RefreshData();
            var home = view.ListRows.Children.OfType<Button>().Single(b => Equals(b.Tag, lists.Home.Id));
            check(home.ContextMenu.Items.OfType<MenuItem>().Select(m => m.Header).SequenceEqual(["重命名列表", "新建分区", "删除列表"]),
                "List context menu supports guarded management");
            Click(home);
            check(card.CompletedCount.Text == "已完成 1 项" && card.FilterBar.Visibility == Visibility.Visible,
                "Lists show a separate completed count");
            check(view.Section.IsEnabled && view.Create.IsEnabled && Rows().Count() == 3 &&
                card.Rows.Children.OfType<TextBlock>().Any(t => t.Text == "稍后"), "Writable lists retain empty sections");
            card.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "选择提醒事项"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Click(card.SelectAll);
            check(card.SelectionBar.Visibility == Visibility.Visible && card.SelectionCount.Text == "已选 3 项" &&
                card.CheckSelection.IsEnabled && card.CopySelection.IsEnabled, "Selection is scoped to the visible list");
            Click(card.FinishSelection);
            Click(card.ShowCompleted);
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
            Tag("#周末");
            Tag("#摄影");
            check(card.FilterTags.Length == 2 && Rows().Count() == 1 && card.MatchTags.Visibility == Visibility.Visible,
                "The tag browser initially requires every selected tag");
            Click(card.MatchTags);
            check(Rows().Count() == 2, "The tag browser can instead match any selected tag");
            view.Query.Text = "野餐";
            check(Rows().Count() == 1 && ((Todo)Rows().Single().Tag).Title == "准备周末野餐", "Combine tag and text filters");
            view.Query.Clear();
            Click(card.ClearTags);
            check(!card.HasSearch && card.CurrentList == lists.Home.Id, "Clearing tag filters returns to the original list");
            Click(Rows().First().Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single());
            Draw("mac-reminders-expanded");
            var box = Field("备注");
            var heading = Field("标题");
            var originalTitle = heading.Text;
            var original = box.Text;
            heading.Text = "更改标题";
            box.Text = "草稿";
            view.RefreshData();
            Draw();
            check(Field("标题").Text == "更改标题" && Field("备注").Text == "草稿" && card.NoteChanged,
                "Refreshing active reminders preserves both fields being edited");
            state.Privacy = true;
            view.RefreshData();
            check(!view.CanExit() && view.ListRows.Children.Count == 0 && card.Rows.Children.Count == 0 &&
                view.Heading.Text == "" && view.Suspended.Visibility == Visibility.Visible, "Privacy hides a draft without discarding it");
            state.Privacy = false;
            state.Theme = ThemePreference.Dark;
            view.RefreshData();
            Draw("mac-reminders-dark", 740, 480);
            box = Field("备注");
            check(box.Text == "草稿" && Field("标题").Text == "更改标题" &&
                view.ContentPane.ActualWidth >= 338, "A draft survives privacy and resizing");
            var rail = WidgetChecks.Children(card.Rows).OfType<WrapPanel>().Single();
            check(rail.ActualHeight > 40 && rail.Children.OfType<Button>().All(b =>
                b.TranslatePoint(default, rail).X + b.ActualWidth <= rail.ActualWidth + 1),
                "All inline commands wrap within the narrow dark window");
            manager.Select(manager.Account("CN"), [lists.Work.Id], false);
            view.RefreshData();
            Draw();
            box = Field("未保存的内容");
            check(box.Text == "更改标题" + Environment.NewLine + "草稿" && box.IsReadOnly && card.NoteChanged && !view.Section.IsEnabled,
                "Unavailable source keeps an unsaved note available for copying only");
            manager.Select(manager.Account("CN"), [lists.Home.Id, lists.Work.Id], false);
            view.RefreshData();
            Draw();
            box = Field("备注");
            check(box.Text == "草稿" && !box.IsReadOnly, "Restoring the same item recovers the local draft");
            box.Text = original;
            Field("标题").Text = originalTitle;
            state.TaskSort = TaskOrder.Manual;
            view.GoTo(lists.Home.Id, TaskFilter.All);
            var ungrouped = Rows().Take(2).Select(r => (Todo)r.Tag).ToArray();
            card.Reorder(ungrouped[0], ungrouped[1], ungrouped);
            view.RefreshData();
            check(((Todo)Rows().First().Tag) == ungrouped[1] && ((Todo)Rows().Last().Tag).Title == "准备周末野餐",
                "Manual order survives a reload and keeps sections separate");
            lists.Family = true;
            manager.RefreshAsync(manager.Account("CN")).GetAwaiter().GetResult();
            state.TaskSort = TaskOrder.Due;
            view.RefreshData();
            Draw("mac-reminders-family", 700, 500);
            check(Rows().Select(r => ((Todo)r.Tag).Title).TakeLast(3).SequenceEqual(["准备周末野餐", "洗水果", "准备餐具"]) &&
                Rows().Last().Margin.Left > 0, "Children inherit the parent section, even across due dates");
            Click(Rows().SelectMany(r => r.Children.OfType<Button>()).Single(b => Equals(b.ToolTip, "折叠子任务")));
            check(Rows().Count() == 3 && view.Count.Text == "5", "Subtask folding does not adjust totals");
            Click(card.Rows.Children.OfType<Button>().Single(b => Equals(b.ToolTip, "折叠 · 周末")));
            check(Rows().Count() == 2, "Fold a single section independently");
            view.Query.Text = "洗水果";
            check(Rows().Count() == 1 && Rows().Single().Margin.Left == 0,
                "A child remains visible when the parent is excluded from search");
            view.Query.Clear();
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
            lists.LongText = true;
            manager.RefreshAsync(manager.Account("CN")).GetAwaiter().GetResult();
            view.SideWidth.Width = new(view.SideWidth.MaxWidth);
            state.Theme = ThemePreference.Light;
            view.GoTo(lists.Work.Id, TaskFilter.All);
            view.RefreshData();
            Draw("reminders-long", 700, 520);
            var first = Rows().First();
            var paragraph = WidgetChecks.Children(first).OfType<TextBlock>()
                .Single(t => t.Text.ReplaceLineEndings("\n") == Lists.LongNotes);
            check(paragraph.TextWrapping == TextWrapping.Wrap && paragraph.ActualHeight > paragraph.LineHeight * 3 &&
                paragraph.TranslatePoint(default, first).X + paragraph.ActualWidth <= first.ActualWidth &&
                view.Heading.ToolTip is string name && name == view.Heading.Text,
                "Long titles preserve their tooltip and the full multiline note wraps at minimum width");
            Click(first.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single());
            Draw(null, 700, 520);
            var headingText = Field("标题").Text;
            Field("标题").Text = headingText + "。";
            Draw("reminders-long-edit", 700, 570);
            rail = WidgetChecks.Children(card.Rows).OfType<WrapPanel>().Single();
            check(rail.Children.OfType<FrameworkElement>().All(b => b.TranslatePoint(default, rail).X +
                b.ActualWidth <= rail.ActualWidth + 1), "The narrowest toolbar fits while both draft actions are shown");
            Field("标题").Text = headingText;
            view.Close();

            var today = DateOnly.FromDateTime(DateTime.Today);
            var demo = new TaskCard(new CalendarBook(true, today), new(), () => { }, full: true);
            EditorRequest? created = null;
            demo.Edit += request => created = request;
            void Insert(DateOnly day, TimeOnly? time)
            {
                created = null;
                Click(demo.Rows.Children.OfType<Button>().Single(b => Equals(b.Tag, (day, time))));
                check(created is { NewTask: true } && created.Day == day.ToDateTime(TimeOnly.MinValue) &&
                    created.Clock == time, "The insertion point carries its day and optional clock to the editor");
            }
            int navigated = 0;
            demo.NavigationChanged += () => navigated++;
            check(demo.ApplyView(new("reminders", SmartList: "today", ShowCompleted: true, AnyTag: true,
                Tags: ["#Music", "travel", "music"], GroupToday: true, Query: " ABC ")) && navigated == 1 &&
                demo.FilterTags.SequenceEqual(["#Music", "#travel"]) && demo.Search == "ABC" &&
                demo.MatchTags.Content as string == "任一标签" && demo.ShowCompleted.Content as string == "隐藏",
                "Window request applies tags, query, completed tasks and today's sections in one navigation");
            demo.ShowView(null, TaskFilter.Scheduled);
            Insert(today.AddDays(6), null);
            demo.ShowView(null, TaskFilter.Today);
            Insert(today, new TimeOnly(9, 0));
            Insert(today, new TimeOnly(14, 0));
            Insert(today, new TimeOnly(19, 0));
        }
        finally { location.Delete(true); }
    }
}
