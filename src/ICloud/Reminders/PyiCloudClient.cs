using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WindowsCalendar.ICloud.Reminders;

public sealed class PyiCloudClient : IRemindersClient, INotesClient
{
    private static readonly string Worker = Path.Combine(AppContext.BaseDirectory, "Reminders", "bridge.py");
    private static readonly string Python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".windowscalendar", "pyicloud-2026.12.4", "Scripts", "python.exe");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public bool Installed => File.Exists(Worker) && File.Exists(Python);

    // Import is an explicit, local user action. The original probe vault stays intact.
    public static string? ProbeFile(string region)
    {
        if (region is not ("CN" or "US")) return null;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var store = Path.Combine(local, "Packages", "PythonSoftwareFoundation.Python.3.12_qbz5n2kfra8p0",
            "LocalCache", "Local");
        return new[] { local, store }.Select(root => Path.Combine(root, "WindowsCalendar.RemindersProbe", region + ".dpapi"))
            .FirstOrDefault(File.Exists);
    }

    public static ReminderRequest Import(string region)
    {
        using var file = File.OpenRead(ProbeFile(region) ?? throw new ReminderException("missing"));
        if (file.Length is < 1 or > 512 * 1024) throw new ReminderException("storage");
        var sealedSession = new byte[file.Length];
        file.ReadExactly(sealedSession);
        return new("import", region, Session: Convert.ToBase64String(sealedSession));
    }

    public async Task<ReminderBatch> RunAsync(ReminderRequest request, Func<bool, string?>? challenge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Installed) throw new ReminderException("version");
        if (request.Region is not ("CN" or "US") || request.Mode is not ("import" or "login" or "read" or "write") ||
            (request.Change != null) != (request.Mode == "write") || (request.Mode == "login") != (request.Login != null))
            throw new ReminderException("input");

        return await InvokeAsync<ReminderBatch>(request, request.Mode, request.Change != null,
            batch => batch.Validate(request), challenge, token);
    }

    public Task<CloudNotesResult> RunNotesAsync(string region, string account, string session,
        NotesQuery query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Installed) throw new ReminderException("version");
        if (region is not ("CN" or "US") || !NotesQuery.Key(account) || session is not { Length: > 0 and < 800000 })
            throw new ReminderException("input");
        query.Validate();
        return InvokeAsync<CloudNotesResult>(new { mode = "notes", region, account, session, query }, "notes",
            query.Mutation, data => data.Validate(account, query), null, token);
    }

    private static async Task<T> InvokeAsync<T>(object request, string mode, bool mutation, Action<T> validate,
        Func<bool, string?>? challenge, CancellationToken token) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(mode == "login" ? 5 : 2));
        var ct = timeout.Token;
        using var worker = new Process
        {
            StartInfo = new ProcessStartInfo(Python)
            {
                ArgumentList = { "-I", "-B", "-X", "utf8", Worker },
                WorkingDirectory = Path.GetDirectoryName(Worker)!,
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            }
        };
        bool started = false, submitted = false;
        try
        {
            started = worker.Start();
            if (!started) throw new ReminderException("version");
            // Drain diagnostics without logging any text supplied by the remote service.
            var drain = worker.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await SendAsync(worker, request, ct);
            submitted = mutation;
            var result = await ReadAsync(worker.StandardOutput, ct);
            if (result.TryGetProperty("challenge", out var method))
            {
                if (mode != "login" || challenge == null ||
                    method.GetString() is not ("sms" or "device")) throw new ReminderException("challenge");
                ct.ThrowIfCancellationRequested();
                var code = challenge(method.GetString() == "sms");
                if (code == null) throw new OperationCanceledException();
                await SendAsync(worker, new { code }, ct);
                result = await ReadAsync(worker.StandardOutput, ct);
            }
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(ct);
            await drain;
            if (worker.ExitCode != 0) throw new InvalidDataException();
            if (!result.GetProperty("ok").GetBoolean())
                throw new ReminderException(result.GetProperty("error").GetString() ?? "unexpected");
            var batch = result.Deserialize<T>(Json) ?? throw new InvalidDataException();
            validate(batch);
            return batch;
        }
        catch (OperationCanceledException) when (submitted && mode == "notes")
        { throw new ReminderException("uncertain"); }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !ct.IsCancellationRequested) { throw; }
        catch (ReminderException) { throw; }
        catch (Exception)
        {
            throw new ReminderException(submitted ? "uncertain" : !started ? "version" :
                ct.IsCancellationRequested ? "network" : "incomplete");
        }
        finally
        {
            if (started && !worker.HasExited)
            {
                // Only this disposable worker, never the application or an external client.
                try { worker.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    private static async Task SendAsync(Process worker, object value, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        try
        {
            if (data.Length >= 16 * 1024 * 1024) throw new ReminderException("limit");
            var stream = worker.StandardInput.BaseStream;
            await stream.WriteAsync(data, ct);
            await stream.WriteAsync("\n"u8.ToArray(), ct);
            await stream.FlushAsync(ct);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static async Task<JsonElement> ReadAsync(StreamReader reader, CancellationToken ct)
    {
        var chunk = new char[8192];
        var json = new StringBuilder();
        while (json.Length <= 32 * 1024 * 1024)
        {
            int count = await reader.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            int end = Array.IndexOf(chunk, '\n', 0, count);
            json.Append(chunk, 0, end < 0 ? count : end);
            if (end < 0) continue;
            if (end + 1 != count) throw new InvalidDataException();
            return JsonSerializer.Deserialize<JsonElement>(json.ToString());
        }
        throw new InvalidDataException();
    }
}
