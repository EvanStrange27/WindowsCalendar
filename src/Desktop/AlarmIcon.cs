using System.Windows.Controls;
using System.Windows.Media;

namespace WindowsCalendar.Desktop;

// The icon font on older Windows builds has no matching ringing alarm.
internal sealed class AlarmIcon : Control
{
    private static readonly Geometry Shape = Create();

    private static Geometry Create()
    {
        var lines = Geometry.Parse("M12,6.2 A6.6,6.6 0 1 1 11.99,6.2 M12,9 L12,13 9,13 " +
            "M5.6,7.1 L8.3,4.6 M15.7,4.6 L18.4,7.1 M8,18 L6.9,20 M16,18 L17.1,20 " +
            "M3.3,9 Q1.2,12.5 3.3,16 M20.7,9 Q22.8,12.5 20.7,16");
        lines.Freeze();
        return lines;
    }

    public AlarmIcon()
    {
        Width = Height = 24;
        Focusable = false;
        VerticalAlignment = VerticalAlignment.Center;
    }

    protected override void OnRender(DrawingContext context)
    {
        var size = Math.Min(ActualHeight, ActualWidth);
        var pen = new Pen(Foreground, size <= 18 ? 1.85 : 1.55)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        context.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        context.PushTransform(new ScaleTransform(size / 24, size / 24));
        context.DrawGeometry(null, pen, Shape);
        context.Pop();
        context.Pop();
    }
}
