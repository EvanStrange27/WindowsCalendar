using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WindowsCalendar.Updater;

// One identifier selects both the program and its private data copy. No path comes from the journal.
internal sealed record ActivationSlot(Guid Id, Version Version, string Commit)
{
    internal string Program(DirectoryInfo root) => Path.Combine(root.FullName, $"stage-{Id:N}");
    internal string Data(DirectoryInfo root) => Path.Combine(root.FullName, $"data-{Id:N}");
    internal string Database(DirectoryInfo root) => Path.Combine(Data(root), "workspace.sqlite");

    internal void Validate(DirectoryInfo root, bool requireFiles)
    {
        if (Id == Guid.Empty || Version is not { Build: >= 0, Revision: -1 } ||
            Commit == null || !Regex.IsMatch(Commit, @"\A[0-9a-f]{40}\z"))
            throw new InvalidDataException("Invalid activation identity.");
        if (!requireFiles) return;
        RequireRegular(Program(root), true);
        RequireRegular(Data(root), true);
        RequireRegular(Database(root), false);
        RequireRegular(Path.Combine(Program(root), "WindowsCalendar.exe"), false);
        RequireRegular(Path.Combine(Program(root), "wcal.exe"), false);
    }

    internal static void RequireRegular(string path, bool directory)
    {
        if (!(directory ? Directory.Exists(path) : File.Exists(path)) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Missing or redirected activation file.");
    }
}

// Internal transaction for a paused, quiescent host. The caller has already verified the package,
// copied a consistent database snapshot and must keep the probe offline and confined to the new slot.
internal sealed class ActivationJournal : IDisposable
{
    private sealed record State(int Format, ActivationSlot Active, ActivationSlot? Fallback, Version? BlockedThrough);
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };
    private readonly DirectoryInfo root;
    private readonly string pointer;
    private readonly FileStream lease;
    private State state;
    private int busy;
    internal ActivationSlot Active => state.Active;
    internal Version? BlockedThrough => state.BlockedThrough;

    internal static ActivationJournal Initialize(DirectoryInfo root, ActivationSlot installed) => new(root, installed);
    internal static ActivationJournal Open(DirectoryInfo root) => new(root, null);

    private ActivationJournal(DirectoryInfo root, ActivationSlot? installed)
    {
        this.root = root;
        ActivationSlot.RequireRegular(root.FullName, true);
        pointer = Path.Combine(root.FullName, "activation.json");
        string gate = Path.Combine(root.FullName, "activation.lock");
        if (Path.Exists(gate)) ActivationSlot.RequireRegular(gate, false);
        lease = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (installed != null)
            {
                installed.Validate(root, true);
                state = new(1, installed, null, null);
                Write(state, replace: false);
                return;
            }
            state = Read();
            // A missing or partly migrated trial must not strand a healthy previous installation.
            if (state.Fallback != null) Restore();
        }
        catch { lease.Dispose(); throw; }
    }

    private State Read()
    {
        ActivationSlot.RequireRegular(pointer, false);
        using var stream = File.OpenRead(pointer);
        if (stream.Length > 4096) throw new InvalidDataException("Oversized activation state.");
        State? saved;
        try { saved = JsonSerializer.Deserialize<State>(stream, Strict); }
        catch (JsonException) { throw new InvalidDataException("Unreadable activation state."); }
        if (saved is not { Format: 1, Active: not null } ||
            saved.BlockedThrough is { Build: < 0 } or { Revision: >= 0 })
            throw new InvalidDataException("Invalid activation state.");
        saved.Active.Validate(root, saved.Fallback == null);
        saved.Fallback?.Validate(root, true);
        if (saved.Fallback != null && (saved.Fallback.Id == saved.Active.Id ||
            saved.Active.Version <= saved.Fallback.Version || saved.Active.Version <= saved.BlockedThrough))
            throw new InvalidDataException("Invalid transition.");
        return saved;
    }

    private void Write(State next, bool replace = true)
    {
        string temp = pointer + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, next, Strict);
                file.Flush(true);
            }
            File.Move(temp, pointer, replace);
            state = next;
        }
        finally { File.Delete(temp); }
    }

    private void Restore()
    {
        var previous = state.Fallback ?? throw new InvalidOperationException();
        previous.Validate(root, true);
        Write(new(1, previous, null, state.Active.Version));
    }

    internal async Task<bool> TrialAsync(ActivationSlot next, Func<CancellationToken, Task<bool>> probe,
        TimeSpan timeout, CancellationToken cancellation = default)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw new InvalidOperationException("Activation in use.");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (state.Fallback != null || Read() != state) throw new InvalidDataException("Activation is not stable.");
            next.Validate(root, true);
            if (next.Id == Active.Id || next.Version <= Active.Version || next.Version <= BlockedThrough)
                throw new InvalidDataException("Ineligible candidate.");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            Write(new(1, next, Active, BlockedThrough));
            try
            {
                var token = stop.Token;
                var result = await Task.Run(() => probe(token), token).WaitAsync(timeout, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!result) return false;
                next.Validate(root, true);
                Write(new(1, next, null, null));
                return true;
            }
            finally
            {
                if (state.Fallback != null)
                {
                    _ = stop.CancelAsync();
                    Restore();
                }
            }
        }
        finally { Interlocked.Exchange(ref busy, 0); }
    }

    public void Dispose()
    {
        int prior = Interlocked.CompareExchange(ref busy, -1, 0);
        if (prior == 1) throw new InvalidOperationException("Cannot release an active transaction.");
        if (prior == 0) lease.Dispose();
    }
}
