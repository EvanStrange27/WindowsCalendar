using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal sealed partial class App
{
    private readonly SemaphoreSlim desktopChanges = new(1, 1);
    private readonly DesktopDelivery? desktopDelivery;
    private CancellationTokenSource interaction = new();

    private void BindTaskEditing(TaskCard card)
    {
        card.ReadOutlookNote = async task =>
        {
            if (!AccountActive() || accounts == null || connections?.Outlook is not { } outlook || accountEditor != null)
                return null;
            string? note = null;
            try
            {
                await outlook.UseVerified(async (reader, lists, ct) =>
                {
                    var session = accounts.OutlookEditor(reader, lists, AccountActive, RefreshAccount);
                    var edit = session.Edit(task.Id);
                    if (edit.ExpectedRevision == task.Revision && edit.Data.SourceId == task.SourceId && session.LoadTaskNotes != null)
                        note = await session.LoadTaskNotes(edit.ItemId, ct);
                });
            }
            catch (Exception) { return null; }
            return AccountActive() ? note : null;
        };
        card.SaveDemoNote = (task, text) =>
        {
            if (workspace == null || state.Privacy || agenda?.FlushChanges() == false) return Task.FromResult(false);
            try
            {
                var session = new EditorSession(workspace);
                var edit = session.Edit(task.Id);
                if (edit.ExpectedRevision != task.Revision || session.Queue.Drafts.Any(d => d.ItemId == edit.ItemId))
                    throw new ChangeRejected("CONFLICT");
                session.Apply(edit with { Data = edit.Data with { Title = task.Title, Notes = text } }, DateTimeOffset.UtcNow);
                store!.CreateRecoveryPoint();
                return Task.FromResult(true);
            }
            catch (Exception e) when (IsStorageError(e) || e is ChangeRejected)
            {
                MessageBox.Show("无法保存提醒事项，请检查原项目和草稿。", "待办");
                return Task.FromResult(false);
            }
        };
    }

    private EditorSession? CurrentEditor(SourceKind kind)
    {
        if (!AccountActive() || accounts == null) return null;
        try
        {
            EditorSession? session = null;
            if (kind == SourceKind.Outlook && accounts.CanOpenTasks && connections?.Outlook?.Applied is { } outlook)
                session = accounts.OutlookEditor(outlook.Reader, outlook.Lists, AccountActive, RefreshAccount);
            if (kind == SourceKind.ICloud && accounts.CanOpenCalendars && connections?.Cloud?.Applied is { } calendar)
                session = accounts.CalendarEditor(calendar.Client, calendar.Books, AccountActive, RefreshAccount);
            if (session != null) session.Desktop = desktopDelivery;
            return session;
        }
        catch (ChangeRejected) { return null; }
    }

    private void ResumeDesktop(SourceKind kind)
    {
        if (!AccountActive()) return;
        try
        {
            if (CurrentEditor(kind) is { } session) desktopDelivery?.Resume(session);
        }
        catch (Exception ex) when (ex is ChangeRejected || IsStorageError(ex)) { }
    }

    private Task UseDesktop(SourceKind kind, Func<EditorSession, CancellationToken, Task> action)
    {
        if (!AccountActive() || accounts == null) throw new OperationCanceledException();
        if (kind == SourceKind.Outlook && connections?.Outlook is { } tasks && tasks.Applied != null)
            return tasks.UseVerified((reader, lists, lifetime) =>
                action(accounts.OutlookEditor(reader, lists, AccountActive, RefreshAccount), lifetime));
        if (kind == SourceKind.ICloud && connections?.Cloud is { } calendar && calendar.Applied != null)
            return calendar.UseVerified((client, books, lifetime) =>
                action(accounts.CalendarEditor(client, books, AccountActive, RefreshAccount), lifetime), desktopDelivery: true);
        throw new ChangeRejected("TARGET_REQUIRED");
    }

    private async void FromDesktop(EditorRequest request)
    {
        if (!request.Direct)
        {
            if (book.Demo) OpenAgenda(request);
            else OpenFromPanel(request);
            return;
        }
        if (state.Privacy || exiting || !book.Demo && state.Paused) return;
        var token = interaction.Token;
        try
        {
            if (book.Demo && (workspace == null || agenda?.FlushChanges() == false)) return;
            var kind = book.Tasks.Any(t => !t.IsReminder && t.Id == request.Id) ? SourceKind.Outlook : SourceKind.ICloud;
            var session = workspace != null ? new EditorSession(workspace) :
                CurrentEditor(kind) ?? throw new ChangeRejected("TARGET_REQUIRED");
            var edit = session.QuickTarget(request);
            if (request.PickDate || request.Command == ItemCommand.Move && request.Destination == null)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                if (await PickQuick(panel, session, edit, request, token) is not { } picked) return;
                request = picked;
            }
            token.ThrowIfCancellationRequested();
            if (await session.PrepareQuickAsync(request, token) is not { } change) return;
            var op = session.Stage(change, DateTimeOffset.UtcNow);
            if (!session.Local) { _ = session.Schedule(op); return; }
            store!.CreateRecoveryPoint();
            agenda?.RefreshList();
            if (change.Delete && !await WaitForUndo("", token) && !token.IsCancellationRequested)
            {
                session.Undo(change.RequestId, DateTimeOffset.UtcNow);
                agenda?.RefreshList();
            }
        }
        catch (OperationCanceledException) { }
        catch (ChangeRejected)
        {
            if (!token.IsCancellationRequested) RefreshAccount();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            if (!token.IsCancellationRequested) MessageBox.Show("无法保存本机修改。请检查目录和剩余空间。", "WindowsCalendar");
        }
    }

    internal static async Task<EditorRequest?> PickQuick(FrameworkElement anchor, EditorSession session,
        ItemChange edit, EditorRequest request, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<EditorRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var menu = new AppMenu { Placement = PlacementMode.MousePoint, PlacementTarget = anchor,
            MinWidth = 176, FontSize = 14, FontFamily = WidgetFonts.Text };
        if (request.PickDate)
        {
            var picker = new Calendar { SelectedDate = edit.Data.DueDate?.ToDateTime(TimeOnly.MinValue),
                DisplayDate = edit.Data.DueDate?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today };
            picker.SelectedDatesChanged += (_, _) =>
            {
                if (picker.SelectedDate is { } date)
                    answer.TrySetResult(request with { PickDate = false, Due = DateOnly.FromDateTime(date) });
            };
            menu.Items.Add(new MenuItem { Header = picker, StaysOpenOnClick = true });
        }
        else
        {
            menu.Items.Add(new MenuItem { Header = edit.Data.When == null ? "移至清单" : "移至日历", IsEnabled = false });
            foreach (var destination in session.Destinations(edit).Where(id => id != edit.Data.SourceId))
            {
                var item = new MenuItem { Header = session.Name(destination), MinHeight = 30 };
                item.Click += (_, _) => answer.TrySetResult(request with { Destination = destination });
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 1) throw new ChangeRejected("TARGET_REQUIRED");
        }
        // WPF can close the menu before dispatching the selected item's Click.
        menu.Closed += (_, _) => anchor.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
            new Action(() => answer.TrySetResult(null)));
        using var cancel = ct.Register(() => answer.TrySetCanceled(ct));
        menu.IsOpen = true;
        try { return await answer.Task; }
        finally { menu.IsOpen = false; }
    }

    private readonly DeleteUndo deletions = new();
    private Task<bool> WaitForUndo(string _, CancellationToken token) => deletions.WaitAsync(token);
}
