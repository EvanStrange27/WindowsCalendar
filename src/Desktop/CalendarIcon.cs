using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WindowsCalendar.Desktop;

internal static class CalendarIcon
{
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

    internal static string FileName(DateOnly date) => $"{(int)date.DayOfWeek}-{date.Day:D2}.ico";

    internal static BitmapSource Draw(DateOnly date, int size, FullApp app = FullApp.Calendar)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(size / 100d, size / 100d));
            var tile = Geometry.Parse("M 50,0.5 L 67,0.5 C 91,0.5 99.5,9 99.5,33 L 99.5,67 " +
                "C 99.5,91 91,99.5 67,99.5 L 33,99.5 C 9,99.5 0.5,91 0.5,67 L 0.5,33 " +
                "C 0.5,9 9,0.5 33,0.5 Z");
            bool small = size <= 32;
            var paper = new LinearGradientBrush(Colors.White, Color.FromRgb(236, 238, 236), 90);
            paper.GradientStops.Add(new(Color.FromRgb(251, 252, 250), .54));
            dc.DrawGeometry(paper, new Pen(Brushes.White, .85), tile);
            dc.PushClip(tile);
            if (app == FullApp.Calendar)
            {
                var weekday = "周" + "日一二三四五六"[(int)date.DayOfWeek];
                if (size < 24)
                    dc.DrawRoundedRectangle(Brushes.Tomato, null, new Rect(23, 11, 54, 9), 4, 4);
                else
                    DrawText(weekday, "Microsoft YaHei UI", small ? FontWeights.Bold : FontWeights.Medium,
                        Color.FromRgb(255, 58, 54), small ? 19 : 23, small ? 22 : 17);
                DrawText(date.Day.ToString(CultureInfo.InvariantCulture), "Segoe UI Variable Display, Segoe UI",
                    small ? FontWeights.SemiBold : FontWeights.Normal, Color.FromRgb(10, 11, 10),
                    61, small ? 54 : 45, true);
            }
            else if (app == FullApp.Notes)
            {
                dc.DrawRectangle(new LinearGradientBrush(Colors.Gold, Colors.Orange, 90), null, new Rect(0, 0, 100, 26));
                for (int i = 4; i < 100; i += 6) dc.DrawEllipse(Brushes.Silver, null, new Point(i, 29), 1.2, 1.2);
                foreach (int y in new[] { 49, 75 }) Rule(13, y);
            }
            else
            {
                Brush[] colors = [Brushes.DeepSkyBlue, Brushes.Red, Brushes.DarkOrange];
                for (int i = 0; i < colors.Length; i++)
                {
                    var center = new Point(20, 25 + i * 25);
                    dc.DrawEllipse(null, new Pen(colors[i], 4.6), center, 7, 7);
                    Rule(36, center.Y);
                }
            }
            dc.Pop();
            dc.Pop();

            void Rule(double from, double y) => dc.DrawRoundedRectangle(Brushes.Silver, null,
                new Rect(from, y - 1, 88 - from, small ? 4 : 2), 1, 1);

            void DrawText(string text, string family, FontWeight weight, Color color, double y, double height, bool number = false)
            {
                var face = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
                var ink = new SolidColorBrush(color);
                var shape = new FormattedText(text, Chinese, FlowDirection.LeftToRight, face, 100, ink, 1)
                    .BuildGeometry(new Point(0, 0));
                var bounds = shape.Bounds;
                double sy = height / bounds.Height;
                double sx = number && text.Length == 2 ? (small ? 77 : 66) / bounds.Width : sy;
                shape.Transform = new MatrixTransform(sx, 0, 0, sy,
                    50 - sx * (bounds.Left + bounds.Width / 2), y - sy * (bounds.Top + bounds.Height / 2));
                if (!small && number)
                {
                    // Several translucent outlines soften the shadow without a bitmap filter at low DPI.
                    dc.PushTransform(new TranslateTransform(0, 2.4));
                    foreach (double radius in new[] { 7d, 4, 2 })
                    {
                        var shade = new SolidColorBrush(Color.FromArgb(6, 0, 0, 0));
                        dc.DrawGeometry(shade, new Pen(shade, radius) { LineJoin = PenLineJoin.Round }, shape);
                    }
                    dc.Pop();
                }
                dc.DrawGeometry(ink, null, shape);
            }
        }
        var image = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    // Each ICO frame is drawn at its target DPI, with slightly heavier text at taskbar sizes.
    internal static byte[] Encode(DateOnly day, FullApp app = FullApp.Calendar)
    {
        using var result = new MemoryStream();
        using var writer = new BinaryWriter(result);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)Sizes.Length);
        int offset = 6 + 16 * Sizes.Length;
        foreach (int size in Sizes)
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(Draw(day, size, app)));
            using var frame = new MemoryStream();
            png.Save(frame);
            writer.Write((byte)(size % 256));
            writer.Write((byte)(size % 256));
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write((int)frame.Length);
            writer.Write(offset);
            long next = result.Position;
            result.Position = offset;
            frame.WriteTo(result);
            offset += (int)frame.Length;
            result.Position = next;
        }
        return result.ToArray();
    }

    // Use a stable relaunch resource for pinned apps, plus a bounded set of weekday/day
    // combinations for Explorer, which caches icons by path even after SHChangeNotify.
    internal static string Save(string directory, DateOnly day)
    {
        string folder = Path.Combine(directory, "Icons", "Calendar");
        Directory.CreateDirectory(folder);
        string dated = Path.Combine(folder, FileName(day));
        byte[] bytes = Encode(day);
        SaveFile(dated);
        SaveFile(Path.Combine(folder, "Today.ico"));
        return dated;

        void SaveFile(string path)
        {
            if (File.Exists(path) && new FileInfo(path).Length == bytes.Length &&
                File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
    }
}
