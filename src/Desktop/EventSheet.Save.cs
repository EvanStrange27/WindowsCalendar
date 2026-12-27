using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

internal partial class EventSheet
{
    private bool suspended;
    private void Notice(string text, bool error = true)
    {
        Message.Text = text;
        Message.Foreground = (System.Windows.Media.Brush)FindResource(error ? "CalendarAction" : "MacMuted");
        Banner.Visibility = Visible(text.Length > 0);
    }

    private void Done()
    {
        closing = true;
        draftTimer.Stop();
        Close();
    }

    private bool ClearDraft()
    {
        draftTimer.Stop();
        if (!draftSaved || session == null) return true;
        try
        {
            if (session.Queue.Drafts.Any(d => d.ItemId == original.ItemId && d.RequestId == original.RequestId))
                session.Queue.DiscardDraft(original.ItemId);
            draftSaved = false;
            return true;
        }
        catch (Exception e) when (App.IsStorageError(e))
        {
            Notice("清除草稿失败，请检查本机数据目录。");
            return false;
        }
    }

    internal bool FlushDraft()
    {
        draftTimer.Stop();
        if (session == null || !Dirty || closing) return true;
        if (Busy || series) return false;
        try
        {
            var change = Build();
            if (change.WholeSeries) return false;
            session.Queue.SaveDraft(change);
            draftSaved = true;
            return true;
        }
        catch (Exception e) when (e is FormatException or ChangeRejected or ArgumentException) { return false; }
        catch (Exception e) when (App.IsStorageError(e))
        {
            Notice("本机草稿无法保存，请检查磁盘空间。");
            return false;
        }
    }

    internal void Suspend(bool value)
    {
        suspended = value;
        if (value)
        {
            preview?.Close();
            FlushDraft();
            if (IsVisible) WindowState = WindowState.Minimized;
        }
        Shell.Visibility = value ? Visibility.Hidden : Visibility.Visible;
    }

    internal void FinishExit()
    {
        closing = true;
        draftTimer.Stop();
    }

    internal bool CanExit()
    {
        if (Busy) return false;
        if (suspended) return FlushDraft();
        return KeepOrDiscard();
    }

    private bool KeepOrDiscard()
    {
        if (!Dirty) return true;
        if (!FlushDraft()) return DiscardChanges();
        var answer = MessageBox.Show(this, "是否将这些修改作为本机草稿保留？\n选择“否”会放弃此次编辑。", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.No) return ClearDraft();
        try { Backup?.Invoke(); return true; }
        catch (Exception) { Notice("未能备份本机草稿，请稍后重试。"); return false; }
    }

    private bool DiscardChanges() => !Dirty ||
        MessageBox.Show(this, "要放弃尚未保存的修改吗？", Title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes && ClearDraft();

    private void BeforeClose(object? sender, CancelEventArgs e)
    {
        if (closing) return;
        if (Busy || suspended && Dirty || !KeepOrDiscard()) { e.Cancel = true; return; }
        closing = true;
    }

    private void Cancel()
    {
        if (Busy || suspended) return;
        if (settled) { Done(); return; }
        if (editing && !New)
        {
            if (DiscardChanges()) { Notice(""); ShowForm(false); }
        }
        else Close();
    }

    private void SwitchToReminder()
    {
        if (!New || Busy || suspended || !ReminderAvailable || StartDay.SelectedDate == null) return;
        if (AllDay.IsChecked != true && !Clock(StartClock.Text, out _)) { Notice("请先检查开始时间。"); return; }
        if (!ReminderNotesAvailable && Notes.Text.Length != 0)
        {
            Notice("Outlook 待办不支持接收备注。请先另存或清空备注，再切换到提醒事项。");
            return;
        }
        if (Location.Text.Length + Url.Text.Length != 0 || Offset(First) != null || Offset(Travel) != null || repeat.Value != null)
        {
            if (MessageBox.Show(this, "将标题、开始日期、时间和备注带到提醒事项？其他日程选项不会带入。", "新建提醒事项",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        }
        if (!ClearDraft()) return;
        RequestedReminder = new(Subject.Text, Notes.Text, StartDay.SelectedDate.Value,
            AllDay.IsChecked != true && Clock(StartClock.Text, out var clock) ? clock : null);
        Done();
    }

    private bool Confirm(ItemChange change)
    {
        if (Approve != null) return Approve(change);
        if (session!.Local && !change.Delete) return true;
        if (session.Local)
            return MessageBox.Show(this, LocalSeries ? $"删除「{change.Data.Title}」的整个系列？" : $"删除「{change.Data.Title}」？", "删除日程", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        string name = session.Name(change.Data.SourceId);
        if (change.MoveTo is { } to) name += "  →  " + session.Name(to);
        var dialog = new ConfirmWindow(session.Provider, name, change) { Owner = this };
        preview = dialog;
        try { return dialog.ShowDialog() == true; }
        finally { preview = null; }
    }

    internal async Task CommitAsync(bool delete)
    {
        if (Busy || suspended || closing || !delete && !Save.IsEnabled || delete && Dirty) return;
        if (delete && isSubscription)
        {
            if (Unsubscribe != null && MessageBox.Show(this, $"从本机移除「{appointment!.SourceName}」的订阅？原日历不受影响。",
                "取消订阅此日历", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                try { Unsubscribe(appointment.SourceId); Done(); }
                catch (Exception) { Notice("订阅暂时无法移除。请在设置中核对订阅状态后重试。"); }
            }
            return;
        }
        if (session == null || !canEdit || delete && (New || !session.Local && !session.Deletable.Contains(original.Data.SourceId)))
            return;
        draftTimer.Stop();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Interaction, lifetime.Token);
        var ct = stop.Token;
        bool journaled = false;
        try
        {
            var change = delete ? original with { Delete = true, StrictVersion = true } : Build();
            if (!New && session.Queue.Item(change.ItemId)?.Revision != original.ExpectedRevision)
            {
                FlushDraft();
                Notice("日程已在别处更改。请重新打开后核对草稿。");
                return;
            }
            if (!session.CanEdit(change)) throw new ChangeRejected("FORBIDDEN");
            if (!change.Delete && change.MoveTo == null && change.Data == change.Baseline)
            { if (ClearDraft()) Done(); return; }
            if (!Confirm(change) || closing || suspended) { FlushDraft(); return; }
            if ((delete || change.WholeSeries) && !ClearDraft()) return;
            Busy = true;
            Scroll.IsEnabled = Bar.IsEnabled = false;
            if (delete && WaitForUndo != null)
            {
                Notice("等待撤销…", false);
                if (!await WaitForUndo("删除日程 · " + change.Data.Title, ct)) { Notice("已撤销删除。", false); return; }
            }
            ct.ThrowIfCancellationRequested();
            Notice("正在保存并核对…", false);
            Operation result;
            if (!session.Local && change.WholeSeries) result = await session.ChangeSeriesAsync(change, ct);
            else if (!session.Local && delete) result = await session.DeleteVerifiedAsync(change, ct);
            else
            {
                var operation = session.Apply(change, DateTimeOffset.UtcNow);
                journaled = true;
                result = session.Local ? operation : await session.DeliverAsync(operation, ct);
            }
            journaled = true;
            if (result.State == DispatchState.Confirmed || session.Local)
            {
                bool refresh = !session.Local && (change.WholeSeries || change.Data.Options?.Repeat != null);
                initial = FormState();
                draftSaved = false;
                try
                {
                    Backup?.Invoke();
                    if (refresh) await session.RefreshAsync(ct, retainSnapshot: true);
                }
                catch (Exception)
                {
                    SavedNotice("写入已确认。本机备份或刷新未完成，请稍后重新读取。");
                    return;
                }
                if (change.MoveTo != null && session.Queue.Drafts.Any(d => d.ItemId == change.ItemId))
                { SavedNotice("已移动。其余修改已保留在目标日历的本机草稿中。"); return; }
                Done();
                return;
            }
            if (change.WholeSeries && result.State is DispatchState.Failed or DispatchState.Conflict)
            {
                Notice(change.MoveTo != null ? "系列未移动。请核对两边的日历权限及尚未保存的系列更改。" :
                    remote?.HasExceptions == true ? "规则可能排除了已改期或取消的日期，或原件已变化。请保留这些日期并核对后再保存。" :
                    "系列未保存。请检查开始日期和规则，或重新读取并核对原件。");
                return;
            }
            SavedNotice(result.State switch
            {
                DispatchState.Conflict => "原件已变化或权限不足，请在日历连接中重新读取并核对。",
                DispatchState.Failed => "未能提交。请核对来源和可用权限。",
                DispatchState.Queued => "已保存在本机，尚未发出。请在日程与草稿窗口中继续。",
                _ => "结果待核对。请重新读取原日历，不要重复提交。"
            });
        }
        catch (OperationCanceledException) when (!journaled) { Notice("已取消。", false); }
        catch (FormatException e) { Notice(e.Message); }
        catch (ArgumentOutOfRangeException) { Notice("日期超出支持范围。"); }
        catch (ChangeRejected ex)
        {
            if (journaled) SavedNotice("结果待核对。请先重新读取日历。");
            else Notice(ex.Code switch
            {
                "CONFLICT" => "原件已变化，或同一日程还有草稿和待处理操作。请先核对。",
                "INVALID_INPUT" => "请检查标题、日期、地点和备注长度。",
                "TARGET_REQUIRED" => "请选择可写的目标日历。",
                _ => "当前无法写入，请核对日历连接和权限。"
            });
        }
        catch (Exception)
        {
            if (journaled || session.Queue.Find(original.RequestId) != null) SavedNotice("结果待核对，请先重新读取日历。");
            else Notice("未能保存，请检查本机存储和连接。");
        }
        finally
        {
            if (!closing)
            {
                Bar.IsEnabled = true;
                Scroll.IsEnabled = !settled;
            }
            Busy = false;
        }
    }

    private bool settled;
    private void SavedNotice(string text)
    {
        settled = true;
        initial = FormState();
        draftSaved = false;
        Save.Visibility = Reminder.Visibility = Edit.Visibility = Visibility.Collapsed;
        Save.IsEnabled = false;
        Notice(text);
    }
}
