using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void NoteNavigationChecks(Action<bool, string> check, ReminderManager manager, Fake fake,
        string directory, string? path, Action<Task> wait)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        var original = manager.DefaultNotesAccount!;
        var owner = original.Saved!.Account;
        var home = new CloudFolder(Key(), "备忘录", null, false, true, true);
        var travel = new CloudFolder(Key(), "旅行计划", null, false, IsPrivate: true);
        var trash = new CloudFolder(Key(), "最近删除", null, true, IsPrivate: true);
        var personal = new CloudFolder(Key(), "日记", null, false, IsPrivate: true);
        CloudNote Sample(string title, string body, int days, CloudFolder? folder = null)
        {
            string v = Key();
            return new(Key(), (folder ?? home).Id, title, body.Split('\n')[0],
                DateTimeOffset.Now.AddDays(-days).AddMinutes(-8), false, false, body, v, true, v, true, true);
        }
        var table = new CloudPiece(Key(), "table", "表格", Key(),
            [["时间", "行程"], ["09:30", "咖啡店集合"], ["10:00", "到达观景台"], ["12:00", "湖边野餐"]],
            CellStyles: [[[new("时间", 1)], [new("行程", 1)]], [[], []], [[], []], [[], []]]);
        var rich = new CloudPaper([
            new([new("从滨河公园出发，沿南岸骑行。")]), new([]),
            new([new("当天安排")], 1), new([new(CloudPaper.Marker, Piece: table.Key)]),
            new([new("随身物品")], 1), new([new("头盔和水壶")], 103, true),
            new([new("防晒衣")], 103), new([new("相机与备用电池")], 103),
            new([]), new([new("参考  "), new("沿岸骑行地图", 4, Link: "https://example.org/route")])
        ], [table]);
        var favorite = Sample("周末骑行路线", rich.Text, 1) with { Pinned = true, Paper = rich };
        CloudNote[] examples = [favorite, Sample("露台花园", "薄荷和迷迭香可以一起种吗", 0),
            Sample("给春天的歌单", "选几首适合在路上听的歌", 2), Sample("书架上的新书", "建筑、城市与设计", 4),
            Sample("早餐清单", "酸奶、蓝莓、全麦面包", 8), Sample("照片整理", "按年份和地点归档", 14),
            Sample("南方的小城", "在老街找一家小茶馆", 20, travel), Sample("夏夜", "风吹过了窗台", 42, personal),
            .. Enumerable.Range(1, 48).Select(i => Sample($"记事 {i}", "随笔", 50 + i))];
        var disk = new NotesArchive(Path.Combine(directory, "notes-navigation"));
        var create = new TaskCompletionSource<CloudNotesResult>();
        var undo = new TaskCompletionSource<bool>();
        int creates = 0, updates = 0, offered = 0, opened = 0;
        NotesQuery? pending = null;
        NotesQuery? update = null;
        var sync = manager.Notes = new NotesSync(manager, disk, new())
        {
            Delay = (_, _) => Task.CompletedTask,
            Undo = (_, _) => { offered++; return undo.Task; }
        };
        var remote = Sample("湖边写生", "明天", 0);
        fake.Query = (account, request) =>
        {
            if (account != owner) throw new Exception("Unexpected note account");
            if (request.Action == "browse")
                return Task.FromResult(new CloudNotesResult { Account = owner, Handle = "navigation",
                    Folders = [home, travel, personal, trash], Rows = examples.Select(NotesArchive.Row).ToArray() });
            if (request.Action == "open" && request.Id == favorite.Id && request.Structured)
            {
                opened++;
                return Task.FromResult(new CloudNotesResult { Account = owner, Handle = "navigation", Selected = favorite });
            }
            if (request.Action == "create")
            {
                creates++;
                pending = request;
                return create.Task;
            }
            if (request.Action == "update")
            {
                updates++;
                update = request;
                string next = Key();
                return Task.FromResult(new CloudNotesResult { Account = owner, Handle = "updated",
                    Selected = remote with { Revision = next, Version = next, Body = request.Body, Paper = request.Paper } });
            }
            throw new Exception("Unexpected read or deletion");
        };
        wait(sync.RefreshAsync(original));
        var initial = disk.Load(owner);
        var legacy = rich with { Objects = [new(table.Key, "preview", "表格（仅预览）", table.Version)] };
        var cached = favorite with { Paper = legacy };
        disk.Store(owner, initial.Folders, [.. initial.Rows], cached);
        var view = new NotesWindow(new NotesStore(disk), disk);
        MacFrame.Theme(view, false);
        view.SetCloud(manager);
        view.Sources.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == home.Name)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        wait(view.SelectCloudNoteAsync(favorite.Id));
        check(opened == 1 && disk.Load(owner).Opened.Single().Paper!.Same(rich) && view.CloudBody.Blocks().Single().Cells.Count() == 8,
            "Reopen an old table placeholder once even if the cached phone note is editable and its version is unchanged");
        var open = new WindowRequest("notes", SourceId: NotesAutomation.SourceId(original),
            Id: favorite.Id, FolderId: home.Id, Focus: true, Find: "随身");
        wait(view.NavigateCloudAsync(open, () => false));
        check(view.PageFind.Text == "", "A revoked navigation cannot enter the editor");
        wait(view.NavigateCloudAsync(open, () => true));
        check(view.PageFind.Text == "随身" && !view.CanSubmit, "Deep link opens a formatted note without editing it");
        wait(view.NavigateCloudAsync(open with { Focus = false, Find = null }, () => true));
        void Fit(double width, double height)
        {
            var page = (FrameworkElement)view.Content;
            var size = new Size(width, height);
            page.Measure(size);
            page.Arrange(new Rect(size));
            page.UpdateLayout();
        }
        check(opened == 1 && !view.CanSubmit && view.CloudBody.Capture().Same(rich) &&
            view.CloudBody.Blocks().Single().Cells.Last().Text == "湖边野餐",
            "Opening a formatted device document is lossless and never queues a write");
        Fit(1180, 728);
        Fit(760, 400);
        var viewport = WidgetChecks.Children(view.CloudList).OfType<ScrollContentPresenter>().First();
        var row = WidgetChecks.Children(view.CloudList).OfType<ListBoxItem>().Single(b => b.IsSelected);
        var edge = row.TranslatePoint(new Point(row.ActualWidth, 0), viewport).X;
        check(viewport.ActualWidth > 0 && row.ActualWidth > 150 && edge <= viewport.ActualWidth + 1,
            $"The selected note fits beside the scrollbar at minimum width ({row.ActualWidth}, {edge}, {viewport.ActualWidth})");
        if (path != null)
        {
            Picture(path, "notes-workspace", (FrameworkElement)view.Content, 1180, 728);
            view.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Picture(path, "notes-writing", (FrameworkElement)view.Content, 1180, 728);
            view.CloudFocus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Picture(path, "notes-narrow", (FrameworkElement)view.Content, 760, 400);
            MacFrame.Theme(view, true);
            Picture(path, "notes-evening", (FrameworkElement)view.Content, 1080, 670);
        }

        Fit(760, 400);
        var scroller = WidgetChecks.Children(view.CloudList).OfType<ScrollViewer>().First();
        void Layout()
        {
            view.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
            Fit(760, 400);
        }
        scroller.ScrollToVerticalOffset(980);
        Layout();
        var position = scroller.VerticalOffset;
        var visible = WidgetChecks.Children(view.CloudList).OfType<ListBoxItem>().First(x =>
            x.TranslatePoint(default, scroller).Y is > 0 and < 170);
        var source = view.CloudList.ItemsSource;
        var menu = view.ShowCloudMenu(visible, true)!;
        check(position > 700 && menu.IsOpen && Equals(visible.Tag, "MenuTarget") && opened == 1 &&
            view.CloudList.SelectedValue as string == favorite.Id, "Context target leaves the open note selected without another read");
        menu.IsOpen = false;
        Layout();
        var afterClose = scroller.VerticalOffset;
        wait(view.SelectCloudNoteAsync(favorite.Id));
        Layout();
        check(visible.Tag == null && view.CloudList.ItemsSource == source && Math.Abs(scroller.VerticalOffset - position) < 2 &&
            view.CloudList.SelectedValue as string == favorite.Id, $"Menu close and cached note retain position ({position}, {afterClose}, {scroller.VerticalOffset}), highlight ({visible.Tag == null}, {view.CloudList.SelectedValue as string == favorite.Id}) and rows ({view.CloudList.ItemsSource == source})");
        examples[2] = examples[2] with { Snippet = "更新后的摘要" };
        wait(view.RefreshCloudAsync());
        Layout();
        check(Math.Abs(scroller.VerticalOffset - position) < 2 && view.CloudList.SelectedValue as string == favorite.Id,
            $"Actual catalog change keeps the scroll position and selection by ID ({position}, {scroller.VerticalOffset})");
        scroller.ScrollToHome();
        Layout();
        check(WidgetChecks.Children(view.CloudList).OfType<ListBoxItem>().Count(i => i.IsSelected) == 1,
            "The original selection remains highlighted after returning to the top");
        view.CloudNew.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        view.CloudTitle.Text = remote.Title;
        view.CloudBody.Text = remote.Body!;
        var first = view.WriteCloudAsync("create");
        check(creates == 1 && !first.IsCompleted && pending?.Folder == home.Id && view.CloudTrash.IsEnabled &&
            view.CloudDraft.IsEnabled && view.CloudNew.IsEnabled && view.CloudStatus.Text.Length == 0 &&
            disk.Preview(owner).Rows.Length == examples.Length + 1, "Creation gives an editable local row before the server assigns its ID");
        view.CloudBody.AppendText("带上水彩笔。");
        var second = view.WriteCloudAsync("update");
        check(!second.IsCompleted && updates == 0 && disk.Preview(owner).Opened.Single(n => n.Title == remote.Title)
            .Body == "明天带上水彩笔。", "A second edit overlays the pending create instead of creating a second note");
        wait(view.SelectCloudNoteAsync(favorite.Id));
        check(view.CloudTitle.Text == favorite.Title && view.CloudTrash.IsEnabled,
            "A cached note stays selectable while a new one has no receipt");
        var deleting = view.WriteCloudAsync("trash");
        check(offered == 1 && !deleting.IsCompleted && disk.Preview(owner).Rows.Single(n => n.Id == favorite.Id).Trash,
            "The undo period begins immediately, even behind another note's in-flight create");
        undo.SetResult(false);
        wait(view.SelectCloudNoteAsync(favorite.Id));
        create.SetResult(new() { Account = owner, Handle = "created", Selected = remote with { Paper = pending?.Paper } });
        wait(Task.WhenAll(first, second, deleting));
        check(creates == 1 && updates == 1 && update?.Id == remote.Id && update.Version == remote.Version &&
            disk.Load(owner).Outbox.Length == 0 && disk.Load(owner).Opened.Single(n => n.Id == remote.Id).Body == "明天带上水彩笔。",
            "Only the acknowledged physical ID and version are used for the subsequent update");
        check(view.CloudTitle.Text == favorite.Title && view.CloudBody.Text.ReplaceLineEndings("\n") == favorite.Body &&
            !disk.Load(owner).Rows.Single(n => n.Id == favorite.Id).Trash && offered == 1,
            "Neither the late create nor the update replaces the user's current selection");
        var savedDraft = new NotesArchive.Draft(Key(), favorite, null, "本机草稿", rich.Text, true, DateTimeOffset.Now, rich);
        disk.SaveDraft(owner, savedDraft);
        wait(view.NavigateCloudAsync(new("notes", SourceId: NotesAutomation.SourceId(original)), () => true, savedDraft.Key));
        check(view.CloudTitle.Text == savedDraft.Title && view.EditingDraft && !view.CanSubmit &&
            view.CloudBody.Capture().Same(rich) && disk.Load(owner).Outbox.Length == 0, "Inspecting a formatted draft never resends it");
        view.Close();

        var secondTable = new CloudPiece(Key(), "table", "表格", Key(),
            [["一", "", ""], ["", "", ""], ["", "", ""], ["", "", ""], ["", "", "本机"]]);
        var draftPaper = new CloudPaper([.. legacy.Lines, new([new(CloudPaper.Marker, Piece: secondTable.Key)])],
            [legacy.Objects[0], secondTable]);
        var local = new NotesArchive.Draft(Key(), cached, null, "保留我的输入", draftPaper.Text, false, DateTimeOffset.Now, draftPaper);
        disk.Store(owner, initial.Folders, [.. initial.Rows], cached);
        disk.SaveDraft(owner, local);
        var next = new NotesWindow(new NotesStore(disk), disk);
        next.SetCloud(manager);
        wait(next.OpenDraftAsync(local));
        var blocks = next.CloudBody.Blocks().ToArray();
        check(opened == 2 && blocks.Length == 2 && blocks[0].Cells.Last().Text == "湖边野餐" &&
            blocks[1].Cells.Count() == 15 && blocks[1].Cells.Last().Text == "本机" && next.CloudTitle.Text == local.Title,
            "Opening the old draft first restores just its phone table and keeps the local grid and title");
        next.Close();
        check(disk.Load(owner).Outbox.Length == 0 && disk.Load(owner).Drafts.Contains(local) && updates == 1,
            "Opening and closing a recovered table draft never submits or replaces the stored copy");
        sync.Suspend();
        manager.Notes = null;
    }
}
