using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Storage;

internal static partial class ReminderChecks
{
    private static void DesktopDeliveryChecks(Action<bool, string> check, string root, Action<Task> wait)
    {
        using var db = new WorkspaceStore(Path.Combine(root, "desktop-delivery.db"));
        var queue = new ChangeQueue(db);
        var source = queue.Bind(SourceKind.ICloud, "first", "工作");
        var target = queue.Bind(SourceKind.ICloud, "second", "居家");
        var now = DateTimeOffset.UtcNow;
        queue.Refresh(source, source.Identity, [], now);
        queue.Refresh(target, target.Identity, [], now);
        var slow = new TaskCompletionSource<DeliveryReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var undo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new List<DeliveryAttempt>();
        var alerts = new List<string>();
        var warnings = new SyncWarnings { Show = alerts.Add };
        int reads = 0, repaints = 0;
        Func<DeliveryAttempt, Task<DeliveryReceipt>> send = _ => slow.Task;
        var session = new EditorSession(queue, [source, target], source.Id, () => true, () => repaints++,
            (attempt, _) => { history.Add(attempt); return send(attempt); },
            _ => { reads++; return Task.CompletedTask; })
        {
            MoveTargets = new Dictionary<string, string[]> { [source.Id] = [target.Id] },
            WritableCalendars = [source.Id, target.Id], Deletable = [source.Id, target.Id]
        };
        using var gate = new SemaphoreSlim(1, 1);
        var delivery = new DesktopDelivery((_, run) => run(session, default), gate, () => default,
            (_, _) => undo.Task, warnings, () => { })
        {
            Now = () => now,
            Delay = (delay, _) => { now += delay; return Task.CompletedTask; }
        };
        session.Desktop = delivery;
        var sheet = new EventSheet(session, new(Day: new DateTime(2031, 4, 1), NewEvent: true), null, []);
        bool closed = false;
        sheet.Closed += (_, _) => closed = true;
        sheet.Subject.Text = "春游";
        var submitted = sheet.CommitAsync(false);
        var queued = queue.Outstanding.Single();
        check(closed && !submitted.IsCompleted && history.Count == 0 && repaints == 1 && queued.Desktop &&
            queue.DesktopItems().Single().Value.Data.Title == "春游" && queue.BeginNext(source.Id, now.AddDays(1)) == null,
            "The event sheet closes and paints the durable change before any transport or generic worker");
        var single = session.Schedule(queued);
        delivery.Resume(session);
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        check(!single.IsCompleted && single == session.Schedule(queued) && history.Count == 1 && delivery.Writing &&
            queue.Find(queued.Change.RequestId)?.State == DispatchState.Sending,
            "A slow write retains the sent marker and cannot start a second time");
        var original = new RemoteItem("/spring", "v1", queued.Change.Data, true, UniqueId: "spring");
        slow.SetResult(new(Delivery.Verified, original));
        wait(submitted);
        check(single.Result.State == DispatchState.Confirmed && queue.Items.Single().Value.Link?.Base == original &&
            !delivery.Writing && history.Count == 1, "The application receives the reply after the sheet has closed");

        ItemChange Edit() => session.Edit(queued.Change.ItemId.ToString("N")) with { StrictVersion = true };
        var move = session.Stage(Edit() with { MoveTo = target.Id }, now);
        check(queue.DesktopItems().Single().Value.Data.SourceId == target.Id &&
            queue.Items.Single().Value.Data.SourceId == source.Id,
            "The pending move switches the visible calendar without replacing the conditional source");
        var moved = original with { Id = "/new", Version = "v2", Data = original.Data with { SourceId = target.Id } };
        send = _ => Task.FromResult(new DeliveryReceipt(Delivery.Verified, moved));
        var sent = session.Schedule(move);
        wait(sent);
        check(sent.Result.State == DispatchState.Confirmed && history[^1].Destination == target &&
            history[^1].Remote == original && queue.Items.Single().Value.Link?.Base == moved,
            "Move acknowledgement binds the new physical identity once");

        var deletion = session.Stage(Edit() with { Delete = true }, now);
        var cancel = session.Schedule(deletion);
        check(!queue.DesktopItems().Any() && !queue.Items.Single().Value.Deleted &&
            !cancel.IsCompleted && history.Count == 2, "An optimistic deletion is reversible before dispatch");
        undo.SetResult(false);
        wait(cancel);
        check(cancel.Result.State == DispatchState.Cancelled && history.Count == 2 &&
            queue.DesktopItems().Single().Value.Link?.Base == moved, "Tray undo restores the original without I/O");

        int attempts = 0;
        send = _ => Task.FromResult(new DeliveryReceipt(++attempts < 3 ? Delivery.NotSent : Delivery.Verified));
        undo = new();
        undo.SetResult(true);
        var remove = session.Schedule(session.Stage(Edit() with { Delete = true }, now));
        wait(remove);
        warnings.Flush();
        check(remove.Result is { State: DispatchState.Confirmed, Attempts: 3 } && alerts.Count == 0 &&
            history.TakeLast(3).All(a => a.Remote == moved && a.Target == target) &&
            queue.Items.Single().Value.Deleted, "Two provably unsent attempts are retried quietly against the same version");

        var uncertain = session.Stage(new(Guid.NewGuid(), Guid.NewGuid(), 0, original.Data), now);
        send = _ => Task.FromResult(new DeliveryReceipt(Delivery.Uncertain));
        var unknown = session.Schedule(uncertain);
        wait(unknown);
        warnings.Flush();
        check(unknown.Result is { State: DispatchState.NeedsReview, Attempts: 1 } && reads == 0 &&
            history.Count == 6 && alerts.Count == 0, "A lost calendar reply leaves one receipt for the shared reader, no repeat write or alert");

        var old = queue.Submit(new(Guid.NewGuid(), Guid.NewGuid(), 0, original.Data), now);
        var safe = session.Stage(new(Guid.NewGuid(), Guid.NewGuid(), 0, original.Data), now);
        var restored = new ChangeQueue(db);
        restored.Refresh(source, source.Identity, [], now);
        int resumed = 0;
        var after = new EditorSession(restored, [source], source.Id, () => true, () => { }, (attempt, _) =>
        {
            resumed++;
            return Task.FromResult(new DeliveryReceipt(Delivery.Verified, original with { Id = "/after" }));
        }, _ => Task.CompletedTask) { WritableCalendars = [source.Id] };
        var resume = new DesktopDelivery((_, run) => run(after, default), gate, () => default,
            (_, _) => Task.FromResult(true), warnings, () => { }) { Now = () => now };
        resume.Resume(after);
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        check(resumed == 1 && restored.Find(safe.Change.RequestId)?.State == DispatchState.Confirmed &&
            restored.Find(old.Change.RequestId)?.State == DispatchState.Queued &&
            restored.Find(uncertain.Change.RequestId)?.State == DispatchState.NeedsReview,
            "Restart only resumes the explicitly staged, unsent desktop request");
    }
}
