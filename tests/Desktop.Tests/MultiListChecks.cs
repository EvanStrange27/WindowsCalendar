using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowsCalendar.Core;
using WindowsCalendar.Desktop;
using WindowsCalendar.OutlookTasks;
using WindowsCalendar.Storage;

internal static class MultiListChecks
{
    internal static void Run(string path, Action<bool, string> check)
    {
        var second = new TaskServer("two", "House");
        var hidden = new TaskServer("three", "Travel");
        var first = new TaskServer { Siblings = [second, hidden] };
        new TaskServer.TaskObject(first) { Subject = "first" }.Save();
        new TaskServer.TaskObject(hidden) { Subject = "private" }.Save();
        var saved = new SavedConnections(path);
        var book = new CalendarBook(false, new DateOnly(2031, 10, 1));
        using var owner = new AccountWorkspace(book, () => new WorkspaceStore(Path.Combine(path, "cache.sqlite")), saved);
        using var reader = new OutlookTaskReader(first.Connect);
        int batches = 0, clears = 0;
        OutlookWindow Picker()
        {
            var picker = new OutlookWindow(reader, (batch, track) =>
            {
                batches++;
                owner.ReadOutlook(batch, track);
            }, () => { clears++; owner.DetachOutlook(); }, saved);
            picker.Closed += (_, _) => owner.StopSharing(SourceKind.Outlook);
            return picker;
        }

        var view = Picker();
        check(!view.SelectAllFolders.IsEnabled, "No bulk action before discovering task lists");
        check(Pump(view.RestoreAsync()) == OutlookState.FoldersFound && view.Folders.Items.Count == 3,
            "Discover multiple Outlook folders without reading tasks");
        check(view.SelectAllFolders.IsChecked == true && view.Track.IsChecked == true && batches == 0 &&
            !saved.HasOutlook, "A new account stages all personal lists with local editing only");
        view.SelectAllFolders.ToggleSelection();
        var invalidations = clears;
        view.SelectAllFolders.ToggleSelection();
        check(view.SelectAllFolders.IsChecked == true && view.Folders.SelectedItems.Count == 3 &&
            view.NewList.SelectedIndex == 0 && clears == invalidations + 1 && batches == 0 && !saved.HasOutlook,
            "Select all lists with no implied default, read or saved connection");
        view.SelectAllFolders.ToggleSelection();
        check(view.SelectAllFolders.IsChecked == false && view.Folders.SelectedItems.Count == 0 &&
            !view.ReadButton.IsEnabled && clears == invalidations + 2, "Clear selected lists once");
        var content = (FrameworkElement)view.Content;
        var size = new Size(view.Width - 20, view.Height - 50);
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
        var boxes = WidgetChecks.Children(view.Folders).OfType<CheckBox>().ToArray();
        boxes[0].SetCurrentValue(CheckBox.IsCheckedProperty, true);
        boxes[1].SetCurrentValue(CheckBox.IsCheckedProperty, true);
        var target = (OutlookTaskFolder)view.Folders.Items[1];
        check(view.Folders.SelectedItems.Count == 2 && view.NewTaskTarget.Visibility == Visibility.Visible &&
            view.NewList.SelectedIndex == 0 && !saved.HasOutlook && batches == 0,
            "Checking a second actual row never silently sets a new-task target or reads either folder");
        void Read()
        {
            Click(view.ReadButton);
            WaitUntil(() => view.RefreshButton.IsEnabled);
        }
        Read();
        check(batches == 1 && book.Tasks.Single().Title == "first" && book.TaskLists.Count == 2 &&
            owner.Access.Available.Count == 0 && !owner.CanOpenTasks && saved.LoadOutlook()?.DefaultIdentity == null,
            "One memory snapshot includes empty selected lists and excludes hidden content");
        var lists = book.TaskLists.ToArray();
        view.Poll();
        WaitUntil(() => view.RefreshButton.IsEnabled);
        check(batches == 2 && book.TaskLists.Count == lists.Length &&
            lists.All(pair => book.TaskLists.GetValueOrDefault(pair.Key) == pair.Value) &&
            book.Tasks.Single().SourceId == lists.Single(p => p.Value == "Tasks").Key,
            "Read-only polls keep both list filter keys, including the empty list");
        view.Track.IsChecked = true;
        Read();
        check(owner.CanOpenTasks && owner.TaskSource == null && owner.Access.Available.Count == 2 &&
            !owner.Access.Available.Any(s => s.IsDefault), "Read multiple lists with no default");
        var noDefault = owner.OutlookEditor(reader, new OutlookSelection(
            view.Folders.SelectedItems.Cast<OutlookTaskFolder>().ToArray(), null), () => true, () => { });
        var choose = new AgendaWindow(noDefault, owner.Backup);
        choose.Open(new(NewTask: true));
        check(choose.NewTask.Visibility == Visibility.Visible && choose.Source.IsEnabled &&
            choose.Source.SelectedIndex == -1 && !choose.Fields.IsEnabled && !choose.Save.IsEnabled,
            "With no default the new task waits for a deliberate selection");
        choose.Source.SelectedItem = "House";
        check(choose.Fields.IsEnabled && choose.Save.IsEnabled && first.Added + second.Added == 0 &&
            noDefault.TaskList == null, "Choosing a new-task destination never assigns a default or sends a write");
        choose.Close();
        view.NewList.SelectedItem = target;
        check(!owner.CanOpenTasks && book.Tasks.Count == 0 && view.Track.IsChecked == true,
            "Default change requires a fresh read before opening an editor");
        Read();
        check(owner.TaskSource?.Identity == target.Identity &&
            saved.LoadOutlook() is { Track: true, Additional: [var id] } pref && id == target.Identity &&
            pref.DefaultIdentity == id && owner.Access.Available.Single(s => s.IsDefault).Name == "House",
            "Remember an explicit secondary default and the complete verified scope");

        var original = book.Tasks.Single();
        var source = original.SourceId!;
        view.EditorRequested += (channel, selection, request) =>
        {
            var session = owner.OutlookEditor(channel, selection, () => true, () => { });
            var editor = new AgendaWindow(session, owner.Backup);
            editor.Open(request);
            check(editor.Source.IsEnabled && editor.Source.SelectedItem as string == "House" && second.Added == 0,
                "New-task form starts with the chosen default");
            editor.Subject.Text = "second";
            Click(editor.Save);
            WaitUntil(() => !editor.Busy && editor.Delivery.IsCompleted);
            check(second.Added == 1 && second.Item?.Subject == "second" && first.Added == 0 &&
                book.Tasks.Count == 2 && owner.TaskToggleTargets().Count == 2, "Add only to the chosen list");
            editor.Open(new(original.Id));
            check(editor.Source.IsEnabled && editor.Source.SelectedItem as string == "Tasks",
                "A task defaults to its original list and can move to another verified folder");
            editor.Subject.Text = "revised first";
            editor.Done.IsChecked = true;
            Click(editor.Save);
            WaitUntil(() => !editor.Busy && editor.Delivery.IsCompleted);
            check(first.Item is { Subject: "revised first", Complete: true } && first.Saves == 2 &&
                second.Item is { Subject: "second", Complete: false } && second.Saves == 1 &&
                book.Tasks.Single(t => t.Id == original.Id).Completed, "Complete and edit only on the original list");
            first.Item!.Subject = "remote first";
            second.Item!.Subject = "remote second";
            Click(editor.Reload);
            WaitUntil(() => !editor.Busy && editor.Delivery.IsCompleted);
            check(book.Tasks.Count == 2 && book.Tasks.All(t => t.Title.StartsWith("remote ")) &&
                book.Tasks.Any(t => t.Id == original.Id), "Refresh both selected folders while preserving local ids");
            editor.Close();
        };
        check(view.TryOpenEditor(new(NewTask: true)), "Forward the verified selection to the editor");
        var state = new PanelState();
        var card = new TaskCard(book, state, () => { }, owner);
        check(card.Filter.Visibility == Visibility.Visible &&
            !WidgetChecks.Children(card.Rows).OfType<TextBlock>().Any(b => b.Text == "House"),
            "Compact cards keep the list filter without a per-item source label");
        state.TaskSize = TaskCardSize.Long;
        card.Render();
        check(WidgetChecks.Children(card.Rows).OfType<TextBlock>().Any(b => b.Text == "House") ||
            card.Rows.Children.OfType<DockPanel>().Single().Children.OfType<StackPanel>().Single()
                .Children.OfType<Button>().Any(b => b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == "House")),
            "List size places the actual folder below the title");
        state.Privacy = true;
        card.Render();
        check(card.Filter.Visibility == Visibility.Collapsed && card.Filter.Content == null,
            "Private mode hides selected list names");
        first.Item!.Subject = "scoped";
        second.Item!.Subject = "wait for poll";
        Pump(view.UseVerified(async (channel, selection, token) =>
        {
            var limited = owner.OutlookEditor(channel, selection, () => true, () => { }, source);
            check(limited.TaskLists is [var only] && only == source && limited.TaskList == null,
                "An automation refresh sees only its selected non-default list");
            await limited.RefreshAsync(token, retainSnapshot: true);
        }));
        check(book.Tasks.Single(t => t.Id == original.Id).Title == "scoped" &&
            book.Tasks.All(t => t.Title != "wait for poll"), "Restricted refresh leaves the other list untouched");
        view.Poll();
        WaitUntil(() => view.RefreshButton.IsEnabled);
        check(book.Tasks.Any(t => t.Title == "wait for poll") && batches == 5 && view.Watch.IsChecked == true,
            "One poll publishes one complete batch");
        view.Close();

        first.Siblings = [hidden, second];
        view = Picker();
        check(Pump(view.RestoreAsync()) == OutlookState.TasksFound && view.Folders.SelectedItems.Count == 2 &&
            view.NewList.SelectedItem is OutlookTaskFolder chosen && chosen.Identity == target.Identity &&
            view.Watch.IsChecked == true && book.Tasks.Any(t => t.Id == original.Id),
            "Restore all selected lists, the original default and polling after reordering");
        first.Siblings = [hidden, new TaskServer("replacement", "House")];
        view.Poll();
        WaitUntil(() => view.RefreshButton.IsEnabled);
        view.Poll();
        WaitUntil(() => view.RefreshButton.IsEnabled);
        check(batches == 6 && !owner.CanOpenTasks && book.Tasks.Count == 0 && view.Watch.Visibility == Visibility.Collapsed &&
            saved.LoadOutlook()?.DefaultIdentity == target.Identity,
            "Second-list failure revokes the whole batch and preserves the saved selection");
        check(Pump(view.RestoreAsync()) == OutlookState.FolderChanged && !view.ReadButton.IsEnabled && batches == 6,
            "Reject a same-name replacement instead of reducing the selection");
        first.Siblings = [second, hidden];
        Pump(view.RestoreAsync());
        view.NewList.SelectedIndex = 0;
        check(saved.LoadOutlook()?.DefaultIdentity == null && !owner.CanOpenTasks,
            "Clearing the default revokes it immediately");
        view.Close();
        view = Picker();
        Pump(view.RestoreAsync());
        check(saved.LoadOutlook() is { DefaultIdentity: null, Track: true, Additional.Length: 1 } &&
            owner.TaskSource == null && owner.CanOpenTasks, "Retain no-default selection without another manual read");
        view.NewList.SelectedItem = view.Folders.Items[1];
        check(saved.LoadOutlook()?.DefaultIdentity == null, "Never persist a new default before reading");
        Read();
        view.Folders.SelectedItems.Remove(view.Folders.Items[1]);
        check(saved.LoadOutlook() is { Track: true, Additional.Length: 0, DefaultIdentity: null } &&
            !owner.CanOpenTasks && view.NewList.SelectedIndex == 0, "Deselecting the default cannot promote the remaining list");
        view.Close();
        view = Picker();
        Pump(view.RestoreAsync());
        check(owner.CanOpenTasks && owner.TaskSource == null && book.Tasks.Single().Id == original.Id &&
            view.NewTaskTarget.Visibility == Visibility.Visible && view.NewList.SelectedIndex == 0 &&
            view.Folders.SelectedItems.Count == 1,
            "Restart without re-reading an unchecked list or hiding the sole remaining default picker");
        view.NewList.SelectedItem = view.Folders.Items[0];
        Read();
        check(owner.TaskSource?.Identity == first.Selection.Identity &&
            saved.LoadOutlook() == new SavedOutlook(first.Selection.Identity, true),
            "Reconfirm the only list to recover single-list new-task behavior");
        view.Folders.SelectedItems.Add(view.Folders.Items[1]);
        check(view.NewList.SelectedItem == view.Folders.Items[0] && view.Track.IsChecked == false &&
            saved.LoadOutlook() == new SavedOutlook(first.Selection.Identity, true),
            "A pending extension retains a verified default without tracking any new list");
        var reads = batches;
        check(view.SelectAllFolders.IsChecked == null, "Restored partial list selection");
        view.SelectAllFolders.ToggleSelection();
        check(view.Folders.SelectedItems.Count == 3 && view.NewList.SelectedItem == view.Folders.Items[0] &&
            batches == reads && saved.LoadOutlook() == new SavedOutlook(first.Selection.Identity, true),
            "Bulk extension preserves the verified default and does not persist new lists");
        view.Close();
        view = Picker();
        Pump(view.RestoreAsync());
        view.NewList.SelectedIndex = 0;
        view.Close();
        view = Picker();
        Pump(view.RestoreAsync());
        check(owner.TaskSource == null && owner.CanOpenTasks && view.NewList.SelectedIndex == 0,
            "An explicit single-list no-default differs from a legacy connection");
        view.SelectAllFolders.ToggleSelection();
        view.SelectAllFolders.ToggleSelection();
        check(!view.ReadButton.IsEnabled && !owner.CanOpenTasks && !saved.HasOutlook &&
            view.NewTaskTarget.Visibility == Visibility.Collapsed,
            "Unchecking the last list clears the panel, editor and stored selection");
        view.Close();
        view = Picker();
        check(Pump(view.RestoreAsync()) == OutlookState.FoldersFound && !saved.HasOutlook &&
            first.Saves == 2 && second.Saves == 1 && hidden.Saves == 1,
            "After clearing the last list, restart discovers folders only and never modifies items");
        first.Siblings = [second, new TaskServer("other-house", "House")];
        Pump(view.RestoreAsync());
        check(view.Folders.SelectedItems.Count == 1 && view.Folders.SelectedItem == view.Folders.Items[0] &&
            view.SelectAllFolders.IsChecked == true && view.NewList.SelectedIndex == 0 && !saved.HasOutlook,
            "Bulk selection skips ambiguous task lists without confirming the sole remaining target");
        view.Close();
        foreach (var invalid in new[] { new SavedOutlook("one", false, ["one"]),
            new SavedOutlook("one", true, ["two"], "other") })
        {
            try { saved.SaveOutlook(invalid); throw new InvalidOperationException("Accepted malformed list selection"); }
            catch (InvalidDataException) { check(!saved.HasOutlook, "Reject repeated and missing Outlook targets"); }
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static T Pump<T>(Task<T> request)
    {
        WaitUntil(() => request.IsCompleted);
        return request.GetAwaiter().GetResult();
    }
    private static void Pump(Task request)
    {
        WaitUntil(() => request.IsCompleted);
        request.GetAwaiter().GetResult();
    }
    private static void WaitUntil(Func<bool> ready)
    {
        var limit = DateTime.UtcNow.AddSeconds(6);
        while (!ready() && DateTime.UtcNow < limit)
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        if (!ready()) throw new TimeoutException("Outlook multi-list test did not complete");
    }
}
