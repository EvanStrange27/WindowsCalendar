using System.Windows.Threading;
using WindowsCalendar.Storage;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private EventSheet? eventSheet;

    private bool IsEventSheet(EditorRequest request) => !request.Direct &&
        (request.NewEvent || request.Id != null && book.Events.Any(item => item.Id == request.Id));

    private void ShowSheet(EditorSession? session, EditorRequest request)
    {
        if (eventSheet != null) { eventSheet.Activate(); return; }
        var events = book.DisplayEvents(request.Occurrence ?? request.Day ?? DateTime.Today);
        var appointment = DemoSeries.Resolve(events, request);
        if (!request.NewEvent && appointment == null) return;
        var sheet = new EventSheet(session, request, appointment, events)
        {
            Interaction = interaction.Token,
            Backup = () => { if (book.Demo) store!.CreateRecoveryPoint(); else accounts?.Backup(); },
            WaitForUndo = WaitForUndo,
            Unsubscribe = id =>
            {
                if (subscriptions is not { CanModify: true } manager || !AccountActive() ||
                    !manager.Rows.Any(row => row.Id == id)) throw new ChangeRejected("FORBIDDEN");
                manager.Remove(id);
            }
        };
        sheet.ReminderAvailable = book.Demo || accounts?.ReminderUI?.CanAcceptSeed == true || accounts?.CanOpenTasks == true;
        sheet.ReminderNotesAvailable = book.Demo || accounts?.ReminderUI?.CanAcceptSeed == true;
        if (!sheet.ReminderAvailable) sheet.Reminder.ToolTip = "请先连接提醒事项或 Outlook 待办。";
        eventSheet = sheet;
        try { sheet.ShowDialog(); }
        finally { eventSheet = null; }

        // Let the provider release its current editor before handing off to another one.
        Dispatcher.BeginInvoke(() =>
        {
            if (exiting || state.Privacy || !book.Demo && state.Paused) return;
            if (sheet.NextAppointment is { } next && book.Events.Any(item => item.Id == next))
                FromDesktop(new(Id: next, Occurrence: sheet.NextOccurrence));
            else if (sheet.RequestedReminder is { } seed)
            {
                void OtherTask() => FromDesktop(new(Day: seed.Day, NewTask: true, Clock: seed.Time,
                    SeedTitle: seed.Title, SeedNotes: seed.Notes));
                if (accounts?.ReminderUI is { CanAcceptSeed: true } ui)
                    ui.Create(null, null, TaskFilter.All, accounts.CanOpenTasks && seed.Notes.Length == 0 ? OtherTask : null, seed);
                else if (book.Demo || accounts?.CanOpenTasks == true) OtherTask();
            }
        }, DispatcherPriority.Background);
    }
}
