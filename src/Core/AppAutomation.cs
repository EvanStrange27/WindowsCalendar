using System.Text.Json;

namespace WindowsCalendar.Core;

// Independent of account consent. Existing grants never acquire local privileges on upgrade.
public sealed record AppAccess(bool Desktop = false, bool Automatic = false)
{
    public bool Enabled => Desktop;
    public bool Allows(string area) => area == "desktop" && Desktop;
    public static string? Area(string tool) => tool switch
    {
        "app_settings" or "app_fonts" or "app_open" or "app_configure" or "app_command" or
            "calendar_display" or "app_activity" or "change_cancel" => "desktop",
        _ => null
    };
}

public interface IAppAutomation
{
    bool Supports(string name);
    // Only settings snapshots, a scheduled interaction or an inert preview.
    object Prepare(string name, JsonElement args, AccountScope scope);
}

// No delegates, addresses or settings values ever enter the durable receipt.
public sealed record AppMutation(string Summary, string Details, string[] Fields, Action Validate,
    Func<CancellationToken, Task<CloudConfirmation?>> Apply, bool Manual = false, bool Delete = false,
    bool Requested = false);

public sealed partial class AutomationRequests
{
    public event Action? RequestWithdrawn;

    private string Provider(Receipt row) =>
        demo != null ? "demo" : AppAccess.Area(row.Action ?? "") ?? (row.Provider ?? Queue.Source(row.SourceId)?.Kind) switch
        {
            SourceKind.Reminders => "reminders", SourceKind.Notes => "notes",
            SourceKind.Outlook => "outlook", SourceKind.ICloud => "icloud", _ => "account"
        };

    private bool CanCancel(Guid id) =>
        waiting.TryGetValue(id, out var item) && ((!item.Preauthorized && !checking.Contains(id)) ||
            undoWindow.TryGetValue(id, out var window) && clock() < window.Until);

    internal object Activity()
    {
        Expire();
        return new
        {
            kind = "activity",
            items = receipts.Values.Select(r => r.Value).Where(CanReadReceipt)
                .OrderByDescending(r => CanCancel(r.RequestId)).ThenByDescending(r => r.RequestedAt).Take(20)
                .Select(r => new { requestId = r.RequestId, requestedAt = r.RequestedAt, provider = Provider(r),
                    action = r.Action ?? "unknown", state = State(r, Queue.Find(r.RequestId)), canCancel = CanCancel(r.RequestId) })
        };
    }

    internal object Withdraw(Guid id)
    {
        Expire();
        if (!receipts.TryGetValue(id, out var row) || !CanReadReceipt(row.Value)) throw new ChangeRejected("NOT_FOUND");
        if (row.Value.State == "cancelled") return Status(id);
        if (!CanCancel(id)) throw new ChangeRejected("CONFLICT");
        if (undoWindow.ContainsKey(id))
        {
            if (!UndoDeletion(id)) throw new ChangeRejected("CONFLICT");
        }
        else End(id, "cancelled");
        RequestWithdrawn?.Invoke();
        return Status(id);
    }

    internal object PreviewApp(string name, AppMutation command)
    {
        Expire();
        if (scope == null || AppAccess.Area(name) is not { } area || !scope.App.Allows(area))
            throw new ChangeRejected("FORBIDDEN");
        if (previews.Count >= 64) throw new ChangeRejected("BUSY");
        command.Validate();
        var change = new ItemChange(Guid.Empty, Guid.NewGuid(), 0, new ItemData(area, command.Summary), Delete: command.Delete);
        return Preview(name, "本机应用", change, command.Fields, app: command);
    }
}
