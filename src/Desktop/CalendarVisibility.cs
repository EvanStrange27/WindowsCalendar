namespace WindowsCalendar.Desktop;

// Shared by desktop surfaces only. A missing source could still be connecting,
// so an incomplete refresh must never reset an earlier display choice.
internal sealed class CalendarVisibility
{
    internal const string Scheduled = "display:scheduled-reminders";
    private readonly SavedConnections? preferences;
    private readonly HashSet<string> hidden = [];
    internal bool CompletedReminders { get; private set; }
    internal bool MondayFirst { get; private set; }
    internal string? Warning { get; private set; }
    internal event Action? Changed;

    internal CalendarVisibility(SavedConnections? preferences = null)
    {
        if (preferences == null) return;
        try
        {
            if (preferences.LoadCalendarDisplay() is { } saved)
            {
                hidden.UnionWith(saved.Hidden);
                CompletedReminders = saved.CompletedReminders;
                MondayFirst = saved.MondayFirst;
            }
            this.preferences = preferences;
        }
        catch (Exception e) when (App.IsStorageError(e))
        {
            Warning = "无法读取日历显示偏好，已保留原文件。本次选择仅在运行期间生效。";
        }
    }

    internal bool Visible(string id) => !hidden.Contains(id);

    internal void Show(IEnumerable<string> ids, bool show)
    {
        if (show) hidden.ExceptWith(ids);
        else hidden.UnionWith(ids);
        Publish();
    }

    internal void ShowOnly(IEnumerable<string> ids, string id)
    {
        hidden.UnionWith(ids);
        hidden.Remove(id);
        Publish();
    }

    internal void ShowAll()
    {
        hidden.Clear();
        Publish();
    }

    internal void Apply(bool? monday, bool? scheduled, bool? completed)
    {
        MondayFirst = monday ?? MondayFirst;
        CompletedReminders = completed ?? CompletedReminders;
        if (scheduled == true) hidden.Remove(Scheduled);
        if (scheduled == false) hidden.Add(Scheduled);
        Publish();
    }

    internal void ShowCompleted(bool show)
    {
        CompletedReminders = show;
        Publish();
    }

    internal void BeginWeekOnMonday(bool monday)
    {
        MondayFirst = monday;
        Publish();
    }

    private void Publish()
    {
        if (preferences != null)
        {
            try
            {
                preferences.SaveCalendarDisplay(new(hidden.ToArray(), CompletedReminders, MondayFirst));
                Warning = null;
            }
            catch (Exception e) when (App.IsStorageError(e))
            {
                Warning = "日历显示偏好未保存。请检查本机存储后重试。";
            }
        }
        Changed?.Invoke();
    }

    internal Appointment[] Events(CalendarBook book, DateTime focus) =>
        book.DisplayEvents(focus).Where(e => Visible(e.SourceId)).ToArray();

    // This projection never enters CalendarBook.Events, CalDAV, the editor or
    // automation. Undated reminders remain in their own lists.
    internal IEnumerable<Appointment> Reminders(CalendarBook book)
    {
        if (!Visible(Scheduled)) yield break;
        foreach (var task in book.Tasks)
        {
            if (!task.IsReminder || task.Completed && !CompletedReminders ||
                task.SourceId == null || !book.ReminderLists.ContainsKey(task.SourceId)) continue;
            var at = task.UnresolvedReminder ? null : task.RemindAt;
            var day = at?.LocalDateTime.Date ?? task.DueDate?.ToDateTime(TimeOnly.MinValue);
            if (day == null || day.Value.Year is < 2 or > 9998) continue;
            var start = at ?? new DateTimeOffset(day.Value, TimeSpan.Zero);
            yield return new Appointment(task.Id, task.Title, start, at ?? start.AddDays(1),
                Scheduled, task.List, at == null, "#367DFB", task.Revision);
        }
    }
}
