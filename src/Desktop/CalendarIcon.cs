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

    internal static BitmapSource Draw(DateOnly date, int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(size / 100d, size / 100d));
            var tile = Geometry.Parse("M 50,0.5 L 67,0.5 C 91,0.5 99.5,9 99.5,33 L 99.5,67 " +
                "C 99.5,91 91,99.5 67,99.5 L 33,99.5 C 9,99.5 0.5,91 0.5,67 L 0.5,33 " +
                "C 0.5,9 9,0.5 33,0.5 Z");
            dc.DrawGeometry(Brushes.White, new Pen(Brushes.Gainsboro, 0.65), tile);
            bool small = size <= 32;
            var weekday = "周" + "日一二三四五六"[(int)date.DayOfWeek];
            DrawText(weekday, "Microsoft YaHei UI", small ? FontWeights.Bold : FontWeights.Medium,
                Color.FromRgb(250, 49, 49), 20, small ? 21 : 18);
            DrawText(date.Day.ToString(CultureInfo.InvariantCulture), "Segoe UI",
                small ? FontWeights.Normal : FontWeights.Light, Color.FromRgb(16, 16, 18), 63, 51);
            dc.Pop();

            void DrawText(string text, string family, FontWeight weight, Color color, double y, double height)
            {
                var face = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
                var ink = new SolidColorBrush(color);
                var shape = new FormattedText(text, Chinese, FlowDirection.LeftToRight, face, 100, ink, 1)
                    .BuildGeometry(new Point(0, 0));
                var bounds = shape.Bounds;
                double scale = Math.Min(82 / bounds.Width, height / bounds.Height);
                dc.PushTransform(new MatrixTransform(scale, 0, 0, scale,
                    50 - scale * (bounds.Left + bounds.Width / 2), y - scale * (bounds.Top + bounds.Height / 2)));
                dc.DrawGeometry(ink, null, shape);
                dc.Pop();
            }
        }
        var image = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    // Each ICO frame is drawn at its target DPI, with slightly heavier text at taskbar sizes.
    internal static byte[] Encode(DateOnly day)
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
            png.Frames.Add(BitmapFrame.Create(Draw(day, size)));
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
