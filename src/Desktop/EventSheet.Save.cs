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
        var ct = Interaction;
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
            ct.ThrowIfCancellationRequested();
            if ((delete || change.WholeSeries) && !ClearDraft()) return;
            Busy = true;
            var operation = session.Stage(change, DateTimeOffset.UtcNow);
            initial = FormState();
            draftSaved = false;
            Done();
            if (session.Local)
            {
                Backup?.Invoke();
                if (delete && WaitForUndo != null && !await WaitForUndo("", ct) && !ct.IsCancellationRequested)
                    session.Undo(change.RequestId, DateTimeOffset.UtcNow);
            }
            else await session.Schedule(operation);
        }
        catch (OperationCanceledException) { }
        catch (FormatException e) { Notice(e.Message); }
        catch (ArgumentOutOfRangeException) { Notice("日期超出支持范围。"); }
        catch (ChangeRejected ex)
        {
            if (!closing) Notice(ex.Code switch
            {
                "CONFLICT" => "原件已变化，或同一日程还有草稿和待处理操作。请先核对。",
                "INVALID_INPUT" => "请检查标题、日期、地点和备注长度。",
                "TARGET_REQUIRED" => "请选择可写的目标日历。",
                _ => "当前无法写入，请核对日历连接和权限。"
            });
        }
        catch (Exception)
        {
            if (!closing) Notice("未能保存，请检查本机存储和连接。");
        }
        finally { Busy = false; }
    }
}
