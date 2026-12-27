using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace WindowsCalendar.Desktop;

// Local photos are embedded in the current user's encrypted document. Never keep
// a path, resolve a remote image, or depend on the original file after insertion.
internal static class NotesPhoto
{
    private const int MaxSize = 8 * 1024 * 1024;
    internal const string Label = "〔照片〕";

    internal static bool Supported(byte[] bytes) => bytes.Length is > 8 and <= MaxSize &&
        (bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] or [0xff, 0xd8, 0xff, ..]);

    internal static bool CloudSupported(byte[] bytes) => Supported(bytes) || bytes.Length is > 8 and <= MaxSize &&
        (bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8));

    internal static byte[]? Pick(Window owner)
    {
        var picker = new OpenFileDialog
        {
            Title = "插入本机照片", Filter = "JPEG 或 PNG 图片|*.jpg;*.jpeg;*.png", CheckFileExists = true,
            AddToRecent = false
        };
        if (picker.ShowDialog(owner) != true) return null;
        using var file = picker.OpenFile();
        if (file.Length is <= 8 or > MaxSize) throw new InvalidDataException();
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static bool Invalid(Exception error) => NotesStore.IsFileError(error) || error is
        ArgumentException or FormatException or System.Runtime.InteropServices.COMException;

    internal static FrameworkElement View(byte[] bytes, bool loading, bool cloud = false)
    {
        try
        {
            if (!(cloud ? CloudSupported(bytes) : Supported(bytes))) throw new InvalidDataException();
            using var stream = new MemoryStream(bytes, false);
            var source = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
            var frame = source.Frames[0];
            if (frame.PixelWidth is <= 0 or > 16000 || frame.PixelHeight is <= 0 or > 16000 ||
                (long)frame.PixelWidth * frame.PixelHeight > 64_000_000) throw new InvalidDataException();
            var image = new BitmapImage();
            using var data = new MemoryStream(bytes, false);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = data;
            if (frame.PixelWidth > 1500 || frame.PixelHeight > 1500)
            {
                if (frame.PixelWidth >= frame.PixelHeight) image.DecodePixelWidth = 1500;
                else image.DecodePixelHeight = 1500;
            }
            image.EndInit();
            image.Freeze();
            var photo = new Image
            {
                Source = image, MaxHeight = 325, MaxWidth = 460, Margin = new(0, 5, 0, 5),
                Tag = bytes, StretchDirection = StretchDirection.DownOnly, Stretch = Stretch.Uniform
            };
            System.Windows.Automation.AutomationProperties.SetName(photo, cloud ? "备忘录图片" : "本机照片");
            photo.Loaded += (_, _) =>
            {
                if (Window.GetWindow(photo) is NotesWindow window)
                    photo.MaxWidth = Math.Clamp((cloud ? window.CloudBody.ActualWidth : window.Editor.ActualWidth) - 85, 125, 640);
            };
            return photo;
        }
        catch (Exception error) when (loading && Invalid(error))
        {
            // A codec failure must not discard the embedded data on the next save.
            return new TextBlock { Text = "无法显示这张照片", Tag = bytes };
        }
    }
}
