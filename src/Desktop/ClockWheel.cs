using System.Globalization;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using WindowsCalendar.Desktop.Widgets;

namespace WindowsCalendar.Desktop;

// Keep the text field as the keyboard-accessible control. The two independent
// wheels are for direct selection, so rolling minutes through zero never changes
// the date or hour. Keyboard nudges still apply a duration to the actual time.
internal sealed class ClockWheel : Grid
{
    private const int Step = 34;
    private readonly Popup popup;
    private readonly TextBlock[][] labels = [new TextBlock[5], new TextBlock[5]];
    private readonly Action<TimeOnly> apply;
    private TimeOnly clock;
    internal bool Open => popup.IsOpen;

    internal ClockWheel(Action<TimeOnly> apply)
    {
        this.apply = apply;
        Width = 184;
        Height = 212;
        System.Windows.Documents.TextElement.SetFontFamily(this, WidgetFonts.Text);
        Children.Add(new Border
        {
            Background = Brushes.White, CornerRadius = new(20), Margin = new(12),
            BorderBrush = Palette.Color("#20222233"), BorderThickness = new(1),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = .18 }
        });
        Children.Add(new Border
        {
            Background = Palette.Color("#EFEFF4"), CornerRadius = new(10), Height = Step,
            Margin = new(21, 0, 21, 0), VerticalAlignment = VerticalAlignment.Center
        });
        Children.Add(new TextBlock
        {
            Foreground = Brushes.Black, Text = ":", FontSize = 20, FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        });
        var wheels = new UniformGrid { Columns = 2, Margin = new(22, 21, 22, 21) };
        Children.Add(wheels);
        for (int index = 0; index < 2; index++) wheels.Children.Add(Column(index));
        popup = new Popup
        {
            Placement = PlacementMode.Bottom, AllowsTransparency = true, Child = this,
            HorizontalOffset = -56, StaysOpen = false, Focusable = false,
            PopupAnimation = SystemParameters.ClientAreaAnimation ? PopupAnimation.Fade : PopupAnimation.None
        };
        Reset(TimeOnly.MinValue);
    }

    internal void Bind(TextBox field, Window owner, ScrollViewer scroll)
    {
        owner.Deactivated += (_, _) => Dismiss();
        owner.LocationChanged += (_, _) => Dismiss();
        scroll.ScrollChanged += (_, e) => { if (e.VerticalChange != 0) Dismiss(); };
        bool pick = false;
        Point down = default;
        // Opening a StaysOpen=false popup on mouse-down makes WPF consume the
        // very same release as an outside click. Wait for TextBox to release capture.
        field.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            pick = e.ChangedButton == MouseButton.Left && e.ClickCount == 1 && !field.IsReadOnly && field.IsEnabled;
            down = e.GetPosition(field);
        }), true);
        field.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!pick || e.ChangedButton != MouseButton.Left) return;
            pick = false;
            if ((down - e.GetPosition(field)).Length > SystemParameters.MinimumHorizontalDragDistance) return;
            field.Dispatcher.BeginInvoke(() =>
            {
                if (!field.IsVisible || !field.IsKeyboardFocused || !field.IsEnabled || field.IsReadOnly ||
                    !TimeOnly.TryParseExact(field.Text.Trim().Replace('：', ':'), ["HH:mm", "H:mm", "HHmm", "Hmm"],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return;
                field.SelectAll();
                Reset(time);
                popup.PlacementTarget = field;
                popup.IsOpen = true;
            }, System.Windows.Threading.DispatcherPriority.Input);
        }), true);
        field.LostKeyboardFocus += (_, _) => Dismiss();
        field.IsVisibleChanged += (_, _) => { if (!field.IsVisible) Dismiss(); };
        field.PreviewKeyDown += (_, e) =>
        {
            if (Dismiss() && e.Key is Key.Enter or Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
                e.Handled = true;
        };
    }

    internal bool Dismiss()
    {
        if (!Open) return false;
        popup.IsOpen = false;
        popup.PlacementTarget = null;
        return true;
    }

    internal void Reset(TimeOnly value)
    {
        clock = value;
        Render(0, 0);
        Render(1, 0);
    }

    internal void Advance(int index, int change)
    {
        if (change == 0) return;
        clock = index == 0 ? new(Wrap(clock.Hour + change, 24), clock.Minute) :
            new(clock.Hour, Wrap(clock.Minute + change, 60));
        Render(index, Math.Sign(change));
        apply(clock);
    }

    private static int Wrap(int value, int limit) => (value % limit + limit) % limit;

    private void Render(int index, int motion)
    {
        for (int row = 0; row < 5; row++)
        {
            int value = index == 0 ? Wrap(clock.Hour + row - 2, 24) : Wrap(clock.Minute + row - 2, 60);
            var label = labels[index][row];
            label.Text = value.ToString("00", CultureInfo.InvariantCulture);
            if (motion == 0 || !IsVisible || !SystemParameters.ClientAreaAnimation) continue;
            var offset = new TranslateTransform();
            label.RenderTransform = offset;
            offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12 * motion, 0, TimeSpan.FromMilliseconds(95))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    private UniformGrid Column(int index)
    {
        var column = new UniformGrid { Rows = 5, Background = Brushes.Transparent, Cursor = Cursors.Hand, ClipToBounds = true };
        AutomationProperties.SetName(column, index == 0 ? "小时" : "分钟");
        for (int row = 0; row < 5; row++)
        {
            var distance = Math.Abs(row - 2);
            var label = labels[index][row] = new TextBlock
            {
                TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Palette.Color(distance == 0 ? "#111113" : distance == 1 ? "#73737B" : "#BEBEC5"),
                FontSize = 21 - 2 * distance, FontWeight = row == 2 ? FontWeights.Medium : FontWeights.Normal
            };
            column.Children.Add(label);
        }
        int delta = 0, last = 0;
        double start = 0;
        bool moved = false;
        column.MouseWheel += (_, e) =>
        {
            e.Handled = true;
            delta += e.Delta;
            Advance(index, -delta / Mouse.MouseWheelDeltaForOneLine);
            delta %= Mouse.MouseWheelDeltaForOneLine;
        };
        column.MouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(column).Y;
            last = 0;
            moved = false;
            column.CaptureMouse();
            e.Handled = true;
        };
        column.MouseMove += (_, e) =>
        {
            if (!column.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
            double diff = start - e.GetPosition(column).Y;
            if (Math.Abs(diff) > SystemParameters.MinimumVerticalDragDistance) moved = true;
            int count = (int)Math.Round(diff / Step);
            Advance(index, count - last);
            last = count;
        };
        column.MouseLeftButtonUp += (_, e) =>
        {
            if (!column.IsMouseCaptured) return;
            column.ReleaseMouseCapture();
            e.Handled = true;
            if (moved) return;
            int change = Math.Clamp((int)(e.GetPosition(column).Y / Step), 0, 4) - 2;
            if (change == 0) Dismiss();
            else Advance(index, change);
        };
        return column;
    }
}
