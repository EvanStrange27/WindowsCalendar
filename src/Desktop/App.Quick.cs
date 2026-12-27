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
    private bool sendingQuick;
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
        // Let the original context menu close before opening a date or destination picker.
        await Dispatcher.Yield(DispatcherPriority.Background);
        try
        {
            await desktopChanges.WaitAsync(token);
            try
            {
                if (book.Demo)
                {
                    if (workspace == null || agenda?.FlushChanges() == false) return;
                    await RunQuick(new EditorSession(workspace), request, token);
                    agenda?.RefreshList();
                }
                else if (AccountActive() && accountEditor == null && accounts != null)
                {
                    if (connections?.Outlook is { } tasks && book.Tasks.Any(t => !t.IsReminder && t.Id == request.Id))
                        await tasks.UseVerified((reader, lists, ct) => RunQuick(accounts.OutlookEditor(reader,
                            lists, AccountActive, RefreshAccount), request, token, ct));
                    else if (connections?.Cloud is { } calendar && book.Events.Any(e => e.Id == request.Id))
                        await calendar.UseVerified((client, selection, ct) => RunQuick(accounts.CalendarEditor(client,
                            selection, AccountActive, RefreshAccount), request, token, ct));
                    else throw new ChangeRejected("TARGET_REQUIRED");
                }
            }
            finally { desktopChanges.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested && !exiting)
                MessageBox.Show(e is ChangeRejected { Code: "BUSY" }
                    ? "来源正在刷新，稍后可以再试。"
                    : e is ChangeRejected ? "这条记录已变化、已有草稿或无法编辑，请打开详细信息核对。"
                    : "本次保存结果待核对，请检查详细信息，勿重复操作。", "WindowsCalendar");
        }
    }

    private async Task RunQuick(EditorSession session, EditorRequest request, CancellationToken interactionToken,
        CancellationToken lifetime = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(interactionToken, lifetime, stopping.Token);
        var ct = stop.Token;
        ct.ThrowIfCancellationRequested();
        var edit = session.QuickTarget(request);
        if (request.PickDate || request.Command == ItemCommand.Move && request.Destination == null)
        {
            if (await PickQuick(panel, session, edit, request, ct) is not { } picked) return;
            request = picked;
        }
        if (request.Command == ItemCommand.Move && request.Destination is { } to &&
            session.CrossAccount(edit.Data.SourceId, to) &&
            MessageBox.Show($"将「{edit.Data.Title}」从 {session.Name(edit.Data.SourceId)} 移到 {session.Name(to)}？\n\n" +
                "日程及备注会复制到另一个账户。核对副本后才会删除原日程。",
                "跨账户移动", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (request.Command == ItemCommand.Delete)
        {
            var label = $"{session.Name(edit.Data.SourceId)}  ·  {edit.Data.Title}";
            if (MessageBox.Show($"删除「{label}」？", "WindowsCalendar", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes || ct.IsCancellationRequested)
                return;
            if (!await WaitForUndo(label, ct)) return;
        }
        ct.ThrowIfCancellationRequested();
        sendingQuick = true;
        try
        {
            var result = await session.QuickAsync(request, ct);
            if (result == null) return;
            if (session.Local) store!.CreateRecoveryPoint();
            else accounts!.Backup();
            if (ct.IsCancellationRequested) return;
            if (result.State is DispatchState.Confirmed or DispatchState.LocalOnly) return;
            if (result.State == DispatchState.Conflict && session.Queue.Item(edit.ItemId)?.Value.Link?.Observed is { CanEditHere: true })
                session.ReopenConflict(result);
            MessageBox.Show(result.State switch
            {
                DispatchState.Conflict => "原记录已变化，未覆盖新内容。请打开详细信息核对。",
                DispatchState.Queued => "更改只保存到了本机，请在详细信息里检查同步状态。",
                DispatchState.Failed => "操作未完成，请检查原记录和写入权限。",
                _ => "写入结果待核对，请检查原应用，勿重复操作。"
            }, "WindowsCalendar");
        }
        finally { sendingQuick = false; }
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

    private static async Task<bool> WaitForUndo(string label, CancellationToken ct)
    {
        var undo = new Button { Padding = new Thickness(10, 6, 10, 6), MinWidth = 140 };
        var body = new StackPanel { Margin = new Thickness(14) };
        body.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(undo);
        var notice = new Window { Content = body, Title = "待删除", Width = 340, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = WidgetFonts.Text, FontSize = 14 };
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        undo.Click += (_, _) => timer.Cancel();
        notice.Closed += (_, _) => timer.Cancel();
        notice.Show();
        try
        {
            for (int i = 10; i > 0; i--)
            {
                undo.Content = $"撤销删除（{i} 秒）";
                await Task.Delay(1000, timer.Token);
            }
            return !timer.IsCancellationRequested;
        }
        finally { if (notice.IsVisible) notice.Close(); }
    }
}
