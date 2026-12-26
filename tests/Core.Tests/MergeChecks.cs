using WindowsCalendar.Core;

internal static class MergeChecks
{
    internal static void Run(Action<bool, string> check)
    {
        DateTimeOffset date = new(2031, 10, 2, 9, 30, 0, TimeSpan.Zero);
        var span = new EventSpan(date, date.AddHours(1), "UTC");
        var original = new ItemData("fixture", "base", "notes", When: span, Location: "initial");
        var mine = original with { Title = "mine", Notes = null };
        var latest = original with { Location = "phone" };
        var combined = ItemMerge.Compare(original, mine, latest);
        check(!combined.HasConflict && combined.Resolve() == mine with { Location = "phone" },
            "Combine new title, cleared notes and remote location");
        check(ItemMerge.Compare(original, mine, mine).Resolve() == mine, "Identical edits converge");
        var overlapping = ItemMerge.Compare(original, mine, latest with { Title = "another" });
        check(overlapping.Fields.SequenceEqual([ChangeField.Title]), "Only the overlapping field conflicts");
        try { overlapping.Resolve(); throw new Exception("Silent conflict"); }
        catch (ChangeRejected ex) { check(ex.Code == "CONFLICT", "An explicit choice is mandatory"); }
        check(overlapping.Resolve(ConflictChoice.Local) == mine with { Location = "phone" },
            "Choosing local title keeps the other location");
        check(overlapping.Resolve(ConflictChoice.Latest) == latest with { Title = "another", Notes = null },
            "Choosing latest title keeps unrelated local edits");
        var moved = original with { When = span with { End = date.AddHours(2) } };
        var alarm = original with { ReminderMinutes = 15 };
        check(ItemMerge.Compare(original, moved, alarm).Fields.SequenceEqual([ChangeField.Schedule]),
            "Do not silently retime an alarm");
        var task = new ItemData("list", "base");
        check(ItemMerge.Compare(task, task with { Completed = true }, task with { Title = "title" })
            .Resolve() == task with { Completed = true, Title = "title" }, "Completion independent of title");
        check(ItemMerge.Compare(task, task with { DueDate = new(2031, 10, 1) }, task with { RemindAt = date })
            .Fields.SequenceEqual([ChangeField.Schedule]), "Keep due date and reminder together");
        check(ItemMerge.Compare(task, null, task).Resolve() == null &&
            ItemMerge.Compare(task, task, null).Resolve() == null &&
            ItemMerge.Compare(task, null, null).Resolve() == null, "Converge verified unmodified deletions");
        var deleted = ItemMerge.Compare(original, mine, null);
        check(deleted.HasConflict && deleted.Fields.SequenceEqual([ChangeField.Deletion]), "No silent resurrection");
        check(ItemMerge.Compare(original, null, latest).HasConflict, "Outdated deletion cannot hide latest edit");
        try { ItemMerge.Compare(task, task, task with { SourceId = "other" }); throw new Exception("Wrong source"); }
        catch (ChangeRejected ex) { check(ex.Code == "TARGET_REQUIRED", "Never merge across sources"); }
        try { ItemMerge.Compare(task, task, original with { SourceId = "list" }); throw new Exception("Wrong kind"); }
        catch (ChangeRejected ex) { check(ex.Code == "TARGET_REQUIRED", "Never merge across kinds"); }
    }
}
