using System.Text.Json;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.ICloud.Reminders;

internal static partial class ReminderChecks
{
    private static void NoteOperations(Action<bool, string> check)
    {
        string key = Guid.NewGuid().ToString("N"), version = Guid.NewGuid().ToString("N");
        var page = new CloudPaper([
            new([new("A"), new("检查🎒", 3, "https://example.org", "#AB4502", "Example", 18), new("Z")],
                Kind: 103, Done: true, Indent: 2, Align: 1),
            new([new("前"), new(CloudPaper.Marker, Piece: key), new("后")])
        ], [new(key, "table", Version: version, Cells: [["一", "二"]])]);
        var copy = new NotesPaperEdits(page, "test", null);
        copy.SetBody("开头检查🎒结尾\n开头\uFFFC结尾");
        var after = copy.Build(JsonSerializer.SerializeToElement(new
        {
            edits = new object[]
            {
                new { op = "resize", @object = 0, rows = 2, columns = 2 },
                new { op = "cell", @object = 0, row = 1, column = 0, text = "林" },
                new { op = "format", line = 0, offset = 4, length = 2, marks = 5 },
                new { op = "check", line = 0, done = false }
            }
        }));
        check(after.Valid(after.Text, true) && after.Lines[0] is { Done: false, Indent: 2, Align: 1 } &&
            after.Lines[0].Runs[1] == (page.Lines[0].Runs[1] with { Text = "检查" }) &&
            after.Lines[0].Runs[2] == (page.Lines[0].Runs[1] with { Text = "🎒", Marks = 5 }) &&
            after.Objects[0].Version == version && after.Objects[0].Cells![1][0] == "林" &&
            page.Objects[0].Cells!.Length == 1 && page.Lines[0].Done,
            "Disjoint edits keep inline styles, image markers, cells and immutable before values");
        void Reject(CloudPaper original, object op, string code = "INVALID_INPUT")
        {
            try
            {
                new NotesPaperEdits(original, "test", null).Build(JsonSerializer.SerializeToElement(new { edits = new[] { op } }));
                throw new Exception("Expected rejection");
            }
            catch (ChangeRejected e) { check(e.Code == code, "Reject unsafe edit " + code); }
        }
        Reject(page, new { op = "text", line = 0, offset = 4, length = 1, text = "x" });
        Reject(page, new { op = "text", line = 1, offset = 1, length = 1, text = "x" });
        Reject(page, new { op = "deleteLine", line = 1 });
        Reject(page, new { op = "format", line = 0, offset = 0, length = 1, link = "file:///bad" });
        Reject(page with { Objects = [page.Objects[0] with { ReadOnly = true }] },
            new { op = "cell", @object = 0, row = 0, column = 0, text = "fail" }, "READ_ONLY");
        Reject(page, new { op = "file", line = 0, uploadId = key }, "FORBIDDEN");
        var simple = new NotesPaperEdits(CloudPaper.FromText("甲\n乙"), "test", null);
        simple.SetBody("🙂\n甲\n乙\n尾\n");
        check(simple.Build(JsonSerializer.SerializeToElement(new { })).Text == "🙂\n甲\n乙\n尾\n",
            "Multiline insert and trailing blank line");
        var replacement = new NotesPaperEdits(CloudPaper.FromText("甲🎒"), "test", null);
        replacement.SetBody("甲🧳");
        check(replacement.Build(JsonSerializer.SerializeToElement(new { })).Text == "甲🧳", "Whole scalar replacement");
    }

    private static void AutomatedNotes(Action<bool, string> check, ReminderManager manager, ReminderAccount account,
        Fake fake, Action<Task> wait)
    {
        static string Key() => Guid.NewGuid().ToString("N");
        NoteOperations(check);
        var api = new NotesAutomation(manager);
        string sourceId = NotesAutomation.SourceId(account);
        var source = new AccessSource(sourceId, "备忘录 · 账户 2", SourceKind.Notes, false, DateTimeOffset.Now,
            CanWrite: true, SupportsDelete: true);
        var home = new CloudFolder(Key(), "我的备忘录", null, false, IsDefault: true, IsPrivate: true);
        var travel = new CloudFolder(Key(), "旅行", home.Id, false, IsPrivate: true);
        var shared = new CloudFolder(Key(), "不可见文件夹", null, false);
        var bin = new CloudFolder(Key(), "最近删除", null, true, IsPrivate: true);
        var nested = new CloudFolder(Key(), "不能间接访问", shared.Id, false, IsPrivate: true);
        string version = Key(), id = Key();
        var item = new CloudNote(id, travel.Id, "远足", "不能出现在列表的摘要", DateTimeOffset.Now, false, false,
            new string('林', 4095) + "🏔路线\n", version, true, Revision: version, IsPrivate: true);
        var locked = new CloudNote(Key(), travel.Id, "", "", null, true, false, IsPrivate: true);
        var trash = new CloudNote(Key(), bin.Id, "不可见垃圾箱记录", "", null, false, true, IsPrivate: true);
        var outside = new CloudNote(Key(), travel.Id, "非私有", "", null, false, false);
        var other = new CloudNote(Key(), nested.Id, "非私有父级", "", null, false, false, IsPrivate: true);
        int reads = 0, opens = 0, sends = 0;
        bool loseReply = false, changedVisibility = false;
        fake.Query = (owner, q) =>
        {
            if (owner != account.Saved!.Account) throw new InvalidOperationException("Wrong Notes account");
            string handle = "fixture-opaque-handle";
            if (q.Action == "browse")
            {
                reads++;
                return Task.FromResult(new CloudNotesResult
                {
                    Account = owner, Handle = handle, Folders = [bin, shared, travel, nested, home],
                    Rows = [item with { Version = null, Body = null, Editable = false }, trash, locked, outside, other]
                });
            }
            if (q.Handle != handle) throw new InvalidOperationException("Bad handle");
            if (q.Action == "open") opens++;
            if (q.Mutation)
            {
                if (!account.Writing || !manager.Writing || q.Action != "create" && q.Version != item.Version)
                    throw new InvalidOperationException("A write did not share the original version and gate");
                sends++;
                version = Key();
                string body = q.Body is { } text ? text.EndsWith('\n') ? text[..^1] : text : item.Body!;
                item = item with
                {
                    Id = q.Id ?? Key(), Title = q.Title ?? item.Title, Body = body,
                    Folder = q.Action == "trash" ? bin.Id : q.Folder ?? item.Folder, Trash = q.Action == "trash",
                    Version = version, Revision = version
                };
                if (loseReply) throw new ReminderException("uncertain");
            }
            var result = new CloudNotesResult
            {
                Account = owner, Handle = handle, Selected = changedVisibility ? item with { IsPrivate = false } : item
            };
            result.Validate(owner, q);
            return Task.FromResult(result);
        };

        T Result<T>(Task<T> task) { wait(task); return task.GetAwaiter().GetResult(); }
        object Run(string name, object args, bool write = true, AccessSource? target = null) =>
            Result(api.ExecuteAsync(target ?? source, name, JsonSerializer.SerializeToElement(args), write, default));
        void Reject(string code, Action work)
        {
            try { work(); throw new InvalidOperationException("Expected Notes operation rejection"); }
            catch (ChangeRejected e) { check(e.Code == code, $"Reject Notes action with {code}"); }
        }
        JsonElement Read(string name, object args, bool write = true) => JsonSerializer.SerializeToElement(Run(name, args, write));
        try
        {
            check(sourceId.Length == 32 && sourceId != account.Saved!.Account &&
                sourceId != NotesAutomation.SourceId(manager.Account("US")), "Notes source is stable, scoped and separate from the session ID");
            Reject("FORBIDDEN", () => Run("note_folders", new { sourceId = Key() }));
            Reject("FORBIDDEN", () => Run("note_delete", new { sourceId, id, ifVersion = version }, false));
            Reject("FORBIDDEN", () => Run("note_delete", new { sourceId, id, ifVersion = version },
                target: source with { SupportsDelete = false }));
            Reject("INVALID_INPUT", () => Run("note_get", new { sourceId, id, offset = 50 }));
            check(reads == 0, "Invalid account, permissions or unversioned continuations make no Notes call");
            var folders = Read("note_folders", new { sourceId });
            var list = Read("note_list", new { sourceId });
            check(folders.GetArrayLength() == 2 && folders[0].GetProperty("isDefault").GetBoolean() &&
                folders[1].GetProperty("parentId").GetString() == home.Id && list.GetArrayLength() == 1 &&
                list[0].GetProperty("id").GetString() == id && !list[0].TryGetProperty("body", out _) &&
                !list[0].TryGetProperty("snippet", out _) && !list.GetRawText().Contains("fixture-opaque") && opens == 0,
                "Directory and titles exclude trash, locked, unverified and non-private ancestors, handles and snippets");
            check(Read("note_list", new { sourceId, folderId = travel.Id, query = "路线" }).GetArrayLength() == 0 &&
                Read("note_list", new { sourceId, folderId = home.Id }).GetArrayLength() == 0, "Notes search never scans bodies");
            foreach (var hidden in new[] { locked, trash, outside, other })
                Reject("NOT_FOUND", () => Run("note_get", new { sourceId, id = hidden.Id }));
            check(opens == 0, "Hidden Notes rows cannot be opened using known IDs");
            var first = Read("note_get", new { sourceId, id }, false);
            int offset = first.GetProperty("nextOffset").GetInt32();
            var more = Read("note_get", new { sourceId, id, offset, ifVersion = version });
            check(offset == 4095 && first.GetProperty("body").GetString() + more.GetProperty("body").GetString() == item.Body &&
                !first.GetProperty("writable").GetBoolean() && more.GetProperty("writable").GetBoolean() &&
                more.GetProperty("nextOffset").ValueKind == JsonValueKind.Null, "Versioned chunks preserve supplementary characters");
            Reject("INVALID_INPUT", () => Run("note_get", new { sourceId, id, offset = 4096, ifVersion = version }));
            Reject("CONFLICT", () => Run("note_get", new { sourceId, id, offset, ifVersion = Key() }));
            changedVisibility = true;
            Reject("NOT_FOUND", () => Run("note_get", new { sourceId, id }));
            changedVisibility = false;
            Reject("TARGET_REQUIRED", () => Run("note_create", new { sourceId, folderId = nested.Id, title = "不可用" }));
            var update = (CloudMutation)Run("note_update", new { sourceId, id, ifVersion = version, patch = new { title = "徒步路线" } });
            check(update.Change.Baseline?.Title == "远足" && update.Version == version &&
                update.Change.Data.Notes == item.Body && update.Fields.SequenceEqual(["title"]) &&
                update.TargetLabel!.Contains("旅行") && sends == 0, "Notes title preview retains the complete body and destination");
            home = home with { Name = "目录已重命名" };
            Reject("CONFLICT", () => Result(update.Submit(default)));
            var stale = (CloudMutation)Run("note_delete", new { sourceId, id, ifVersion = version });
            version = Key();
            item = item with { Revision = version, Version = version };
            Reject("CONFLICT", () => Result(stale.Submit(default)));
            var revoked = (CloudMutation)Run("note_delete", new { sourceId, id, ifVersion = version });
            Reject("FORBIDDEN", () => Result(revoked.Submit(new CancellationToken(true))));
            check(sends == 0, "Folder changes, revised notes and revocation stop a prepared write");
            var original = item.Body;
            var watching = new NotesWindow(new NotesStore());
            watching.SetCloud(manager);
            wait(watching.BrowseCloudAsync(account));
            wait(watching.SelectCloudNoteAsync(id));
            var approved = (CloudMutation)Run("note_update", new { sourceId, id, ifVersion = version, patch = new { title = "新标题" } });
            var updated = Result(approved.Submit(default));
            check(sends == 1 && updated.Id == id && updated.Version == version && item.Body == original &&
                item.Title == "新标题", "Only the approved title changed, even for a long body ending in LF");
            check(watching.CloudTitle.Text == "新标题" && watching.CloudBody.Text.ReplaceLineEndings("\n") == original,
                "A confirmed automation update immediately refreshes a window browsing the same account");
            watching.CloudBody.AppendText("保留本机正在输入的文字");
            var deletion = (CloudMutation)Run("note_delete", new { sourceId, id, ifVersion = version });
            var deleted = Result(deletion.Submit(default));
            check(deletion.Change.Delete && item.Trash && deleted.Id == id && deleted.Version == null && sends == 2,
                "Delete is a confirmed move into Recently Deleted and does not return a writable version");
            check(watching.CloudBody.Text.EndsWith("保留本机正在输入的文字") && !watching.CanSubmit &&
                watching.CloudStatus.Text.Contains("原件已变化"),
                "A confirmed automation deletion cannot discard or overwrite a working desktop draft");
            watching.CloudBody.Text = original;
            watching.Close();
            var create = (CloudMutation)Run("note_create", new { sourceId, folderId = home.Id, title = "书单", body = "书名\r\n\r\n" });
            loseReply = true;
            Reject("NEEDS_REVIEW", () => Result(create.Submit(default)));
            Reject("IDEMPOTENCY_MISMATCH", () => Result(create.Submit(default)));
            check(sends == 3 && item.Folder == home.Id && item.Body == "书名\n\n" && !account.Writing,
                "An uncertain create is never replayed and preserves trailing blank lines");
            loseReply = false;
            var fresh = (CloudMutation)Run("note_create", new { sourceId, folderId = travel.Id, title = "清单" });
            var created = Result(fresh.Submit(default));
            check(created.Id == item.Id && created.Version == version && sends == 4 && fresh.Change.ExpectedRevision == 0,
                "Creation returns the actual service-confirmed local note ID");
            check(NotesCloudText.Problem("A", new string('a', 65532)) == null &&
                NotesCloudText.Problem("A", new string('a', 65533)) != null &&
                NotesCloudText.Problem("标题", new string('字', 22000)) != null, "The UTF-8 limit includes title and separators");
        }
        finally { fake.Query = null; }
    }
}
