using System.Runtime.InteropServices;
using WindowsCalendar.OutlookTasks;

// A late-bound fixture. No mail, body, network, send or application-exit members exist.
internal sealed class TaskServer
{
    public sealed class Collection(params object[] items)
    {
        public int Count => items.Length;
        public object this[int index] => items[index - 1];
    }

    public sealed class TaskFolder(TaskServer server, string id, string name = "Tasks")
    {
        public string EntryID => id;
        public string StoreID => "store";
        public TaskServer Store => server;
        public object Parent => server.InTrash ? server.GetDefaultFolder(3) : server.GetRootFolder();
        public string Name { get; set; } = name;
        public int DefaultItemType => 3;
        public TaskFolder PropertyAccessor => this;
        public int GetProperty(string key) => key.EndsWith("0x36010003") ? 1 : throw new Exception();
        public TaskFolder Items => this;
        public Collection Folders => new();
        public int Count => server.Item == null && server.LoseDeleteRead ? throw new COMException("fixture") :
            server.Item == null ? 0 : 1;
        public TaskObject this[int i]
        {
            get
            {
                if (i != 1) throw new Exception();
                server.DuringEnumeration?.Invoke();
                return server.Item!;
            }
        }
        public TaskObject Add(int kind)
        {
            if (kind != 3) throw new Exception("Unexpected request");
            server.Added++;
            return new TaskObject(server);
        }
    }

    public sealed class TaskObject(TaskServer server)
    {
        public TaskFolder Parent { get; set; } = server.Folder;
        public int Class => 48;
        public string MessageClass => "IPM.Task";
        public int Ownership { get; set; }
        public int DelegationState { get; set; }
        public Collection Attachments { get; set; } = new();
        public DateTime StartDate { get; set; } = new(4501, 1, 1);
        public TaskObject PropertyAccessor => this;
        public byte[]? ChangeKey { get; set; } = new byte[22];
        public byte[] GetProperty(string key) => key.EndsWith("0x65E20102") && ChangeKey != null
            ? ChangeKey : throw new COMException("Missing change key");
        public bool IsRecurring { get; set; }
        public string? EntryID { get; private set; }
        public DateTime DueDate { get; set; } = new(4501, 1, 1);
        public DateTime LastModificationTime { get; set; } = new(2031, 1, 1);
        public bool ReminderSet { get; set; }
        public DateTime? Alarm { get; set; }
        public int AlarmReads { get; private set; }
        public DateTime ReminderTime
        {
            get
            {
                AlarmReads++;
                return Alarm ?? throw new COMException("Fixture time unavailable");
            }
        }
        public Collection Recipients { get; set; } = new();
        public string Subject { get; set; } = "";
        public bool Complete { get; set; }
        public bool Saved { get; set; } = true;
        public int Status => Complete ? 2 : 0;
        public int? PercentOverride { get; set; }
        public int PercentComplete => PercentOverride ?? (Complete ? 100 : 0);
        public void Save()
        {
            server.Saves++;
            EntryID = server.Folder.EntryID == "folder" ? "fixture-entry" : "fixture-entry-" + server.Folder.EntryID;
            server.Item = this;
            LastModificationTime = LastModificationTime.AddSeconds(1);
            if (ChangeKey != null) ChangeKey[^1]++;
            if (server.LoseReply) throw new COMException("fixture", unchecked((int)0x8001010A));
        }
        public void Delete()
        {
            server.Deletes++;
            if (server.Item != this) throw new COMException("Wrong object");
            if (!server.IgnoreDelete) server.Item = null;
            if (server.LoseReply) throw new COMException("fixture", unchecked((int)0x8001010A));
        }
    }

    public TaskServer(string id = "folder", string name = "Tasks") { Folder = new TaskFolder(this, id, name); }
    public TaskFolder Folder { get; }
    public TaskServer[] Siblings { get; set; } = [];
    private IEnumerable<TaskServer> Lists => Siblings.Prepend(this);
    public TaskObject? Item { get; set; }
    public OutlookTaskFolder Selection => new(new("fixture", "store", Folder.EntryID), "", Folder.Name, true);
    public int Saves, Added, Deletes, Mode = 700;
    public bool InTrash { get; set; }
    public Action? DuringEnumeration { get; set; }
    public bool LoseDeleteRead { get; set; }
    public bool IgnoreDelete { get; set; }
    public string TrashId { get; set; } = "trash";
    public bool LoseReply, LoseRead, Sta = true;
    public string Account = "fixture";
    public TaskServer Session => this;
    public object Connect()
    {
        Sta &= Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
        return this;
    }
    public Collection Accounts => new(new { DisplayName = Account, AccountType = 0, ExchangeConnectionMode = Mode,
        DeliveryStore = this });
    public string StoreID => "store";
    public int ExchangeStoreType => 0;
    public TaskFolder GetDefaultFolder(int kind) => kind switch
    {
        13 => Folder, 3 => new TaskFolder(this, TrashId), _ => throw new Exception()
    };
    public object GetRootFolder() => new { StoreID, EntryID = "root",
        Folders = new Collection(Lists.Select(list => (object)list.Folder).ToArray()) };
    public TaskFolder GetFolderFromID(string id, string store) =>
        Lists.Single(list => list.Folder.EntryID == id && store == StoreID).Folder;
    public TaskObject GetItemFromID(string id, string store) =>
        Lists.SingleOrDefault(list => id == list.Item?.EntryID && store == StoreID && !list.LoseRead)?.Item
            ?? throw new COMException("unavailable");
}
