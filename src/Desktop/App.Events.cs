using System.Windows.Threading;
using WindowsCalendar.Storage;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private EventSheet? eventSheet;

    private void RefreshCalendarReview()
    {
        if (connections?.Cloud is not { } cloud || accounts == null) return;
        accounts.TrackCalendarChanges(cloud, syncWarnings);
        if (eventSheet?.WaitingForCalendar != true && accountEditor?.WaitingForCalendar != true ||
            CurrentEditor(SourceKind.ICloud) is not { } session) return;
        eventSheet?.RefreshVerification(session, state.CalendarDisplay.Events(book, DateTime.Today));
        accountEditor?.RefreshVerification(session);
    }

    private bool IsEventSheet(EditorRequest request) => !request.Recover && !request.Direct &&
        (request.NewEvent || request.Id != null && book.Events.Any(item => item.Id == request.Id));

    private void ShowSheet(EditorSession? session, EditorRequest request)
    {
        if (eventSheet != null) { eventSheet.Activate(); return; }
        var events = state.CalendarDisplay.Events(book, request.Occurrence ?? request.Day ?? DateTime.Today);
        var appointment = DemoSeries.Resolve(events, request);
        if (!request.NewEvent && appointment == null) return;
        bool pendingRead = session == null && !book.Demo && accounts?.PendingCalendarChanges().Any(o =>
            o.Change.ItemId.ToString("N") == appointment?.Id &&
            (o.State != DispatchState.Conflict || o.Change.ExpectedRevision == 0)) == true;
        var sheet = new EventSheet(session, request, appointment, events, Widgets.Palette.ResolveDark(state.Theme), pendingRead)
        {
            Interaction = interaction.Token,
            BrowseFile = connections?.Cloud is { } cloud ? cloud.ReadFileAsync : null,
            Backup = () => { if (book.Demo) store!.CreateRecoveryPoint(); else accounts?.Backup(); },
            WaitForUndo = WaitForUndo,
            Unsubscribe = id =>
            {
                if (subscriptions is not { CanModify: true } manager || !AccountActive() ||
                    !manager.Rows.Any(row => row.Id == id)) throw new ChangeRejected("FORBIDDEN");
                if (!manager.Remove(id)) throw new ChangeRejected("STORAGE");
            }
        };
        sheet.ReminderAvailable = book.Demo || accounts?.ReminderUI?.CanAcceptSeed == true || accounts?.CanOpenTasks == true;
        sheet.ReminderNotesAvailable = book.Demo || accounts?.ReminderUI?.CanAcceptSeed == true;
        if (!sheet.ReminderAvailable) sheet.Reminder.ToolTip = "请先连接提醒事项或 Outlook 待办。";
        if (request.Anchor is { } anchor && calendarWindow is { IsVisible: true } calendar)
        {
            sheet.Owner = calendar;
            sheet.ShowInTaskbar = false;
            sheet.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            sheet.Loaded += (_, _) =>
            {
                if (PanelState.Bounds(sheet) is not { } bounds) return;
                var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(
                    (int)(anchor.Left + anchor.Width / 2), (int)(anchor.Top + anchor.Height / 2))).WorkingArea;
                var area = new Rect(screen.X, screen.Y, screen.Width, screen.Height);
                DesktopLayer.Place(sheet, DetailPosition(bounds.Size, area, anchor,
                    System.Windows.Media.VisualTreeHelper.GetDpi(sheet).DpiScaleX));
            };
        }
        eventSheet = sheet;
        try { sheet.ShowDialog(); }
        finally { eventSheet = null; }

        // Let the provider release its current editor before handing off to another one.
        Dispatcher.BeginInvoke(() =>
        {
            if (exiting || state.Privacy || !book.Demo && state.Paused) return;
            if (sheet.ReviewId is { } id)
                OpenFromPanel(new(Id: id, Recover: true));
            else if (sheet.NextAppointment is { } next && book.Events.Any(item => item.Id == next &&
                state.CalendarDisplay.Visible(item.SourceId)))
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

    internal static Rect DetailPosition(Size size, Rect area, Rect anchor, double scale)
    {
        double gap = Math.Round(12 * scale);
        double width = Math.Min(size.Width, area.Width), height = Math.Min(size.Height, area.Height);
        double right = area.Right - anchor.Right, left = anchor.Left - area.Left;
        double x = right >= width + gap || right >= left ? anchor.Right + gap : anchor.Left - gap - width;
        double y = anchor.Top + (anchor.Height - height) / 2;
        return new Rect(Math.Clamp(x, area.Left, area.Right - width), Math.Clamp(y, area.Top, area.Bottom - height),
            width, height);
    }
}
