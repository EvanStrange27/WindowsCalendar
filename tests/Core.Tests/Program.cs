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
Check(book.Between(midnight, midnight.AddDays(1)).Count() == 2, "Today");
Check(!book.Between(book.Events[0].End, book.Events[1].Start).Any(), "Exclusive bounds");
var task = book.Tasks.First();
var preview = book.PreviewToggle(task.Id)!;
Check(!task.Completed && preview.Completed && book.Tasks.First() == task, "Preview only");
Check(empty.PreviewToggle(task.Id) == null && empty.Apply(preview) == null, "Mode isolation");
Check(book.Apply(preview) is { Completed: true, Revision: 2 }, "Complete");
Check(book.Apply(preview) == null, "Stale version");
Check(book.Apply(book.PreviewToggle(task.Id)!) is { Completed: false, Revision: 3 }, "Reopen");
Console.WriteLine($"Core: {checks} checks passed.");
