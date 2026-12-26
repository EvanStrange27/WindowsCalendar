using WindowsCalendar.Core;

var checks = 0;
void Check(bool valid, string label)
{
    if (!valid) throw new Exception(label);
    checks++;
}

DateOnly day = new(2031, 1, 31);
var book = new CalendarBook(true, day);
var empty = new CalendarBook(false, day);
Check(empty.Events.Count == 0 && empty.Tasks.Count == 0, "Unconfigured");
DateTimeOffset midnight = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
Check(book.Between(midnight, midnight.AddDays(1)).Count() == 4, "Today");
Check(book.Between(book.Events[1].End, book.Events[2].Start).Single().AllDay, "Exclusive bounds");
var task = book.Tasks.First();
var preview = book.PreviewToggle(task.Id)!;
Check(!task.Completed && preview.Completed && book.Tasks.First() == task, "Preview only");
Check(empty.PreviewToggle(task.Id) == null && empty.Apply(preview) == null, "Mode isolation");
Check(book.Apply(preview) is { Completed: true, Revision: 2 }, "Complete");
Check(book.Apply(preview) == null, "Stale version");
Check(book.Apply(book.PreviewToggle(task.Id)!) is { Completed: false, Revision: 3 }, "Reopen");
checks += ReadChecks.Run();
AccessChecks.Run(Check);
checks += UpdateChecks.Run();
MergeChecks.Run(Check);
empty.DisplayOutlookSnapshot("清单", [task]);
Check(empty.Tasks.Count == 1 && empty.PreviewToggle(task.Id) == null, "Read-only Outlook");
Check(new ReadService(empty).Handle("""{"name":"task_list","arguments":{}}""", false, false).Contains("FORBIDDEN"), "No account automation");
try { book.DisplayOutlookSnapshot("清单", [task]); throw new Exception("Demo accepted real tasks"); }
catch (InvalidOperationException) { checks++; }
Check(empty.CoverageOn(day) == CalendarCoverage.NotRead, "Unread is not empty");
Check(book.CoverageOn(day) == CalendarCoverage.Complete, "Demo requires no provider");
empty.DisplayCalendarSnapshot(book.Events, 2, day, day.AddDays(3));
Check(empty.EventsReadAt.HasValue && empty.UnsupportedEvents == 2 && empty.Tasks.Count == 1, "Independent read snapshots");
Check(empty.CoverageOn(day) == CalendarCoverage.Partial && empty.CoverageOn(day.AddDays(2)) == CalendarCoverage.Partial,
    "Skipped resources prevent false empty conclusions");
Check(empty.CoverageOn(day.AddDays(-1)) == CalendarCoverage.OutsideRange &&
    empty.CoverageOn(day.AddDays(3)) == CalendarCoverage.OutsideRange, "Half-open read window");
empty.ClearCalendarSnapshot();
Check(empty.CoverageOn(day) == CalendarCoverage.NotRead && empty.Events.Count == 0 &&
    empty.EventsReadAt == null && empty.UnsupportedEvents == 0, "Clear discarded calendar selection");
Check(empty.TasksReadAt.HasValue && empty.Tasks.Single() == task, "Changing calendars preserves Outlook");
empty.DisplayCalendarSnapshot([], 0, day, day.AddDays(1));
Check(empty.CoverageOn(day) == CalendarCoverage.Complete && empty.Events.Count == 0, "Confirmed empty day");
try { empty.DisplayCalendarSnapshot([], 0, day, day); throw new Exception("Accepted empty interval"); }
catch (ArgumentOutOfRangeException) { checks++; }
try { book.ClearCalendarSnapshot(); throw new Exception("Cleared demo via account path"); }
catch (InvalidOperationException) { checks++; }
try { book.DisplayCalendarSnapshot([], 0, day, day.AddDays(1)); throw new Exception("Demo accepted real events"); }
catch (InvalidOperationException) { checks++; }
Console.WriteLine($"Core: {checks} checks passed.");
