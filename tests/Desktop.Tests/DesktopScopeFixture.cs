using System.IO;
using System.Windows;
using System.Windows.Controls;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.Storage;
using WindowsCalendar.ICloud;

// Real access store, preview/receipt pipeline and desktop preferences. Shell actions
// are simulated and deliberately cannot touch real shortcuts, windows or accounts.
internal sealed class DesktopScopeFixture : IDisposable
{
    private readonly WorkspaceStore store;
    private readonly SubscriptionChecks.Feeds feedServer = new() { Rich = true };
    private readonly SubscriptionManager subscriptions;
    private readonly AccountPermissions permissions;
    private readonly AutomationRequests requests;
    private readonly PanelState state;
    private readonly SavedConnections saved;
    private readonly AccessSource work = new(Guid.NewGuid().ToString("N"), "Fixture", SourceKind.ICloud, true, DateTimeOffset.Now);
    private readonly AccessSource tasks = new(Guid.NewGuid().ToString("N"), "Inbox", SourceKind.Outlook, true, DateTimeOffset.Now, CanWrite: true, SupportsDelete: true);
    private readonly AccessSource hidden = new(Guid.NewGuid().ToString("N"), "Other", SourceKind.Outlook, true, DateTimeOffset.Now);
    private readonly AccessSource notes = new("00000000000000000000000000000047", "Notebook", SourceKind.Notes, false, DateTimeOffset.Now);
    private readonly string[] manual = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
    private DesktopView view = new(true, true, true, false, new Point(8, 8), [], [], null);
    private readonly string path;
    private string? copy = "sample";
    private bool opened;
    internal ReadService Service { get; }

    internal DesktopScopeFixture(string folder)
    {
        path = Path.Combine(folder, "panel.json");
        saved = new SavedConnections(folder);
        var scope = new AccountScope(() => [work, tasks, hidden, notes]);
        permissions = new AccountPermissions(scope, saved);
        store = new WorkspaceStore(Path.Combine(folder, "desktop.db"));
        requests = new AutomationRequests(new ChangeQueue(store), scope, (_, _, _, _) => throw new InvalidOperationException());
        state = new PanelState { CalendarDisplay = new CalendarVisibility(saved) };
        var book = new CalendarBook(false, DateOnly.FromDateTime(DateTime.Today));
        var date = DateOnly.FromDateTime(DateTime.Today);
        book.DisplayOutlookSnapshot("Test", [
            new(manual[0], "Zulu", date, SourceId: tasks.Id),
            new(manual[1], "Other", date, SourceId: hidden.Id),
            new(manual[2], "Echo", date.AddDays(1), SourceId: tasks.Id)
        ], lists: new() { [tasks.Id] = tasks.Name, [hidden.Id] = hidden.Name });
        saved.SaveOrder(manual);
        subscriptions = new SubscriptionManager(saved, book, (name, url) => new IcsSubscription(name, url, feedServer));
        subscriptions.SetActiveAsync(true).GetAwaiter().GetResult();
        bool watch = true, useByDefault = false;
        var host = new DesktopAutomation(state, () => view,
            requested => view = view with { Windows = [requested.Target] },
            (visible, position, startup) =>
            {
                view = view with { Visible = visible ?? view.Visible, Position = position ?? view.Position,
                    Startup = startup ?? view.Startup };
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(state));
            }, (action, ct) =>
            {
                if (action == "shortcuts") view = view with { Shortcuts = ["calendar", "reminders", "notes"] };
                else if (action != "syncAll") throw new InvalidOperationException("Ineligible fixture action");
                return Task.CompletedTask;
            })
        {
            Feeds = subscriptions, OrderStore = saved, TaskSnapshot = () => book.Tasks,
            Recovery = source => source.Id == tasks.Id && copy != null ? [
                new LocalCopy("d_demo", "Sample", "draft", copy, live => opened = live(),
                    () =>
                    {
                        copy = null;
                    })
            ] : [],
            Preferences = source => new(state.CalendarDisplay.Visible(source.Id), watch, useByDefault, true,
                useByDefault ? source.Id : null, (visible, refresh, standard) =>
                {
                    if (visible.HasValue) state.CalendarDisplay.Show([source.Id], visible.Value);
                    watch = refresh ?? watch;
                    useByDefault = standard ?? useByDefault;
                })
        };
        Service = new ReadService(book, requests, scope) { App = host };

        var options = new AccessWindow(permissions);
        if (options.DesktopAccess.IsChecked == true || options.LocalAutomatic.IsChecked == true) throw new Exception("Opt-in");
        options.DesktopAccess.IsChecked = true;
        options.Apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        options.Close();
        if (scope.Granted.Count != 0 || !scope.App.Desktop || scope.App.Automatic) throw new Exception("Desktop-only grant");
    }

    internal void Step(string step)
    {
        switch (step)
        {
            case "desktop-confirm":
            case "desktop-reject":
                var pending = requests.Pending.Single();
                var dialog = new ConfirmWindow("fixture", pending.SourceName, pending.Change, pending);
                if (dialog.Heading.Text != "核对本机操作" || dialog.Schedule.Text.Length == 0 || dialog.Summary.Text != pending.App!.Summary)
                    throw new Exception("Incorrect desktop approval content");
                dialog.Close();
                requests.DecideAsync(pending.Change.RequestId, step == "desktop-confirm").GetAwaiter().GetResult();
                break;
            case "desktop-subscriptions":
            case "desktop-sub-read":
                bool manage = step == "desktop-subscriptions";
                permissions.Apply([], manage, manage, [], attachments: manage, calendarLinks: manage,
                    app: new(false, manage, true, manage));
                break;
            case "desktop-auto":
                permissions.Apply([work], false, false, [], app: new(true, true));
                break;
            case "desktop-drain": requests.DrainPreauthorizedAsync().GetAwaiter().GetResult(); break;
            case "desktop-restore":
                permissions.Scope.Revoke();
                var reopened = new AccountPermissions(permissions.Scope, saved);
                reopened.RestoreApp();
                if (!permissions.Scope.App.Desktop || permissions.Scope.Granted.Count != 0)
                    throw new Exception("Cached source was granted before a tracked read");
                reopened.Restore();
                var snapshot = System.Text.Json.JsonSerializer.Deserialize<PanelState>(File.ReadAllText(path))!;
                if (snapshot.Layout != state.Layout || snapshot.Theme != state.Theme || snapshot.TaskSort != state.TaskSort ||
                    new CalendarVisibility(saved).Visible(work.Id) || !new CalendarVisibility(saved).MondayFirst)
                    throw new Exception("Preferences not persisted");
                break;
            case "desktop-order":
                permissions.Apply([tasks], false, false, [], app: new(true, true));
                break;
            case "desktop-note-link":
                permissions.Apply([tasks, notes], false, false, [], app: new(true, true));
                break;
            case "desktop-recovery":
                permissions.Apply([tasks], false, false, [tasks.Id], deletable: [tasks.Id],
                    app: new(true, true, Recovery: true));
                break;
            case "desktop-updated":
                if (!opened) throw new Exception("Did not open the local copy");
                copy = "different";
                break;
            case "desktop-check-discard":
                if (copy != null) throw new Exception("Did not discard the local copy");
                break;
            case "desktop-verify":
                if (!saved.LoadOrder().SequenceEqual(manual.Reverse()))
                    throw new Exception("Manual sort changed unrelated tasks");
                break;
            case "desktop-off": permissions.Revoke(); break;
            default: throw new InvalidOperationException();
        }
    }

    public void Dispose()
    {
        subscriptions.Dispose();
        feedServer.Dispose();
        store.Dispose();
    }
}
