using System.Threading.Tasks;
using System.Windows.Threading;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class NotesWindow
{
    private readonly DispatcherTimer editTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };

    private void StorageFailure()
    {
        archiveFailed = true;
        CloudStatus.Text = "无法保存本机副本。请检查磁盘空间，当前输入仍在这里。";
        UpdateCloudSyncLabel();
    }

    private bool StageInput(bool leaving = false, bool start = true)
    {
        editTimer.Stop();
        if (!CloudDirty || openingDraft && leaving) return true;
        if (cloudConflict || cloudUncertain)
            return !leaving && start || (archive != null ? SaveDraft() : ImportCurrent() != null);
        if (cloudSync == null || cloudAccount == null || cloudId == null) return false;
        var title = CloudTitle.Text;
        var current = CloudBody.Capture();
        string body = current.Text;
        // Only an older, offline plain-text snapshot may still need the legacy path.
        var paper = cloudCreating == null && current.Plain && cloudNote?.Paper == null ? null : current;
        if (string.IsNullOrWhiteSpace(title))
        {
            if (cloudCreating != null && string.IsNullOrWhiteSpace(body) && current.Plain) return true;
            if (!leaving && start && CloudTitle.IsKeyboardFocused) return true;
            title = "新建备忘录";
        }
        if (NotesCloudText.Problem(title, body, paper) is { } problem)
        {
            if (leaving && archive != null && SaveDraft()) return true;
            CloudStatus.Text = problem;
            return false;
        }
        try
        {
            CancelCloudRefresh();
            var edit = cloudSync.Archive.Enqueue(cloudId, cloudCreating == null ? "update" : "create",
                cloudNote, cloudCreating, title, body, draftKey, paper);
            draftKey = previewId = cloudCreating = null;
            openingDraft = false;
            cloudNote = edit.Display(cloudNote);
            if (title != CloudTitle.Text)
            {
                cloudLoading = true;
                CloudTitle.Text = title;
                cloudLoading = false;
            }
            CloudStatus.Text = "";
            LoadPreview();
            if (start) _ = cloudSync.DrainAsync(cloudAccount, cloudId);
            return true;
        }
        catch (Exception ex) when (App.IsStorageError(ex)) { StorageFailure(); return false; }
    }

    internal async Task WriteCloudAsync(string action, string? destination = null)
    {
        if (cloudSync == null || cloudAccount == null || cloudId == null || cloudUncertain || cloudConflict) return;
        if (action is "create" or "update")
        {
            if (!CanSubmit || !StageInput(start: false)) return;
        }
        else
        {
            if (!CloudAvailable || cloudNote == null || (action == "trash" ? !CloudTrash.IsEnabled :
                action is not ("move" or "restore") || !CloudMove.IsEnabled || (action == "restore") != cloudNote.Trash))
                return;
            if (action == "trash") destination = cloudFolders.FirstOrDefault(f => f.Trash)?.Id;
            if (destination == null || !cloudFolders.Any(f => f.Id == destination && f.Id != cloudNote.Folder &&
                f.Trash == (action == "trash")) || !StageInput(start: false)) return;
            CancelCloudRefresh();
            try
            {
                cloudSync.Archive.Enqueue(cloudId, action, cloudNote, destination,
                    cloudNote.Title, cloudNote.Body ?? "", null);
                if (action == "trash") ClearCloudSelection();
                else
                {
                    cloudFolder = destination;
                    cloudNote = cloudNote with { Folder = destination, Trash = false };
                    CloudBody.IsReadOnly = !cloudNote.Editable;
                    CloudTitle.IsReadOnly = !cloudNote.Editable || cloudNote.InlineEdit;
                    CloudStatus.Text = "";
                }
                LoadPreview();
            }
            catch (Exception ex) when (App.IsStorageError(ex)) { StorageFailure(); return; }
        }
        // The UI above is complete. Only the app-owned account queue awaits I/O.
        await cloudSync.DrainAsync(cloudAccount, cloudId);
    }

    private void LoadPreview()
    {
        if (Snapshot() is not { } snapshot) return;
        cloudFolders = snapshot.Folders;
        cloudRows = snapshot.Rows.ToList();
        if (cloudId != null) cloudHandle = cloudSync?.Handle(cloudId) ?? cloudHandle;
        DrawCloudRows();
        DrawCloudSources();
        CloudControls();
        if (CloudHasNote) UpdateCloudStamp();
    }

    private void CloudCompleted(string owner, NotesArchive.Change edit, CloudNotesResult? result,
        string? error, NotesArchive.Draft? copy)
    {
        if (closed || !CloudVisible || !CanBrowse) return;
        if (owner != cloudId) { DrawCloudSources(); return; }
        var preview = Snapshot();
        if (preview == null) return;
        if (edit.Action == "createFolder")
        {
            if (cloudFolder == edit.Id) cloudFolder = result?.CreatedFolder;
            if (cloudCreating == edit.Id) cloudCreating = result?.CreatedFolder ?? cloudCreating;
        }
        if (edit.Id == cloudNote?.Id)
        {
            if (result?.Selected is { } saved)
            {
                // Do not replace Text, clear undo or reset the caret on an echo.
                // A later keystroke can already be on screen or in the outbox.
                CloudBody.Rebase(edit.Paper, saved.Paper);
                cloudNote = preview.Opened.FirstOrDefault(n => n.Id == saved.Id) ?? saved;
                if (cloudFolder != null) cloudFolder = cloudNote.Folder;
            }
            else if (error != null && copy != null)
            {
                cloudNote = copy.Original;
                cloudCreating = copy.Folder;
                draftKey = copy.Key;
                cloudUncertain = copy.Uncertain;
                cloudConflict = !cloudUncertain;
                CloudStatus.Text = CloudError(error);
            }
            else if (edit.Original != null)
            {
                cloudFolder = edit.Original.Folder;
                PresentCloudNote(edit.Original);
            }
        }
        else if (result == null && edit.Action == "trash" && !CloudHasNote && edit.Original?.Body != null)
            PresentCloudNote(edit.Original);
        if (error != null) CloudStatus.Text = CloudError(error);
        LoadPreview();
    }
}
