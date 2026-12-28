using System.Runtime.InteropServices;
using WindowsCalendar.Core;
using WindowsCalendar.OutlookTasks;

if (args is ["--probe"] or ["--probe", "--activate"] or ["--probe", "--activate", "--read-default"])
{
    // No identifiers, names, titles or COM errors in output. Never invoked by the default tests.
    using var probe = new OutlookTaskReader(args.Length >= 2);
    var summary = await probe.DiscoverAsync();
    Console.WriteLine($"State={summary.State} Folders={summary.Folders.Count} Offline={summary.IsOffline} Partial={summary.IsPartial}");
    Console.WriteLine($"Default candidates={summary.Folders.Count(x => x.IsDefault && x.Name == "任务")}");
    if (args.Length == 3)
    {
        if (summary.IsPartial || summary.Folders.Where(x => x.IsDefault).ToArray() is not [{ Name: "任务" } target])
            return 1;
        var read = await probe.ReadAsync(target);
        Console.WriteLine($"Selected={read.State} Offline={read.IsOffline} Partial={read.IsPartial}");
        return !read.IsPartial && read.State is OutlookState.TasksFound or OutlookState.Empty ? 0 : 1;
    }
    return summary.State == OutlookState.FoldersFound && !summary.IsPartial ? 0 : 1;
}
if (args.Length != 0) return 2;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    passed++;
}

// Deliberately omit properties that should never be accessed, including any text of non-task items.
static object Application(params object[] accounts) => new { Session = new { Accounts = new Rows(accounts) } };
static object Account(Store store, string name = "个人", int mode = 700) =>
    new { AccountType = 0, ExchangeConnectionMode = mode, DisplayName = name, DeliveryStore = store };
static object Ordinary(string id, bool complete, DateTime due) =>
    new { Class = 48, MessageClass = "IPM.Task", Ownership = 0, IsRecurring = false, EntryID = id,
        Subject = "归还样书", Complete = complete, DueDate = due, ReminderSet = false,
        DateCompleted = new DateTime(2031, 7, 11),
        Status = complete ? 2 : 0, PercentComplete = complete ? 100 : 0,
        LastModificationTime = new DateTime(2030, 1, 1), Recipients = new Rows(), PropertyAccessor = new MissingKey() };

var selected = new Folder("选定", "任务清单")
{
    Content = new Rows(
        new { Class = 43 },
        new { Class = 48, MessageClass = "IPM.Task.Custom" },
        new { Class = 48, MessageClass = "IPM.Task", Ownership = 1 },
        new { Class = 48, MessageClass = "IPM.Task", Ownership = 2 },
        new { Class = 48, MessageClass = "IPM.Task", Ownership = 0, IsRecurring = true },
        Ordinary("a", false, new DateTime(4501, 1, 1)),
        Ordinary("b", true, new DateTime(2031, 12, 31, 13, 0, 0)))
};
var other = new Folder("其他", "任务清单");
var primary = new Folder("默认", "任务", selected);
var search = new Folder("搜索", "搜索") { FolderType = 2 };
var foreign = new Folder("其他存储", "其他存储") { StoreID = "另一个存储" };
var store = new Store(primary, other, search, foreign, new { DefaultItemType = 0 });
var runningApp = Application(Account(store));
static object MissingRot() => throw new COMException("fixture", unchecked((int)0x800401E3));
int activations = 0;
object Attach() { activations++; return runningApp; }
Check(OutlookTaskReader.ConnectSession(() => runningApp, () => throw new Exception(), Attach) == runningApp &&
    activations == 0, "Use active Outlook without COM activation");
Check(OutlookTaskReader.ConnectSession(MissingRot, () => true, Attach) == runningApp && activations == 1,
    "Running classic Outlook missing from the ROT is attached automatically");
foreach (var (running, allowed, state) in new[]
{
    (false, true, OutlookState.NotRunning), (true, false, OutlookState.NotRegistered)
})
{
    using var disconnected = new OutlookTaskReader(() =>
        OutlookTaskReader.ConnectSession(MissingRot, () => running, Attach, allowed));
    Check((await disconnected.DiscoverAsync()).State == state && activations == 1,
        "Never activate if Outlook is absent or the diagnostic probe is ROT-only");
}
using (var unavailable = new OutlookTaskReader(() => OutlookTaskReader.ConnectSession(
    () => throw new COMException("fixture", unchecked((int)0x80070005)), () => true, Attach)))
    Check((await unavailable.DiscoverAsync()).State == OutlookState.Unavailable && activations == 1,
        "Access denied cannot trigger a fallback");
object current = Application();
var threads = new HashSet<int>();
bool sta = true;
using var reader = new OutlookTaskReader(() =>
{
    sta &= Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
    threads.Add(Environment.CurrentManagedThreadId);
    return current;
});
Check((await reader.DiscoverAsync()).State == OutlookState.NotConfigured, "no profile");
current = Application(new { AccountType = 1 }, Account(new Store(primary) { ExchangeStoreType = 1 }));
Check((await reader.DiscoverAsync()).State == OutlookState.NoFolders, "non-Exchange and delegate stores");
current = Application(Account(store, mode: 400));
var found = await reader.DiscoverAsync();
Check(found.State == OutlookState.FoldersFound && found.IsOffline && !found.IsPartial, "offline folders");
Check(found.Folders.Count == 3 && found.Folders.Single(x => x.IsDefault).Key.EntryId == "默认", "filter and default");
Check(new[] { selected, primary, other, search, foreign }.All(x => x.ReadCount == 0), "discovery never asks for Items");
var choice = found.Folders.Single(x => x.Key.EntryId == "选定");
Check(choice.DisplayName == "个人 · 任务 / 任务清单", "nested path visible");
Check(choice.Name == "任务清单" && found.Folders.Single(x => x.IsDefault).Name == "任务", "short name excludes account and path");
var data = await reader.ReadAsync(choice);
Check(data.State == OutlookState.TasksFound && data.Tasks.Count == 2 && data.IsOffline, "ordinary tasks only");
Check(data.Folders.Count == 0, "read does not return incomplete folder lists");
Check(data.Tasks[0].DueDate == null && !data.Tasks[0].Completed, "undated");
Check(data.Tasks[1].DueDate == new DateOnly(2031, 12, 31) && data.Tasks[1].Completed, "dated and completed");
Check(data.Tasks[1].CompletedDate == new DateOnly(2031, 7, 11) && data.Tasks[0].CompletedDate == null,
    "Read only a completed task's completion date, independent of due and modification dates");
Check(selected.ReadCount == 1 && primary.ReadCount == 0 && other.ReadCount == 0, "selected list only");
var binding = new SourceBinding(Guid.NewGuid().ToString("N"), SourceKind.Outlook, choice.Identity, choice.Name);
try { data.ForSync(binding); throw new Exception("Offline snapshot accepted"); }
catch (ChangeRejected) { passed++; }
current = Application(Account(new Store(other)));
Check((await reader.ReadAsync(choice)).State == OutlookState.FolderChanged && other.ReadCount == 0, "same name substitution");
current = Application(Account(store, name: "不同账户"), Account(new Store(selected) { StoreID = "不同存储" }));
Check((await reader.ReadAsync(choice)).State == OutlookState.FolderChanged && selected.ReadCount == 1, "rebind rejected");
current = Application(Account(store));
Check(choice.Identity != found.Folders.Single(x => x.IsDefault).Identity, "Own physical source identity");
var verified = await reader.ReadForSyncAsync(choice);
var records = verified.ForSync(binding);
Check(records.Count == 2 && records[0].Editable && records[1].Editable, "Verified dated and undated tasks allow changes");
Check(records[0].Data.SourceId == binding.Id && records[0].Id == "a" && records[0].Version.Length > 0,
    "Bind task ID plus modification stamp to the user's explicit selection");
try { verified.ForSync(binding with { Identity = "another" }); throw new Exception("Wrong source"); }
catch (ChangeRejected) { passed++; }
try { (await reader.ReadAsync(choice)).ForSync(binding); throw new Exception("Unverified snapshot"); }
catch (ChangeRejected) { passed++; }
foreach (int mode in new[] { 0, 400, 500, 600, 900 })
{
    current = Application(Account(store, mode: mode));
    try { (await reader.ReadForSyncAsync(choice)).ForSync(binding); throw new Exception("Incomplete connection"); }
    catch (ChangeRejected) { passed++; }
}
current = Application(Account(store, mode: 800));
Check((await reader.ReadForSyncAsync(choice)).ForSync(binding).Count == 2, "Classic online mode");
selected.Content = new Rows();
var empty = await reader.ReadAsync(choice);
Check(empty.State == OutlookState.Empty && !empty.IsPartial && !empty.IsOffline, "empty");
selected.Content = new Rows(Enumerable.Range(0, 501).Select(i => Ordinary(i.ToString(), false, DateTime.Today)).ToArray());
var limited = await reader.ReadAsync(choice);
Check(limited.IsPartial && limited.Tasks.Count == 500, "bounded read");
selected.Content = new Rows(Ordinary("a", true, DateTime.Today), Ordinary("a", true, DateTime.Today));
var repeated = await reader.ReadAsync(choice);
Check(repeated.IsPartial && repeated.Tasks.Count == 1, "duplicate task ID marks partial");
selected.Content = new Rows(Ordinary("a", true, DateTime.Today), new Denied());
var partial = await reader.ReadAsync(choice);
Check(partial.IsPartial && partial.Tasks.Count == 1 && !partial.Message.Contains("private data"), "retain partial data on error");
selected.Content = new Rows(new Denied());
var denied = await reader.ReadAsync(choice);
Check(denied.IsPartial && denied.State == OutlookState.Unavailable, "denied is not empty");
await Task.WhenAll(reader.DiscoverAsync(), reader.DiscoverAsync());
Check(sta && threads.Count == 1 && !threads.Contains(Environment.CurrentManagedThreadId), "dedicated STA");
try
{
    await reader.DiscoverAsync(new CancellationToken(true));
    throw new Exception("ignored cancellation");
}
catch (OperationCanceledException) { passed++; }

foreach (var (hr, state) in new[]
{
    (0x80040154, OutlookState.ClassicUnavailable), (0x800401E3, OutlookState.NotRunning),
    (0x80004005, OutlookState.Unavailable), (0x8001010A, OutlookState.Busy)
})
{
    int attempts = 0;
    using var failed = new OutlookTaskReader(() =>
    {
        attempts++;
        throw new COMException("private data", unchecked((int)hr));
    });
    var snapshot = await failed.DiscoverAsync();
    Check(snapshot.State == state && !snapshot.Message.Contains("private data")
        && attempts == (state == OutlookState.Busy ? 3 : 1), state.ToString());
}
var alert = new TaskServer.TaskObject(new TaskServer()) { Subject = "Time fixture" };
var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
OutlookTask Project(bool version) => OutlookScan.Project(alert, "fixture", version, zone);
Check(Project(true).Editable && Project(false).RemindAt == null && alert.AlarmReads == 0,
    "A disabled alarm never reads a stale reminder time");
alert.ReminderSet = true;
alert.Alarm = new DateTime(2024, 7, 1, 8, 45, 12);
var required = new DateTimeOffset(2024, 7, 1, 8, 45, 12, TimeSpan.FromHours(-7));
Check(Project(false).RemindAt?.EqualsExact(required) == true && Project(false).DueDate == null,
    "An undated task can have a reminder");
alert.DueDate = new DateTime(2024, 7, 2, 17, 0, 0);
var withDue = Project(true).ForSync("fixture");
Check(withDue.Editable && withDue.Data.DueDate == new DateOnly(2024, 7, 2) &&
    withDue.Data.RemindAt?.EqualsExact(required) == true && !withDue.Data.UnresolvedReminder,
    "A deadline is independent of a clock time and is editable");
alert.DueDate = new DateTime(4501, 1, 1);
alert.Alarm = new DateTime(2024, 1, 1, 8, 45, 0);
Check(Project(true).RemindAt?.Offset == TimeSpan.FromHours(-8), "Reminder uses the offset on its own date");
alert.Alarm = new DateTime(2024, 11, 3, 8, 30, 0, DateTimeKind.Utc);
Check(Project(true).RemindAt?.Offset == TimeSpan.Zero, "UTC values retain the exact instant");
foreach (var value in new DateTime?[] { null, new(4501, 1, 1), DateTime.MinValue,
    new(2024, 3, 10, 2, 30, 0), new(2024, 11, 3, 1, 30, 0) })
{
    alert.Alarm = value;
    var uncertain = Project(true).ForSync("fixture");
    Check(!uncertain.Editable && uncertain.Data.UnresolvedReminder && uncertain.Data.RemindAt == null &&
        Project(false).UnresolvedReminder, "Unavailable, missing or ambiguous time requires verification");
}
await WriteChecks.Run(Check);
Console.WriteLine($"Passed {passed} isolated Outlook checks");
return 0;

internal sealed class Rows(params object[] values)
{
    public int Count => values.Length;
    public object this[int i] => values[i - 1];
}

internal sealed class MissingKey
{
    public byte[] GetProperty(string property) => throw new COMException("Missing change key");
}

internal sealed class Denied
{
    public int Class => throw new COMException("private data", unchecked((int)0x80070005));
}

internal sealed class Store(Folder primary, params object[] others)
{
    public string StoreID { get; init; } = "存储";
    public int ExchangeStoreType { get; init; }
    public Folder GetDefaultFolder(int kind) => kind == 13 ? primary : throw new Exception("unexpected folder");
    public object GetRootFolder() => new { Folders = new Rows([primary, .. others]) };
}

internal sealed class Folder(string id, string name, params Folder[] children)
{
    public string EntryID => id;
    public string Name => name;
    public string StoreID { get; init; } = "存储";
    public int DefaultItemType => 3;
    public Rows Folders => new(children);
    public int FolderType { get; init; } = 1;
    public Folder PropertyAccessor => this;
    public int GetProperty(string key) => key.EndsWith("0x36010003") ? FolderType : throw new Exception();
    public int ReadCount { get; private set; }
    public Rows Content { get; set; } = new();
    public Rows Items { get { ReadCount++; return Content; } }
}
