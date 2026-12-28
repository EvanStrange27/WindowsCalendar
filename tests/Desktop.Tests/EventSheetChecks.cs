using System.IO;
using System.Collections.Generic;
using System.Threading;
using WindowsCalendar.ICloud;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Storage;

internal static partial class ReminderChecks
{
    private sealed class LostFileSession : ICloudSession
    {
        internal int Writes, Reads;
        internal byte[] Data = "No"u8.ToArray();
        public Task<IReadOnlyList<CloudCalendar>> DiscoverAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<CalendarSnapshot> ReadForSyncAsync(CalendarSelection s, DateTimeOffset a, DateTimeOffset b,
            CancellationToken ct) => throw new InvalidOperationException();
        public Task<byte[]> FileAsync(CalendarSelection s, SourceBinding source, RemoteItem item, EventFile file,
            CancellationToken ct) { Reads++; return Task.FromResult(Data); }
        public Task<DeliveryReceipt> SaveAsync(CalendarSelection s, DeliveryAttempt attempt, CancellationToken ct)
        { Writes++; return Task.FromResult(new DeliveryReceipt(Delivery.Uncertain)); }
    }

    private static void RecoverEventFiles(Action<bool, string> check, string root)
    {
        var day = new DateTimeOffset(2031, 2, 2, 0, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(day.Date);
        var book = new CalendarBook(false, today);
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(root, "file-receipt.db")));
        var calendar = new CloudCalendar("book", new Uri("https://caldav.icloud.com/cal/"), "个人", null, true);
        var scope = new CalendarSelection([calendar], calendar);
        var provider = new LostFileSession();
        CalendarSnapshot Snapshot(params RemoteItem[] items) => new([], 0) { Resources = new() { [calendar.Id] = [.. items] } };
        owner.ReadCalendars(scope, Snapshot(), today, today.AddDays(2));
        var session = owner.CalendarEditor(provider, scope, () => true, () => { });
        var file = EventFile.Upload("便签.txt", "Hi"u8.ToArray());
        var data = new ItemData(session.Calendar!, "回读", When: new(day, day.AddHours(1), "UTC")).WithFiles([file]);
        var queued = session.Stage(new(Guid.NewGuid(), Guid.NewGuid(), 0, data), day);
        var lost = session.DispatchAsync(queued, default, day.AddSeconds(5)).GetAwaiter().GetResult();
        var uid = $"wcal-{lost.Id:N}";
        var saved = new EventFile(Guid.NewGuid().ToString("N"), file.Name, file.MediaType, 2, EventFileKind.Managed);
        var snapshot = Snapshot(new RemoteItem("/cal/" + uid + ".ics", "v2", data.WithFiles([saved]), true, UniqueId: uid));
        void Check()
        {
            owner.VerifyFilesAsync(provider, scope, snapshot, default).GetAwaiter().GetResult();
            owner.ReadCalendars(scope, snapshot, today, today.AddDays(2));
        }
        Check();
        check(provider.Writes == 1 && provider.Reads == 1 && session.Queue.Items.Count == 1 &&
            session.Queue.Find(queued.Change.RequestId)?.State == DispatchState.NeedsReview,
            "A dropped file receipt with wrong bytes neither confirms nor creates a duplicate");
        provider.Data = "Hi"u8.ToArray();
        Check();
        check(provider.Writes == 1 && provider.Reads == 2 && session.Queue.Items.Single().Value.Data.Files.Single() == saved &&
            session.Queue.Find(queued.Change.RequestId)?.State == DispatchState.Confirmed,
            "A subsequent pull verifies all bytes without another write and clears staged bytes");
    }

    private static void CopyEventAttachments(Action<bool, string> check, string root)
    {
        using var db = new WorkspaceStore(Path.Combine(root, "files-copy.db"));
        var queue = new ChangeQueue(db);
        var source = queue.Bind(SourceKind.ICloud, "home", "个人");
        var target = queue.Bind(SourceKind.ICloud, "work", "项目");
        var day = new DateTimeOffset(2031, 2, 2, 0, 0, 0, TimeSpan.Zero);
        var file = new EventFile(Guid.NewGuid().ToString("N"), "便签.txt", "text/plain", 2, EventFileKind.Managed);
        var data = new ItemData(source.Id, "试验", When: new(day, day.AddHours(1), "UTC")).WithFiles([file]);
        queue.Refresh(source, source.Identity, [new RemoteItem("event", "original", data, true)], day);
        var row = queue.Items.Single();
        int loads = 0;
        var session = new EditorSession(queue, [source, target], source.Id, () => true, () => { },
            (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask)
        {
            LoadEventFile = (_, _, _, _) => { loads++; return Task.FromResult("Hi"u8.ToArray()); },
            MoveTargets = new System.Collections.Generic.Dictionary<string, string[]> { [source.Id] = [target.Id] },
            WritableCalendars = [source.Id, target.Id], Deletable = [source.Id],
            CalendarOwners = new System.Collections.Generic.Dictionary<string, string?> { [source.Id] = "一", [target.Id] = "二" }
        };
        var id = row.Id.ToString("N");
        check(session.Destinations(session.Edit(id)).SequenceEqual([source.Id]),
            "A managed reference cannot be moved to another account");
        var copy = session.PrepareQuickAsync(new(Id: id, Revision: row.Revision,
            Command: ItemCommand.Duplicate), default).GetAwaiter().GetResult();
        check(copy?.Data.Files.Single() is { Kind: EventFileKind.Upload, Replaces: null } upload &&
            upload.Key != file.Key && "Hi"u8.SequenceEqual(upload.Bytes()) && loads == 1 && queue.Item(row.Id) == row,
            "A duplicate owns an independent file snapshot without a managed id");
    }

    private static void EventSheets(Action<bool, string> check, string root, string? path)
    {
        RecoverEventFiles(check, root);
        CopyEventAttachments(check, root);
        var external = new Rect(-1800, 100, 1800, 1024);
        var size = new Size(550, 950);
        var right = App.DetailPosition(size, external, new(-1300, 110, 160, 24), 1.25);
        var left = App.DetailPosition(size, external, new(-170, 1080, 160, 22), 1.25);
        check(right.Left == -1125 && right.Top == external.Top &&
            left.Right == -185 && left.Bottom == external.Bottom, "Calendar details flip at monitor edges and remain visible");
        var day = new DateTime(2031, 1, 31);
        var book = new CalendarBook(true, DateOnly.FromDateTime(day));
        using var db = new WorkspaceStore(Path.Combine(root, "calendar.db"));
        var workspace = new DemoWorkspace(book, db);
        var session = new EditorSession(workspace);
        var sheet = new EventSheet(session, new(Day: day, NewEvent: true, Clock: new(23, 0)), null, book.Events);
        check(sheet.StartDay.SelectedDate == day && sheet.EndDay.SelectedDate == day.AddDays(1) &&
            sheet.StartClock.Text == "23:00" && sheet.EndClock.Text == "00:00" && !sheet.Save.IsEnabled,
            "Create at the clicked day and time with a disabled checkmark until a title is supplied");
        var calendar = new Calendar
        {
            Style = sheet.StartDay.CalendarStyle, FirstDayOfWeek = sheet.StartDay.FirstDayOfWeek,
            DisplayDate = day, SelectedDate = day, Language = sheet.Language
        };
        calendar.Measure(new Size(320, 320));
        calendar.Arrange(new Rect(0, 0, 320, 320));
        calendar.UpdateLayout();
        var days = WidgetChecks.Children(calendar).OfType<CalendarDayButton>().ToArray();
        check(days.Length == 42 && days.Single(x => x.IsSelected).DataContext is DateTime date && date == day &&
            days[0].ActualWidth >= 32 && days[0].ActualHeight >= 32, "Sheet day picker uses six full weeks with readable selection targets");
        calendar.DisplayMode = CalendarMode.Year;
        calendar.UpdateLayout();
        check(WidgetChecks.Children(calendar).OfType<CalendarButton>().Count(x => x.ActualHeight >= 32) == 12,
            "Month selection grid retains the large targets");
        calendar.DisplayMode = CalendarMode.Month;
        TimeOnly chosen = default;
        var wheel = new ClockWheel(value => chosen = value);
        wheel.Reset(new(23, 59));
        wheel.Advance(1, 1);
        check(chosen == new TimeOnly(23, 0), "Minute wheel wraps independently of hour");
        wheel.Advance(0, 1);
        check(chosen == new TimeOnly(0, 0), "Hour wheel rolls to midnight");
        wheel.Advance(1, -1);
        check(chosen == new TimeOnly(0, 59), "Wheel allows single-minute adjustments in either direction");
        if (path != null)
        {
            Picture(path, "clock-wheel", wheel, 184, 212);
            Picture(path, "date-picker", calendar, 320, 320);
            Picture(path, "event-create", sheet.Shell, 440, 774);
            sheet.Scroll.ScrollToBottom();
            Picture(path, "event-create-more", sheet.Shell, 440, 774);
        }
        sheet.Subject.Text = "团队复盘";
        sheet.Location.Text = "研讨室";
        sheet.Notes.Text = "准备资料\r\n带上笔记";
        sheet.First.SelectedIndex = 5;
        sheet.Second.SelectedIndex = 7;
        sheet.Third.SelectedIndex = 8;
        sheet.Travel.SelectedIndex = 3;
        sheet.Repeat.SelectedIndex = 2;
        sheet.Url.Text = "https://example.invalid/meeting";
        var attachmentPath = Path.Combine(root, "清单 文档.txt");
        File.WriteAllText(attachmentPath, "文件预览");
        var attachmentBytes = File.ReadAllBytes(attachmentPath);
        void PickAttachment()
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var task = dispatcher.Invoke<Task>(() => sheet.AttachFilesAsync([attachmentPath]));
            var timeout = DateTime.UtcNow.AddSeconds(5);
            while (!task.IsCompleted && DateTime.UtcNow < timeout)
                dispatcher.Invoke(DispatcherPriority.Background, () => { });
            if (!task.IsCompleted) throw new TimeoutException("Picking an event file");
            task.GetAwaiter().GetResult();
        }
        PickAttachment();
        File.WriteAllText(attachmentPath, "已修改的磁盘文件");
        var storedFile = sheet.Build().Data.Files.Single();
        check(storedFile.Name == "清单 文档.txt" && storedFile.Bytes().SequenceEqual(attachmentBytes) &&
            sheet.FileItems.Children.OfType<StackPanel>().Single().ContextMenu is AppMenu &&
            sheet.FileTotal.Text.StartsWith("1 个"), "Picking an event attachment snapshots its data and offers per-file actions");
        if (path != null)
        {
            sheet.Scroll.ScrollToBottom();
            Picture(path, "event-files-edit", sheet.Shell, 440, 774);
        }
        var saved = sheet.Build();
        check(sheet.Save.IsEnabled && saved.Data.Options is { Repeat: "FREQ=WEEKLY", TravelMinutes: 15 } &&
            saved.Data.Alarms().SequenceEqual([30, 60, 120]) && saved.Data.When!.Start.Date == day &&
            saved.Data.When.End.Date == day.AddDays(1), "Build all fields and three alarms");
        sheet.RemoveAttachment(storedFile);
        check(sheet.Build().Data.Files.Count == 0 && sheet.FileItems.Children.Count == 0,
            "Removing an attachment updates both the draft and the sheet");
        PickAttachment();
        sheet.StartDay.SelectedDate = day.AddDays(7);
        check(sheet.EndDay.SelectedDate == day.AddDays(8), "Moving the start date preserves the overnight duration");
        sheet.AllDay.IsChecked = true;
        sheet.SetAllDay();
        check(sheet.Build().Data.When is { AllDay: true } full && full.End.Date == day.AddDays(8) &&
            sheet.EndDay.SelectedDate == day.AddDays(7), "Inclusive all-day controls map to exclusive stored dates");
        sheet.First.SelectedIndex = 0;
        check(sheet.Build().Data.Alarms().SequenceEqual([60, 120]), "Removing an alarm compacts the remaining alarms");
        check(sheet.FlushDraft() && session.Queue.Drafts.Count == 1, "Edits can be restored from an encrypted draft");
        check(session.Queue.Drafts.Single().Data.Files.Single().Name == "清单 文档.txt",
            "Event attachments persist in the encrypted draft");
        sheet.CommitAsync(false).GetAwaiter().GetResult();
        var withFile = book.Events.Single(e => e.Title == "团队复盘");
        var detailFiles = new EventSheet(session, new(Id: withFile.Id), withFile, book.Events);
        check(detailFiles.MoreDetail.Visibility == Visibility.Visible && detailFiles.FilesCard.Visibility == Visibility.Visible &&
            detailFiles.FileDetails.Children.OfType<StackPanel>().Single().Tag is EventFile { Name: "清单 文档.txt" },
            "Details show the saved attachment");
        var openFile = WidgetChecks.Children(detailFiles.FileDetails).OfType<Button>()
            .Single(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("预览 · "));
        openFile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(WidgetChecks.Children(detailFiles.FileDetails).OfType<ContentControl>().Any(c =>
            c.Content is TextBox { Text: "已修改的磁盘文件", IsReadOnly: true }), "Explicit inline text preview");
        if (path != null)
        {
            Picture(path, "event-files-view", detailFiles.Shell, 440, 774);
            detailFiles.Scroll.ScrollToBottom();
            Picture(path, "event-files-bottom", detailFiles.Shell, 440, 774);
        }
        detailFiles.Close();
        check(session.Queue.Drafts.Count == 0 && book.Events.Any(e => e.Title == "团队复盘" && e.Options?.TravelMinutes == 15),
            "Demo save uses the same queue and releases the draft");
        var allDay = new EventSheet(session, new(Day: day, NewEvent: true, AllDay: true), null, book.Events);
        check(allDay.AllDay.IsChecked == true && allDay.StartDay.SelectedDate == allDay.EndDay.SelectedDate, "Create from all-day lane");
        allDay.Close();
        var range = new EventSheet(session, new(Day: day, NewEvent: true, AllDay: true, Duration: TimeSpan.FromDays(3)),
            null, book.Events);
        check(range.EndDay.SelectedDate == day.AddDays(2), "All-day drag spans display both inclusive endpoints");
        range.Subject.Text = "跨周活动";
        range.CommitAsync(false).GetAwaiter().GetResult();
        var trip = book.Events.Single(e => e.Title == "跨周活动");
        var drag = new EditorRequest(Day: day.AddDays(7), Id: trip.Id, Revision: trip.Revision,
            AllDay: true, Duration: TimeSpan.FromDays(3));
        var stale = new EventSheet(session, drag with { Revision = trip.Revision + 1 }, trip, book.Events);
        check(!stale.Dirty && stale.Detail.Visibility == Visibility.Visible, "Ignore outdated drag requests");
        stale.Close();
        var moved = new EventSheet(session, drag, trip, book.Events);
        check(moved.Dirty && moved.Build().Data.When is { AllDay: true } movedRange &&
            movedRange.Start.Date == day.AddDays(7) && movedRange.End.Date == day.AddDays(10) &&
            book.Events.Single(e => e.Id == trip.Id).Start.Date == day, "Moving an all-day span opens a preview only");
        moved.CommitAsync(false).GetAwaiter().GetResult();
        check(book.Events.Single(e => e.Id == trip.Id).Start.Date == day.AddDays(7), "Apply only the confirmed date selection");
        var lostTarget = new EventSheet(session, new(Day: day, NewEvent: true, Destination: "missing"), null, book.Events);
        check(lostTarget.Sources.SelectedIndex == 0 &&
            lostTarget.SourceNotice.Visibility == Visibility.Visible, "Missing explicit targets require an explicit choice");
        lostTarget.Close();

        DateTimeOffset start = day.AddHours(13.5);
        var data = new ItemData(DemoWorkspace.Work, "周末观影 · 提前取票并在影院门口集合，记得带上会员卡",
            "取票后请核对厅号。稍后在附近的咖啡店见。", When: new(start, start.AddMinutes(151), DemoWorkspace.Zone),
            Options: new(Repeat: "FREQ=DAILY;INTERVAL=10")).WithAlarms(30, 60);
        var id = workspace.Apply(new(Guid.NewGuid(), Guid.NewGuid(), 0, data), start).Change.ItemId.ToString("N");
        var movie = book.Events.Single(e => e.Id == id) with { Accent = "#0989F7" };
        var displayed = book.DisplayEvents(day);
        var next = new EditorRequest(Id: id, Occurrence: start.LocalDateTime.AddDays(10));
        var later = DemoSeries.Resolve(displayed, next);
        check(later is { Recurring: true } && later.SeriesId == id && later.Start == start.AddDays(10) &&
            later.End - later.Start == TimeSpan.FromMinutes(151) && book.Events.Count(e => e.Id == id) == 1,
            "Only the display repeats the local series, preserving its duration and stable row");
        check(DemoSeries.Resolve(displayed, next with { Occurrence = day.AddDays(9) }) == null,
            "A removed occurrence cannot silently open another date");
        var nextSheet = new EventSheet(session, next, later, displayed);
        check(nextSheet.Schedule.Text.Contains("2月10日") && nextSheet.Delete.Content.ToString() == "删除整个系列",
            "A later slot shows its own date and the explicit demo delete scope");
        nextSheet.BeginEdit();
        check(nextSheet.ScopeHint.Visibility == Visibility.Visible && nextSheet.Build().Data == data,
            "Local edit clearly targets the original series, without shifting it to the second occurrence");
        nextSheet.Close();
        var real = new CalendarBook(false, DateOnly.FromDateTime(day));
        real.DisplayCalendarSnapshot([later!], 0, new(2031, 1, 1), new(2031, 12, 1));
        check(ReferenceEquals(real.DisplayEvents(day), real.Events), "Never expand provider slots or subscriptions a second time");
        var overlap = new Appointment("read", "领取资料", start, start, "ics:demo", "社区活动", Accent: "#FFB806",
            Location: "https://example.invalid/info", Notes: string.Join("\n", Enumerable.Repeat("在指定的时间内携带凭证到场。", 6)),
            Zone: "UTC", UnresolvedReminder: true) { Options = new(First: 15, Second: 60, Third: 360) };
        var detail = new EventSheet(session, new(Id: id), movie, [movie, overlap]);
        check(detail.Detail.Visibility == Visibility.Visible && detail.Edit.Visibility == Visibility.Visible &&
            detail.Pattern.Text.Contains("10天") && detail.Chart.Children.Count > 5 && !detail.Dirty,
            "Details open in read mode with schedule, recurrence and adjacent events");
        if (path != null) Picture(path, "event-detail", detail.Shell, 440, 778);
        detail.BeginEdit();
        check(detail.Build().Data == data && !detail.Dirty, "Open and edit without rewriting original seconds or alarm data");
        detail.Close();
        var editFromDay = new EventSheet(session, new(Id: id, Revision: movie.Revision, StartEditing: true),
            movie, [movie, overlap], dark: true);
        check(editFromDay.Form.Visibility == Visibility.Visible && !editFromDay.Dirty &&
            editFromDay.Build().Data == data, "Day inspector opens the editable revision directly without changing it");
        if (path != null) Picture(path, "event-edit-dark", editFromDay.Shell, 440, 778);
        editFromDay.Close();
        var readOnly = new EventSheet(null, new(Id: overlap.Id, Revision: overlap.Revision, StartEditing: true), overlap, [movie, overlap]);
        check(readOnly.Edit.Visibility != Visibility.Visible && !readOnly.First.IsEnabled &&
            readOnly.Delete.Content.ToString() == "取消订阅此日历" && readOnly.DetailLocation.Children.Count == 2,
            "Subscription has an openable URL and three read-only alarms, never a delete-event command");
        check(!EventSheet.SafeUrl("file:///example", out _) && !EventSheet.SafeUrl("https://user@example.invalid", out _) &&
            EventSheet.SafeUrl("https://example.invalid", out _), "Open only explicit web URLs");
        if (path != null) Picture(path, "event-readonly", readOnly.Shell, 440, 778);
        readOnly.Close();
        check(EventSheet.PendingNotice(DispatchState.Queued).Contains("全局同步") &&
            EventSheet.PendingNotice(DispatchState.Sending).Contains("正在同步") &&
            EventSheet.PendingNotice(DispatchState.Conflict).Contains("编辑普通日程") &&
            EventSheet.PendingNotice(DispatchState.NeedsReview).Contains("读取所选日程") &&
            EventSheet.PendingNotice(DispatchState.NeedsReview).Contains("请勿重复提交"),
            "Calendar detail distinguishes queued edits, delivery, conflict and unknown outcome");
        SeriesSheet(check, root, path);
    }

    private static void SeriesSheet(Action<bool, string> check, string root, string? path)
    {
        using var db = new WorkspaceStore(Path.Combine(root, "series-move.db"));
        var queue = new ChangeQueue(db);
        var source = queue.Bind(SourceKind.ICloud, "first", "工作");
        var target = queue.Bind(SourceKind.ICloud, "second", "居家");
        var day = new DateTimeOffset(2031, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var data = new ItemData(source.Id, "定期检查", When: new(day, day.AddMinutes(5), "UTC"),
            Options: new(Repeat: "FREQ=DAILY;INTERVAL=10"));
        var change = data with { Title = "改期的检查", When = new(day.AddDays(11), day.AddDays(11).AddMinutes(10), "UTC") };
        var item = new RemoteItem("/fixture#20310112T000000Z", "version", change, false, UniqueId: "fixture",
            Recurring: true, OccurrenceKey: "20310112T000000Z", SeriesMaster: data, HasExceptions: true)
            { SeriesContentTag = new string('F', 64) };
        queue.Refresh(source, source.Identity, [item], day);
        queue.Refresh(target, target.Identity, [], day);
        var row = queue.Items.Single();
        var slot = new Appointment(row.Id.ToString("N"), change.Title, change.When!.Start, change.When.End,
            source.Id, source.Name, Revision: (int)row.Revision, Zone: "UTC", Recurring: true, SeriesId: "fixture")
            { Options = data.Options };
        int sends = 0, reads = 0;
        var session = new EditorSession(queue, [source, target], source.Id, () => true, () => { }, (attempt, _) =>
        {
            sends++;
            check(attempt.Remote == item && attempt.Destination == target &&
                attempt.Operation.Change is { WholeSeries: true } confirmed && confirmed.Data == data && confirmed.Baseline == data,
                "The modal submits the original master, preserving the exception as the selected occurrence");
            var copy = item with
            {
                Id = $"/target/wcal-move-{attempt.Operation.Id:N}.ics#{item.OccurrenceKey}", Version = "copy",
                Data = change with { SourceId = target.Id }, SeriesMaster = data with { SourceId = target.Id }
            };
            return Task.FromResult(new DeliveryReceipt(Delivery.Verified, copy));
        }, _ => { reads++; return Task.CompletedTask; })
        {
            MoveTargets = new System.Collections.Generic.Dictionary<string, string[]> { [source.Id] = [target.Id] },
            WritableCalendars = [source.Id, target.Id], Deletable = [source.Id],
            CalendarOwners = new System.Collections.Generic.Dictionary<string, string?> { [source.Id] = "一", [target.Id] = "二" },
            DisplayNames = new System.Collections.Generic.Dictionary<string, string> { [source.Id] = "账户 1 · 工作", [target.Id] = "账户 2 · 居家" }
        };
        var sheet = new EventSheet(session, new(Id: slot.Id), slot, [slot]);
        sheet.BeginEdit();
        check(sheet.Scope.Visibility == Visibility.Visible && !sheet.Sources.IsEnabled && sheet.Build().Data == change,
            "A single changed occurrence cannot move a series");
        sheet.SwitchScope(true);
        check(sheet.Sources.IsEnabled && sheet.Sources.Items.Count == 2 && !sheet.Dirty && sheet.Build().Data == data,
            "Entire series enables writable destinations for a removable source and a complete document");
        sheet.Sources.SelectedIndex = 1;
        var desired = sheet.Build();
        check(desired.MoveTo == target.Id && sheet.MoveHint.Text.Contains("整个系列"), "Explicit series move and exception warning");
        if (path != null) Picture(path, "event-series-move", sheet.Shell, 440, 778);
        check(desired.WholeSeries && sheet.OwnedWindows.Count == 0,
            "The selected move scope is visible in the sheet with no second modal");
        sheet.Subject.Text = "误改";
        bool protectedEdits = false;
        try { sheet.Build(); } catch (FormatException) { protectedEdits = true; }
        check(protectedEdits && sends == 0, "A move cannot discard concurrent series edits");
        sheet.Subject.Text = data.Title;
        sheet.CommitAsync(false).GetAwaiter().GetResult();
        check(sends == 1 && reads == 1 && queue.Outstanding.Count == 0,
            "One delivery and one fresh snapshot after a verified series move");
    }
}
