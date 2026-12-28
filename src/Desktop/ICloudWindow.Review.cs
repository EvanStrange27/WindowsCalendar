using System.Threading.Tasks;
using System.Windows.Threading;

namespace WindowsCalendar.Desktop;

internal partial class ICloudWindow
{
    // One read covers all pending receipts in the applied selection. The regular
    // two-minute refresh takes over once the fast checks have backed off.
    private readonly DispatcherTimer review = new(DispatcherPriority.Background);
    private HashSet<Guid> waiting = [];
    private int round;
    private bool readingReceipts;
    internal Func<bool>? WaitingForCalendar { get; init; }
    internal bool ReviewScheduled => review.IsEnabled;
    internal TimeSpan ReviewInterval => review.Interval;

    private bool CanReadSelection => (!editing || WaitingForCalendar?.Invoke() == true) &&
        Proceed.IsEnabled && !lifetime.IsCancellationRequested && DateTimeOffset.UtcNow >= retryAfter &&
        !DefaultBook.IsDropDownOpen && !Accounts.IsDropDownOpen;

    internal void TrackReceipts(IEnumerable<Guid> requests)
    {
        var next = requests.ToHashSet();
        if (next.Count == 0 || next.Any(id => !waiting.Contains(id)))
        {
            review.Stop();
            round = 0;
        }
        waiting = next;
        ScheduleReview();
    }

    private void ScheduleReview()
    {
        if (readingReceipts || waiting.Count == 0 || review.IsEnabled || lifetime.IsCancellationRequested ||
            round >= 5 && poll.IsEnabled ||
            trackingPending || Track.IsChecked != true || Watch.Visibility != Visibility.Visible ||
            Credentials.Visibility == Visibility.Visible || Choices.Visibility != Visibility.Visible) return;
        var delay = TimeSpan.FromSeconds(round switch { 0 => 2, 1 => 5, 2 => 15, 3 => 30, 4 => 60, _ => 120 });
        review.Interval = delay;
        review.Start();
    }

    internal async Task ReviewDueAsync()
    {
        if (!review.IsEnabled || readingReceipts) return;
        review.Stop();
        if (waiting.Count == 0 || trackingPending || Track.IsChecked != true ||
            Credentials.Visibility == Visibility.Visible || Choices.Visibility != Visibility.Visible ||
            Watch.Visibility != Visibility.Visible) return;
        if (!CanReadSelection) { ScheduleReview(); return; }
        readingReceipts = true;
        if (round < 5) round++;
        try
        {
            // No credential submission, new selection or write retry. The same
            // read also validates the identity and permissions after a reconnect.
            await RunAsync(restore: false, background: true);
        }
        finally
        {
            readingReceipts = false;
            ScheduleReview();
        }
    }
}
