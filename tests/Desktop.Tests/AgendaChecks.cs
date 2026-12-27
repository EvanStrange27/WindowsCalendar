using System.IO;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Storage;

internal static class AgendaChecks
{
    internal static void Run(Action<bool, string> check)
    {
        check(CalendarWindow.TickObscured(4 * 56, (3 + 52 / 60d) * 56) &&
            CalendarWindow.TickObscured(0, 0) && CalendarWindow.TickObscured(24 * 56, 24 * 56 - 1) &&
            !CalendarWindow.TickObscured(56, 84), "Hide a whole overlapping hour label including midnight and restore it afterwards");
        var state = new PanelState();
        var settingsBook = new CalendarBook(true, new DateOnly(2031, 10, 1));
        using var updates = new UpdateCheck();
        int refreshes = 0;
        var settings = new SettingsWindow(state, settingsBook, false, () => refreshes++,
            () => { }, () => { }, () => { }, () => { }, updates, default);
        settings.Pause.IsChecked = true;
        settings.Sync();
        check(state.Paused && !settings.DemoAccess.IsEnabled && !settings.Activity.IsEnabled && !settings.Assistants.IsEnabled &&
            refreshes == 1, "Pause in settings disables assistant access");
        state.Paused = false;
        state.Locked = true;
        settings.Sync();
        check(settings.Pause.IsChecked == false && settings.LockPosition.IsChecked == true &&
            refreshes == 1 && settings.DemoAccess.IsEnabled, "Tray and settings share the same pause and lock state");
        settings.LockPosition.IsChecked = false;
        check(!state.Locked && refreshes == 2, "Unlocking never toggles pause");
        settings.OpacityChoice.Value = 75;
        settings.Sync();
        check(state.Opacity == .75 && settings.OpacityText.Text == "75%",
            "Opacity changes independently of widget scale");
        settings.SetTrayAvailable(false);
        check(!settings.Through.IsEnabled, "No click-through without a tray");
        settings.SetTrayAvailable(true);
        settings.Through.IsChecked = true;
        check(state.ClickThrough && !state.Locked, "Pass-through is independent of drag locking");
        settings.ShowRecovery();
        check(!state.ClickThrough && !settings.Through.IsEnabled && !settings.Through.IsChecked!.Value,
            "Loss of the tray withdraws pass-through");
        settings.SetTrayAvailable(true);
        check(settings.Assistants.IsEnabled, "Assistant instructions available when resumed");
        state.Privacy = true;
        settings.Sync();
        check(!settings.Assistants.IsEnabled, "Hide the local path during privacy mode");
        settings.Close();
        var layer = new Window { WindowStyle = WindowStyle.None, AllowsTransparency = true, ShowInTaskbar = false };
        _ = new System.Windows.Interop.WindowInteropHelper(layer).EnsureHandle();
        check(DesktopLayer.SetClickThrough(layer, true) && DesktopLayer.IsClickThrough(layer),
            "Layered HWND enables click-through");
        check(DesktopLayer.SetClickThrough(layer, false) && !DesktopLayer.IsClickThrough(layer),
            "Layered HWND restores normal hit testing");
        layer.Close();
        var directory = Directory.CreateTempSubdirectory("WindowsCalendar-Agenda-");
        try
        {
            Startup(directory, check);
            AssistantInstructions(directory, check);
            Test(Path.Combine(directory.FullName, "test.sqlite"), check);
        }
        finally { directory.Delete(true); }
    }

    private static void Startup(DirectoryInfo directory, Action<bool, string> check)
    {
        var folder = directory.CreateSubdirectory("启动 应用").FullName;
        check(!DesktopStartup.IsRedirected(folder) && !Directory.EnumerateFileSystemEntries(folder).Any(),
            "An ordinary profile needs no handoff and the empty write probe is removed");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        const string relative = @"WindowsCalendar\User\probe.tmp";
        var requested = Path.Combine(local, relative);
        var redirected = Path.Combine(local, @"Packages\Example.Test_123\LocalCache\Local", relative);
        check(DesktopStartup.IsPackageCopy(requested, @"\\?\" + redirected) &&
            DesktopStartup.IsPackageCopy(requested, redirected.ToUpperInvariant()),
            "The same LocalAppData name can write into a package's private cache");
        check(!DesktopStartup.IsPackageCopy(requested, @"\\?\" + requested) &&
            !DesktopStartup.IsPackageCopy(requested, redirected + ".other") &&
            !DesktopStartup.IsPackageCopy(requested, redirected.Replace("LocalCache", "Backups")),
            "Do not reroute ordinary, unrelated or backup paths");
        check(DesktopStartup.ExplorerArguments([]) == DesktopStartup.ViaExplorer &&
            DesktopStartup.ExplorerArguments(["--restart", "--settings", "--calendar", "untrusted"]) ==
                DesktopStartup.ViaExplorer + " --restart --settings" &&
            AppLauncher.All.All(app => DesktopStartup.ExplorerArguments([app.Argument]) ==
                DesktopStartup.ViaExplorer + " " + app.Argument),
            "Explorer preserves the panel, restart and individual shortcuts using known arguments only");
        check(DesktopStartup.ExplorerArguments([DesktopStartup.ViaExplorer, "--notes"]) == null &&
            DesktopStartup.ExplorerArguments(["--demo"]) == null,
            "No repeated handoff or transition from an isolated demo to an account");
        var executable = Environment.ProcessPath!;
        var desktop = directory.CreateSubdirectory("快捷方式").FullName;
        var conflict = Path.Combine(desktop, "日历.lnk");
        File.WriteAllText(conflict, "existing");
        var firstInstall = AppLauncher.Install(desktop, executable, folder);
        check(firstInstall is { Created: 3, Paths.Length: 3, Alternate: true } && File.ReadAllText(conflict) == "existing",
            "A foreign shortcut is preserved and the entry is created with a distinct suffix");
        check(AppLauncher.Install(desktop, executable, folder) is { Created: 0, Paths.Length: 3, Alternate: true }
            && Directory.GetFiles(desktop).Length == 4, "Repeated requests refresh the same three links");
        File.Delete(firstInstall.Paths[0]);
        File.Delete(conflict);
        var end = new DateOnly(2031, 12, 31);
        check(AppLauncher.Install(desktop, executable, folder, end) is { Created: 1, Paths.Length: 3 } && Directory.GetFiles(desktop).Length == 3,
            "Installer creates exactly the missing shortcuts");
        var dayFolder = Path.Combine(folder, "Icons", "Calendar");
        var live = Path.Combine(dayFolder, "Today.ico");
        var before = File.ReadAllBytes(live);
        var next = end.AddDays(1);
        AppLauncher.RefreshCalendar(desktop, executable, folder, next);
        var after = File.ReadAllBytes(live);
        check(!before.SequenceEqual(after) && after.SequenceEqual(File.ReadAllBytes(
            Path.Combine(dayFolder, CalendarIcon.FileName(next)))) &&
            !after.SequenceEqual(CalendarIcon.Encode(next.AddMonths(1))) &&
            !after.SequenceEqual(CalendarIcon.Encode(next.AddDays(7))),
            "Year rollover updates weekday and day independently");
        using (var stream = File.OpenRead(live))
        {
            var ico = new System.Windows.Media.Imaging.IconBitmapDecoder(stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            check(ico.Frames.Count == 10 && ico.Frames.Max(f => f.PixelWidth) == 256,
                "The current calendar includes taskbar and high DPI frames");
        }
        var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        try
        {
            dynamic calendarLink = ((dynamic)shell).CreateShortcut(conflict);
            try
            {
                check(((string)calendarLink.IconLocation).Contains(CalendarIcon.FileName(next)) &&
                    (string)calendarLink.Arguments == "--calendar", "Shell link icon advances to the new local date");
            }
            finally { System.Runtime.InteropServices.Marshal.ReleaseComObject((object)calendarLink); }
        }
        finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); }
        foreach (var launcher in AppLauncher.All)
        {
            var app = new Window();
            MacFrame.Prepare(app, 58);
            launcher.Attach(app, true);
            var handle = new System.Windows.Interop.WindowInteropHelper(app).EnsureHandle();
            check(WindowIdentity.Read(handle) == launcher.Identity(true) && app.ShowInTaskbar &&
                System.Windows.Shell.WindowChrome.GetWindowChrome(app).GlassFrameThickness.Left > 0 &&
                app.Icon != null && WindowIcons.Read(handle, 0) != 0 && WindowIcons.Read(handle, 1) != 0 &&
                WindowIcons.Read(handle, 2) == WindowIcons.Read(handle, 0) &&
                WindowIdentity.Shortcut(Path.Combine(desktop, launcher.Name + ".lnk")) == launcher.Identity(false),
                "Window and shortcut have stable per-app identities");
            app.Close();
        }
        File.Delete(conflict);
        AppLauncher.RefreshCalendar(desktop, executable, folder, end);
        check(!File.Exists(conflict), "Refreshing the calendar does not restore a removed shortcut");
        var link = Path.Combine(folder, "WindowsCalendar.lnk");
        var startup = new StartupShortcut(folder, Path.Combine(folder, "WindowsCalendar.exe"));
        using var updates = new UpdateCheck();
        SettingsWindow Open(bool demo) => new(new(), new CalendarBook(demo, new DateOnly(2031, 10, 1)),
            false, () => { }, () => { }, () => { }, () => { }, () => { }, updates, default, startup,
            () => AppLauncher.Install(desktop, executable, folder, end));
        var preview = Open(true);
        check(preview.StartOnLogin.Visibility == Visibility.Collapsed && !File.Exists(link),
            "Demo mode never offers startup registration");
        preview.Close();
        var settings = Open(false);
        check(settings.StartOnLogin.IsChecked == false && !File.Exists(link),
            "Opening settings does not register startup");
        settings.AppShortcuts.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(settings.ShortcutResult.Visibility == Visibility.Visible && settings.ShortcutResult.Text.Contains("创建 1 个") &&
            settings.ShowShortcuts.Visibility == Visibility.Visible && File.Exists(conflict),
            "The settings button restores a missing link and offers to select all three in Explorer");
        settings.AppShortcuts.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(settings.ShortcutResult.Text.Contains("已有") && Directory.GetFiles(desktop).Length == 3,
            "Existing shortcuts have a clear result even when all three were present");
        void Toggle(SettingsWindow window, bool value)
        {
            window.StartOnLogin.IsChecked = value;
            window.StartOnLogin.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        }
        Toggle(settings, true);
        settings.Close();
        var reopened = Open(false);
        check(reopened.StartOnLogin.IsChecked == true && File.Exists(link), "Startup shortcut survives reopening");
        var other = new StartupShortcut(folder, Path.Combine(folder, "other.exe"));
        check(other.Apply(false) == null && other.Apply(true) == null && startup.Apply() == true,
            "Never replace or remove another app's shortcut");
        Toggle(reopened, false);
        check(reopened.StartOnLogin.IsChecked == false && !File.Exists(link), "Remove this copy's startup shortcut");
        reopened.Close();
    }

    private static void AssistantInstructions(DirectoryInfo directory, Action<bool, string> check)
    {
        var folder = directory.CreateSubdirectory("工具 & Demo's [version]");
        var missing = new AssistantWindow(false, folder.FullName);
        check(!missing.Fields.IsEnabled && missing.Executable.Text.Length == 0 &&
            missing.Note.Text.Contains("wcal.exe"), "Never substitute a different CLI");
        missing.Close();
        var cli = Path.Combine(folder.FullName, "wcal.exe");
        File.WriteAllText(cli, "inert test file");
        foreach (bool demo in new[] { true, false })
        {
            var guide = new AssistantWindow(demo, folder.FullName);
            check(guide.Fields.IsEnabled && guide.Executable.Text == cli && guide.Executable.IsReadOnly,
                "Literal executable path handles spaces, punctuation and non-ASCII");
            var mode = demo ? " --demo" : "";
            check(guide.Arguments.Text == "mcp serve --stdio" + mode &&
                guide.StatusCommand.Text == @".\wcal.exe system status" + mode + " --json",
                "Status and MCP commands target the current mode");
            check(guide.RegisteredName.Text == (demo ? "windowscalendar-demo" : "windowscalendar") &&
                guide.DotTask.Text.Contains(guide.RegisteredName.Text) &&
                guide.DotTask.Text.Contains("system_status") && guide.DotTask.Text.Contains("未执行") &&
                !guide.DotTask.Text.Contains(folder.Name), "Mode-specific and path-free Dot prompt");
            check(guide.DotTask.Text.Contains("演示") == demo && !guide.DotTask.Text.Contains("change_apply"),
                "Dot prompt is read-only and cannot mix contexts");
            guide.Close();
        }
    }

    private static void Test(string path, Action<bool, string> check)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var day = new DateTime(2031, 10, 1);
        var book = new CalendarBook(true, DateOnly.FromDateTime(day));
        string created;
        using (var db = new WorkspaceStore(path))
        {
            var model = new DemoWorkspace(book, db);
            var card = new TaskCard(book, new PanelState(), () => { });
            int toggles = 0;
            card.ToggleTask += _ => toggles++;
            var firstBox = card.Rows.Children.OfType<DockPanel>().First().Children.OfType<CheckBox>().Single();
            var peer = new System.Windows.Automation.Peers.CheckBoxAutomationPeer(firstBox);
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer;
            toggle.Toggle();
            toggle.Toggle();
            check(toggles == 2, "Assistive technology completion and reopening must reach the same handler");
            var window = new AgendaWindow(model, () => db.CreateRecoveryPoint());
            window.Open(new(Day: day, NewEvent: true));
            check(window.StartDate.SelectedDate == day && window.EndDate.SelectedDate == day, "Start on selected day");
            window.Subject.Text = "A new event";
            window.Place.Text = "Room 1";
            window.StartTime.Text = "12:00";
            Click(window.Save);
            check(window.Message.Text.Contains("结束时间") && book.Events.Count == 6, "Reject inverted time");
            window.Point.IsChecked = true;
            check(window.EndRow.Visibility == Visibility.Collapsed && window.FlushChanges() &&
                model.Queue.Drafts.Single().Data.When?.IsPoint == true, "Point drafts ignore the hidden end");
            window.Point.IsChecked = false;
            window.StartTime.Text = "9:30";
            check(window.FlushChanges() && model.Queue.Drafts.Count == 1, "Save a pending date");
            window.Subject.Text = "Updated";
            Click(window.Save);
            var added = book.Events.Single(e => e.Title == "Updated");
            created = added.Id;
            check(added.Location == "Room 1" && model.Queue.Drafts.Count == 0 && book.Events.Count == 7,
                "Save the latest event from controls");
            window.Place.Text = "temporary";
            window.Place.Text = "Room 1";
            check(window.FlushChanges() && model.Queue.Drafts.Count == 0, "No draft for unchanged form values");
            Click(window.Save);
            check(book.Events.Single(e => e.Id == created).Revision == added.Revision, "No revision for a no-op");
            window.Place.Text = "temporary";
            window.FlushChanges();
            window.Place.Text = "Room 1";
            check(window.FlushChanges() && model.Queue.Drafts.Count == 0, "Discard reverted autosave");
            check(window.Source.IsEnabled && window.Delete.Visibility == Visibility.Visible, "Existing event allows a move");
            window.Source.SelectedIndex = 1 - window.Source.SelectedIndex;
            Click(window.Save);
            check(book.Events.Single(e => e.Id == created).SourceId != added.SourceId && book.Events.Count == 7,
                "Demo move keeps a single event with the same id");
            window.AllDay.IsChecked = true;
            window.EndDate.SelectedDate = day.AddDays(2);
            Click(window.Save);
            var full = book.Events.Single(e => e.Id == created);
            check(full.AllDay && full.Start.Date == day && full.End.Date == day.AddDays(3) &&
                window.EndDate.SelectedDate == day.AddDays(2), "Inclusive dates for users, exclusive end for providers");
            window.Search.Text = "upd";
            check(window.Items.Children.OfType<Button>().Count() == 1, "Filter by title without case");
            window.Open(new(Day: day.AddDays(1), NewTask: true));
            check(window.HasDue.IsChecked == true && window.Due.SelectedDate == day.AddDays(1), "Due date from calendar");
            window.Notes.Text = "draft";
            Click(window.Save);
            check(window.Message.Text.Contains("标题"), "Block a blank title without losing the draft");
            window.Close();
            check(model.Queue.Drafts.Single().Data.Notes == "draft", "Closing flushes unfinished work");
        }
        using (var db = new WorkspaceStore(path))
        {
            var model = new DemoWorkspace(book, db);
            var window = new AgendaWindow(model, () => db.CreateRecoveryPoint());
            window.Open(new(model.Queue.Drafts.Single().ItemId.ToString("N")));
            check(window.Subject.Text == "" && window.Notes.Text == "draft", "Reopen a draft from disk");
            window.Subject.Text = "Local only";
            window.HasDue.IsChecked = false;
            window.Done.IsChecked = true;
            Click(window.Save);
            check(book.Tasks.Single(t => t.Title == "Local only") is { Completed: true, DueDate: null },
                "Save undated completed task");
            window.Subject.Text = "Do not keep";
            window.FlushChanges();
            Click(window.Cancel);
            check(model.Queue.Drafts.Count == 0 && book.Tasks.Any(t => t.Title == "Local only"), "Discard uncommitted content");
            model.Delete(created, DateTimeOffset.UtcNow);
            window.RefreshList();
            check(window.Undo.Visibility == Visibility.Visible && book.Events.Count == 6, "Undo offered after deletion");
            Click(window.Undo);
            check(window.Undo.Visibility == Visibility.Collapsed && book.Events.Any(e => e.Id == created),
                "Undo restores the same entry");
            var task = book.Tasks.Single(t => t.Title == "Local only");
            window.Open(new(task.Id));
            window.Subject.Text = "Renamed";
            model.Toggle(task, DateTimeOffset.UtcNow);
            Click(window.Save);
            check(book.Tasks.Single(t => t.Id == task.Id) is { Title: "Renamed", Completed: false } &&
                model.Queue.Drafts.Count == 0, "Merge independent updates into one revision");
            window.Close();
            var choice = ReviewAction.Cancel;
            var conflicts = new AgendaWindow(model, () => db.CreateRecoveryPoint(), review =>
            {
                var compare = new ReviewWindow(review);
                check(compare.Differences.Children.Count >= 3, "Show three copies for review");
                compare.Close();
                return choice;
            });
            conflicts.Open(new(task.Id));
            conflicts.Subject.Text = "Mine";
            var original = model.Edit(task.Id);
            model.Apply(original with { Data = original.Data with { Title = "Updated separately", Notes = "new" } },
                DateTimeOffset.UtcNow);
            Click(conflicts.Save);
            check(model.Queue.Drafts.Single().Data.Title == "Mine" &&
                book.Tasks.Single(t => t.Id == task.Id).Title == "Updated separately", "Keep editing on cancel");
            choice = ReviewAction.Local;
            Click(conflicts.Save);
            check(book.Tasks.Single(t => t.Id == task.Id) is { Title: "Mine", Notes: "new" } &&
                model.Queue.Drafts.Count == 0, "Select conflicting title only");
            model.Delete(task.Id, DateTimeOffset.UtcNow);
            conflicts.Subject.Text = "Another";
            choice = ReviewAction.Copy;
            Click(conflicts.Save);
            check(model.Queue.Drafts.Single().ExpectedRevision == 0 && conflicts.Subject.Text == "Another" &&
                !book.Tasks.Any(t => t.Id == task.Id), "Confirm save-as without resurrection");
            conflicts.Close();
        }
    }
}
