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
        var directory = Directory.CreateTempSubdirectory("WindowsCalendar-Agenda-");
        try { Test(Path.Combine(directory.FullName, "test.sqlite"), check); }
        finally { directory.Delete(true); }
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
            var window = new AgendaWindow(model, () => db.CreateRecoveryPoint());
            window.Open(new(Day: day, NewEvent: true));
            check(window.StartDate.SelectedDate == day && window.EndDate.SelectedDate == day, "Start on selected day");
            window.Subject.Text = "A new event";
            window.Place.Text = "Room 1";
            window.StartTime.Text = "12:00";
            Click(window.Save);
            check(window.Message.Text.Contains("结束时间") && book.Events.Count == 6, "Reject inverted time");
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
            check(!window.Source.IsEnabled && window.Delete.Visibility == Visibility.Visible, "Lock source on existing item");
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
            window.Close();
        }
    }
}
