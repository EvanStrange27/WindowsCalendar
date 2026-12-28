using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WindowsCalendar.Desktop;

internal sealed record SavedICloud(string Account, string Password, bool Mainland,
    string[] Visible, string? DefaultId, bool Track, SavedICloud[]? Additional = null)
{
    public override string ToString() => nameof(SavedICloud);
}

internal sealed record SavedReminders(string Region, string Account, string Session, string[] Visible,
    bool Refresh, Dictionary<string, string> Sections, string? LoginName = null, string? DavPassword = null,
    string[]? Hidden = null, bool HideAll = false)
{
    public override string ToString() => nameof(SavedReminders);
}

internal sealed record SavedOutlook(string Identity, bool Track, string[]? Additional = null,
    string? DefaultIdentity = null)
{
    public override string ToString() => nameof(SavedOutlook);
}

internal sealed record SavedGrant(string Id, SourceKind Kind, string Name, bool IsDefault, bool Write, bool Delete = false,
    bool WholeAccount = false);
internal sealed record SavedCalendarDisplay(string[] Hidden, bool CompletedReminders, bool MondayFirst = false);
internal sealed record SavedAccess(SavedGrant[] Sources, bool Notes, bool Locations,
    bool AutoApprove = false, bool AutoApproveDeletes = false, bool Attachments = false, bool ReminderDetails = false, bool CalendarLinks = false,
    AppAccess? App = null);
internal sealed record SavedSubscription(string Name, string Url, bool Enabled, string? Color = null,
    bool HideSolarTerms = false, string? DayOffColor = null, string? WorkdayColor = null,
    bool UseSystemProxy = false, bool ResolveAtProxy = false, int RefreshHours = 24)
{
    internal static readonly int[] Intervals = [1, 2, 3, 6, 12, 24, 48, 72, 168];
    internal static bool ValidColor(string? color) =>
        color == null || color is { Length: 7 } && color[0] == '#' && color[1..].All(Uri.IsHexDigit);

    public override string ToString() => nameof(SavedSubscription);
}

// Keep secrets out of panel preferences, workspace snapshots and their recovery copies.
// Each provider can be replaced, forgotten or repaired independently.
internal sealed class SavedConnections(string directory)
{
    private readonly string cloud = Path.Combine(directory, "icloud.secrets.dpapi");
    private readonly string outlook = Path.Combine(directory, "outlook.secrets.dpapi");
    private readonly string access = Path.Combine(directory, "automation.secrets.dpapi");
    private readonly string ordering = Path.Combine(directory, "task-order.dpapi");
    private readonly string calendarDisplay = Path.Combine(directory, "calendar-display.dpapi");
    internal SavedCalendarDisplay? LoadCalendarDisplay() => Load<SavedCalendarDisplay>(calendarDisplay);
    internal void SaveCalendarDisplay(SavedCalendarDisplay display) => Save(calendarDisplay, display);
    internal string[] LoadOrder() => Load<string[]>(ordering) ?? [];
    internal void SaveOrder(string[] ids) => Save(ordering, ids);
    private readonly string subscriptions = Path.Combine(directory, "subscriptions.secrets.dpapi");
    private const int MaxBytes = 1024 * 1024;
    private const int QueueLimit = 48 * MaxBytes;

    private string QueuePath(string account) => Guid.TryParseExact(account, "N", out _)
        ? Path.Combine(directory, "Reminders", account + ".protected") : throw new InvalidDataException();

    internal PendingReminder[] LoadReminderQueue(string account)
    {
        var records = Load<PendingReminder[]>(QueuePath(account), QueueLimit) ?? [];
        if (records.Any(row => row.Account != account)) throw new InvalidDataException();
        return records.Select(row => row.Restored()).ToArray();
    }

    internal void SaveReminderQueue(string account, PendingReminder[] changes)
    {
        if (changes.Any(row => row.Account != account)) throw new InvalidDataException();
        if (changes.Length == 0) Forget(QueuePath(account));
        else Save(QueuePath(account), changes, QueueLimit);
    }

    private string ReminderPath(string region) => region is "CN" or "US"
        ? Path.Combine(directory, $"reminders-{region}.secrets.dpapi") : throw new ArgumentException(nameof(region));
    internal bool HasReminders(string region) => File.Exists(ReminderPath(region));
    internal SavedReminders? LoadReminders(string region)
    {
        var value = Load<SavedReminders>(ReminderPath(region));
        if (value != null && value.Region != region) throw new InvalidDataException();
        return value;
    }
    internal void SaveReminders(SavedReminders value) => Save(ReminderPath(value.Region), value);
    internal void ForgetReminders(string region) => Forget(ReminderPath(region));

    internal bool HasICloud => File.Exists(cloud);
    internal bool HasOutlook => File.Exists(outlook);

    internal SavedICloud? LoadICloud() => Load<SavedICloud>(cloud);
    internal SavedICloud[] LoadAccounts() => LoadICloud() is { } first
        ? [first with { Additional = null }, .. first.Additional ?? []] : [];
    internal void SaveAccounts(SavedICloud[] accounts)
    {
        if (accounts.Length == 0) ForgetICloud();
        else SaveICloud(accounts[0] with { Additional = accounts.Length == 1 ? null : accounts[1..] });
    }
    internal SavedSubscription[] LoadSubscriptions() => Load<SavedSubscription[]>(subscriptions) ?? [];
    internal void SaveSubscriptions(SavedSubscription[] values)
    {
        if (values.Length == 0) Forget(subscriptions);
        else Save(subscriptions, values);
    }
    internal SavedOutlook? LoadOutlook() => Load<SavedOutlook>(outlook);
    internal void SaveICloud(SavedICloud value) => Save(cloud, value);
    internal void SaveOutlook(SavedOutlook value) => Save(outlook, value);
    internal void ForgetICloud() => Forget(cloud);
    internal void ForgetOutlook() => Forget(outlook);
    internal SavedAccess? LoadAccess() => Load<SavedAccess>(access);
    internal void SaveAccess(SavedAccess value) => Save(access, value);
    internal void ForgetAccess() => Forget(access);

    private static byte[] Context(string path) =>
        Encoding.UTF8.GetBytes("WindowsCalendar/connection/v1/" + Path.GetFileName(path));

    private static void Validate(object? value)
    {
        if (value is PendingReminder[] work && work.All(p => p != null && p.Valid) &&
            work.DistinctBy(c => c.Key).Count() == work.Length) return;
        if (value is SavedCalendarDisplay { Hidden: { } hidden } &&
            hidden.All(id => !string.IsNullOrWhiteSpace(id) && id.Length <= 4096 && !id.Any(char.IsControl)) &&
            hidden.Distinct().Count() == hidden.Length) return;
        if (value is string[] order && order.All(id => Guid.TryParseExact(id, "N", out _)) && order.Distinct().Count() == order.Length) return;
        if (value is SavedAccess { Sources: not null } rule && (rule.Sources.Length > 0 || rule.App?.Enabled == true) &&
            (rule.App is not { Automatic: true } || rule.App.Writable) &&
            rule.App is not { Recovery: true, Desktop: false } &&
            rule.App is not { ManageSubscriptions: true, Subscriptions: false } &&
            rule.Sources.All(s => s != null && Guid.TryParseExact(s.Id, "N", out _) && Enum.IsDefined(s.Kind) &&
                s.Name is { Length: > 0 and <= 256 } && !s.Name.Any(char.IsControl) && (!s.Delete || s.Write)) &&
            (!rule.AutoApprove || rule.Sources.Any(s => s.Write)) &&
            (!rule.AutoApproveDeletes || rule.Sources.Any(s => s.Delete)) &&
            rule.Sources.DistinctBy(s => s.Id).Count() == rule.Sources.Length &&
            rule.Sources.Where(s => s.Kind == SourceKind.Outlook && !s.WholeAccount).GroupBy(s => s.Name).All(g => g.Count() == 1)) return;
        if (value is SavedReminders { Region: "CN" or "US", Session.Length: > 0 and < 800000,
                Visible: not null, Sections: not null } r && Guid.TryParseExact(r.Account, "N", out _) &&
            (r.LoginName == null || !string.IsNullOrWhiteSpace(r.LoginName) && r.LoginName.Length <= 320 &&
                !r.LoginName.Any(char.IsControl)) &&
            (r.DavPassword == null || r.LoginName != null && !string.IsNullOrWhiteSpace(r.DavPassword) &&
                r.DavPassword.Length <= 256 && !r.DavPassword.Any(char.IsControl)) &&
            r.Visible.All(id => Guid.TryParseExact(id, "N", out _)) && r.Visible.Distinct().Count() == r.Visible.Length &&
            (r.Hidden == null || r.Hidden.All(id => Guid.TryParseExact(id, "N", out _)) &&
                !r.Visible.Intersect(r.Hidden).Any()) && (!r.HideAll || r.Visible.Length == 0) &&
            r.Sections.All(p => Guid.TryParseExact(p.Key, "N", out _) &&
                !string.IsNullOrWhiteSpace(p.Value) && p.Value.Length <= 64 && !p.Value.Any(char.IsControl))) return;
        if (value is SavedOutlook o)
        {
            string[] ids = [o.Identity, .. o.Additional ?? []];
            if (!ids.Any(string.IsNullOrWhiteSpace) && ids.Distinct().Count() == ids.Length &&
                (o.DefaultIdentity == null || ids.Contains(o.DefaultIdentity))) return;
        }
        if (value is SavedSubscription[] feeds && feeds.All(f => f != null &&
            !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Url) &&
            SavedSubscription.Intervals.Contains(f.RefreshHours) &&
            SavedSubscription.ValidColor(f.Color) && SavedSubscription.ValidColor(f.DayOffColor) &&
            SavedSubscription.ValidColor(f.WorkdayColor))) return;
        static bool ValidLogin(SavedICloud c) => c != null && !string.IsNullOrWhiteSpace(c.Account) &&
            !string.IsNullOrWhiteSpace(c.Password) && c.Visible != null &&
            !c.Visible.Any(string.IsNullOrWhiteSpace) && c.Visible.Distinct().Count() == c.Visible.Length &&
            (c.DefaultId == null || !string.IsNullOrWhiteSpace(c.DefaultId));
        if (value is SavedICloud first)
        {
            SavedICloud[] accounts = [first, .. first.Additional ?? []];
            if (accounts.All(ValidLogin) && accounts.Skip(1).All(a => a.Additional == null) &&
                accounts.Select(a => a.Account.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == accounts.Length &&
                accounts.Count(a => a.DefaultId != null) <= 1) return;
        }
        throw new InvalidDataException("Invalid connection settings");
    }

    private static T? Load<T>(string path, int limit = MaxBytes) where T : class
    {
        byte[] encrypted;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length <= 0 || file.Length > limit) throw new InvalidDataException("Invalid connection file");
            encrypted = new byte[file.Length];
            file.ReadExactly(encrypted);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }

        var bytes = ProtectedData.Unprotect(encrypted, Context(path), DataProtectionScope.CurrentUser);
        try
        {
            var value = JsonSerializer.Deserialize<T>(bytes);
            Validate(value);
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void Save<T>(string path, T value, int limit = MaxBytes)
    {
        Validate(value);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, Context(path), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (encrypted.Length > limit) throw new InvalidDataException("Connection file too large");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private static void Forget(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
}
