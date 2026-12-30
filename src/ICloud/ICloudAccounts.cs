using WindowsCalendar.Core;

namespace WindowsCalendar.ICloud;

public interface ICloudSession
{
    Task<IReadOnlyList<CloudCalendar>> DiscoverAsync(CancellationToken ct = default);
    Task<CalendarSnapshot> ReadForSyncAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, CancellationToken ct = default);
    Task<byte[]> FileAsync(CalendarSelection selection, SourceBinding source, RemoteItem item, EventFile file,
        CancellationToken ct = default) => throw new ChangeRejected("READ_ONLY");
    Task<RemoteItem?> ReadRetainedMoveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct) => Task.FromResult<RemoteItem?>(null);
    Task<bool> CreationMissingAsync(CalendarSelection selection, SourceBinding source, Operation op,
        CancellationToken ct) => Task.FromResult(false);
    Task<DeliveryReceipt> SaveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct = default);
}

// Each account keeps its own transport, credentials, cache and home collection.
// Nothing routes by calendar name, connection order or resource path.
public sealed class ICloudAccounts : ICloudSession, IDisposable
{
    private sealed class Member(ICloudClient client, IReadOnlyList<CloudCalendar> books)
    {
        internal readonly ICloudClient Client = client;
        internal IReadOnlyList<CloudCalendar> Books = books;
    }
    private readonly Dictionary<string, Member> members = new(StringComparer.OrdinalIgnoreCase);
    public string? RejectedAccount { get; private set; }
    public IReadOnlyList<string> Accounts => members.Keys.ToArray();
    public IReadOnlyList<CloudCalendar> Calendars => members.Values.SelectMany(a => a.Books).ToArray();

    public bool Owns(string account, string id) =>
        members.TryGetValue(account, out var member) && member.Books.Any(c => c.Id == id);

    public ICloudClient ForCalendar(string identity) => members.Values
        .SingleOrDefault(a => a.Books.Any(c => c.Id == identity))?.Client ??
            throw new ChangeRejected("TARGET_REQUIRED");

    public async Task AddAsync(string account, ICloudClient client, CancellationToken ct)
    {
        try
        {
            if (members.ContainsKey(account)) throw new CalDavException("此账户已连接。");
            var books = await client.DiscoverAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (books.Count == 0) throw new CalDavException("没有找到支持日程的日历。");
            if (Calendars.Select(c => c.Id).Intersect(books.Select(c => c.Id)).Any())
                throw new CalDavException("日历标识重复，无法区分账户。");
            members.Add(account, new Member(client, books));
        }
        catch { client.Dispose(); throw; }
        Label();
    }

    public void Remove(string account)
    {
        if (members.Remove(account, out var member)) member.Client.Dispose();
        if (StringComparer.OrdinalIgnoreCase.Equals(RejectedAccount, account)) RejectedAccount = null;
        Label();
    }

    private void Label()
    {
        int index = 0;
        foreach (var account in members.Values)
        {
            index++;
            CloudCalendar.LabelCatalog(account.Books, members.Count == 1 ? null : $"账户 {index}");
        }
    }

    public Task<IReadOnlyList<CloudCalendar>> DiscoverAsync(CancellationToken ct = default) =>
        DiscoverAsync(null, ct);

    public async Task<IReadOnlyList<CloudCalendar>> DiscoverAsync(CalendarSelection? selected, CancellationToken ct)
    {
        var requested = selected?.Visible.Select(c => c.Id).ToHashSet();
        if (selected?.ConfirmedDefault is { } target) requested!.Add(target.Id);
        foreach (var (account, member) in members.ToArray())
        {
            if (requested != null && !member.Books.Any(c => requested.Contains(c.Id))) continue;
            try { member.Books = await member.Client.DiscoverAsync(ct); }
            catch (CalDavException e) when (e.AuthenticationRequired) { RejectedAccount = account; throw; }
            ct.ThrowIfCancellationRequested();
        }
        Label();
        return Calendars;
    }

    private static CalendarSelection Scope(Member member, CalendarSelection selection)
    {
        var ids = member.Books.Select(c => c.Id).ToHashSet();
        return new(selection.Visible.Where(c => ids.Contains(c.Id)),
            selection.ConfirmedDefault is { } target && ids.Contains(target.Id) ? target : null);
    }

    public Task<CalendarSnapshot> ReadForSyncAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, CancellationToken ct = default) =>
        ReadAsync(selection, from, toExclusive, ct, true);

    public async Task<CalendarSnapshot> ReadAsync(CalendarSelection selection, DateTimeOffset from,
        DateTimeOffset toExclusive, CancellationToken ct = default, bool track = false)
    {
        var current = selection.Rebind(Calendars);
        var pages = new List<CalendarSnapshot>();
        foreach (var (account, member) in members.ToArray())
        {
            var scoped = Scope(member, current);
            if (scoped.Visible.Count == 0) continue;
            try
            {
                pages.Add(await (track ? member.Client.ReadForSyncAsync(scoped, from, toExclusive, ct) :
                    member.Client.ReadAsync(scoped, from, toExclusive, ct)));
            }
            catch (CalDavException e) when (e.AuthenticationRequired) { RejectedAccount = account; throw; }
            ct.ThrowIfCancellationRequested();
        }
        return new CalendarSnapshot(pages.SelectMany(p => p.Events).OrderBy(e => e.Start).ToArray(),
            Enum.GetValues<SkipReason>().ToDictionary(r => r, r => pages.Sum(p => p.SkipCounts[r])))
        {
            SkipDetails = pages.SelectMany(p => p.SkipDetails).Take(64).ToArray(),
            Resources = track ? pages.SelectMany(p => p.Resources!).ToDictionary(kv => kv.Key, kv => kv.Value) : null
        };
    }

    public Task<byte[]> FileAsync(CalendarSelection selection, SourceBinding source, RemoteItem item, EventFile file,
        CancellationToken ct = default)
    {
        var client = ForCalendar(source.Identity);
        var member = members.Values.Single(m => m.Client == client);
        return client.FileAsync(Scope(member, selection), source, item, file, ct);
    }

    public Task<RemoteItem?> ReadRetainedMoveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct) => ForCalendar(attempt.Target.Identity).ReadRetainedMoveAsync(selection, attempt, ct);

    public Task<bool> CreationMissingAsync(CalendarSelection selection, SourceBinding source, Operation op,
        CancellationToken ct) => ForCalendar(source.Identity).CreationMissingAsync(selection, source, op, ct);

    public Task<DeliveryReceipt> SaveAsync(CalendarSelection selection, DeliveryAttempt attempt,
        CancellationToken ct = default)
    {
        var client = ForCalendar(attempt.Target.Identity);
        if (attempt.Destination is { } destination)
        {
            var receiver = members.Values.SingleOrDefault(m => m.Books.Any(c => c.Id == destination.Identity));
            if (receiver == null) return Task.FromResult(new DeliveryReceipt(Delivery.Conflict));
            if (receiver.Client != client)
                return client.MoveAsync(selection, attempt, ct, receiver.Client);
        }
        var member = members.Values.Single(m => m.Client == client);
        return client.SaveAsync(Scope(member, selection), attempt, ct);
    }

    public void Dispose()
    {
        RejectedAccount = null;
        foreach (var member in members.Values) member.Client.Dispose();
        members.Clear();
    }
}
