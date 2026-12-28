using System.Text.Json;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

internal sealed record NoteLinkRequest(string IfVersion, int Line, int Offset);

internal sealed record WindowRequest(string Target, DateOnly? Date = null, string? SourceId = null,
    string? Id = null, string? Query = null, string? FolderId = null, string? Period = null,
    string? SmartList = null, bool? ShowCompleted = null, bool CompletedOnly = false, string[]? Tags = null,
    bool? AnyTag = null, bool? GroupToday = null, string? Sort = null, bool? Focus = null,
    string? Find = null, bool Trash = false, NoteLinkRequest? NoteLink = null)
{
    internal TaskFilter Filter => SmartList == null ? TaskFilter.All : Enum.Parse<TaskFilter>(SmartList, true);
    internal bool HasNoteOptions => SourceId != null || Id != null || FolderId != null || Query != null ||
        Focus != null || Find != null || Sort != null || Trash;
    internal bool HasTaskOptions => SourceId != null || Id != null || Query != null || SmartList != null ||
        ShowCompleted != null || CompletedOnly || Tags != null || GroupToday != null;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static WindowRequest Parse(JsonElement args, AccountScope scope)
    {
        var request = args.Deserialize<WindowRequest>(Json) ?? throw new ChangeRejected("INVALID_INPUT");
        if (request.Id != null && request.SourceId == null || request.Date?.Year is 1 or 9999 ||
            request.Target == "notes" && request.HasNoteOptions && request.SourceId == null ||
            request.Target == "calendar" && (request.SourceId != null && request.Id == null ||
                request.Id != null && request.Date != null) ||
            request.Find != null && (request.Id == null || request.Focus == false) ||
            request.NoteLink != null && (request.Id == null || request.Find != null || request.Target != "notes") ||
            request.Target is "reminders" or "widget" && request.SourceId != null && request.Filter != TaskFilter.All ||
            request.GroupToday != null && request.Filter != TaskFilter.Today ||
            request.AnyTag != null && request.Tags == null || request.Tags?.Any(t =>
                string.IsNullOrWhiteSpace(t.TrimStart('#')) || t.Any(char.IsControl)) == true)
            throw new ChangeRejected("INVALID_INPUT");
        if (!request.Authorized(scope)) throw new ChangeRejected("FORBIDDEN");
        return request;
    }

    internal bool Authorized(AccountScope scope)
    {
        if (!scope.App.Desktop || Tags != null && !scope.ReminderDetails) return false;
        if (SourceId == null)
            return !(HasTaskOptions && Target is "reminders" or "widget") ||
                scope.Granted.Any(g => g.Kind is SourceKind.Outlook or SourceKind.Reminders);
        if (Target == "calendar" && SourceId.StartsWith("feed_", StringComparison.Ordinal))
            return scope.App.Subscriptions;
        return scope.Granted.Any(g => g.Id == SourceId && Target switch
        {
            "calendar" => g.Kind == SourceKind.ICloud,
            "notes" => g.Kind == SourceKind.Notes,
            "reminders" or "widget" => g.Kind is SourceKind.Outlook or SourceKind.Reminders,
            _ => false
        });
    }
}

public partial class TaskCard
{
    internal bool ApplyView(WindowRequest view)
    {
        var tags = view.Tags?.Select(t => "#" + t.TrimStart('#')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ShowView(view.SourceId, view.Filter, view.CompletedOnly, view.Query?.Trim() ?? "", tags, view);
    }
}

internal partial class NotesWindow
{
    internal bool EditingDraft => draftKey != null || CloudDirty || CloudBusy;

    internal async Task NavigateCloudAsync(WindowRequest view, Func<bool> live, string? draft = null)
    {
        if (closed || !live() || cloudManager is not { Active: true } manager) return;
        if (firstBrowse is { IsCompleted: false } initial) await initial;
        var account = manager.Accounts.SingleOrDefault(a => a.Live && NotesAutomation.SourceId(a) == view.SourceId);
        if (account == null || closed || !live() || CloudBusy) return;
        if (account != cloudAccount || !Bound) await BrowseCloudAsync(account, preferArchive: true);
        if (closed || !live() || !CanBrowse || account != cloudAccount) return;
        if (draft != null)
        {
            if (Snapshot()?.Drafts.SingleOrDefault(d => d.Key == draft) is { } item && !EditingDraft)
                await OpenDraftAsync(item);
            return;
        }
        if (view.Id != null && !cloudRows.Any(n => n.Id == view.Id) ||
            view.FolderId != null && !cloudFolders.Any(f => f.Id == view.FolderId)) await RefreshCloudAsync();
        if (closed || !live() || !CanBrowse || account != cloudAccount) return;
        var row = cloudRows.SingleOrDefault(n => n.Id == view.Id);
        if (view.Id != null && (row == null || !row.IsPrivate || row.Locked || row.Trash != view.Trash)) return;
        string? folder = view.FolderId ?? row?.Folder ??
            (view.Trash ? cloudFolders.FirstOrDefault(f => f.Trash && f.IsPrivate)?.Id : null);
        if (folder == null && view.Trash || row != null && row.Folder != folder ||
            folder != null && !cloudFolders.Any(f => f.Id == folder && f.IsPrivate && f.Trash == view.Trash)) return;
        ShowCloudFolder(folder);
        if (cloudFolder != folder || !live()) return;
        if (view.Sort != null) alphabetical = view.Sort == "title";
        if (view.Query != null)
        {
            ShowCloudSearch(view.Query.Length != 0);
            CloudFind.Text = view.Query;
        }
        DrawCloudRows();
        if (view.Id != null)
        {
            await SelectCloudNoteAsync(view.Id);
            if (closed || !live() || account != cloudAccount || cloudNote?.Id != view.Id) return;
        }
        if (view.Focus != null || view.Find != null) FocusEditor(view.Focus ?? true);
        if (view.NoteLink is { } link)
        {
            bool Current() => !closed && live() && account == cloudAccount && !EditingDraft && !cloudUncertain &&
                !cloudConflict && cloudNote is { } selected && selected.Id == view.Id &&
                NotesAutomation.Version(selected) == link.IfVersion && Snapshot()?.Outbox.Any(c => c.Id == selected.Id) != true;
            if (!Current() || !CloudBody.ShowLink(link.Line, link.Offset, Current))
                CloudStatus.Text = "备忘录版本或链接已变化，请重新核对。";
        }
        if (view.Find != null) { PageFind.Text = view.Find; PageFind.Focus(); }
    }
}
