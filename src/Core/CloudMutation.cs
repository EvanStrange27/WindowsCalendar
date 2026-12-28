namespace WindowsCalendar.Core;

// Only the desktop owns the submit delegate. Neither this transient preview nor
// any session, note body or provider locator is serialized in the receipt.
public sealed record CloudMutation(ItemChange Change, string[] Fields, string? Version,
    Func<CancellationToken, Task<CloudConfirmation>> Submit, string? TargetLabel = null,
    string? Details = null, long StagedBytes = 0, string? PreviewText = null);

public sealed record CloudConfirmation(string Id, string? Version);

public interface ICloudAutomation
{
    IEnumerable<Todo> AutomationTasks();
    bool CanAutomate(Todo task);
    CloudMutation PrepareReminder(AccessSource source, string name, System.Text.Json.JsonElement args);
    Task<object> NotesAsync(AccessSource source, string name, System.Text.Json.JsonElement args,
        bool canWrite, CancellationToken token, AutomationFiles? files = null);
}
