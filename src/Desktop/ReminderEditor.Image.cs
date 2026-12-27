using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using WindowsCalendar.ICloud.Reminders;

namespace WindowsCalendar.Desktop;

internal partial class ReminderEditor
{
    private void AddImage()
    {
        if (!Editable) return;
        var dialog = new OpenFileDialog
        {
            Title = "添加图像", Filter = "照片|*.jpg;*.jpeg;*.png", CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(this) != true || !manager.Active) return;
        try
        {
            using var file = File.OpenRead(dialog.FileName);
            var (data, preview) = EncodeImage(file);
            SetImage(data, preview);
        }
        catch (Exception ex) when (App.IsStorageError(ex) || ex is ReminderException or NotSupportedException
            or FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            ShowProblem("image");
        }
    }

    internal static (ReminderImage Data, BitmapSource Preview) EncodeImage(Stream file)
    {
        if (file.Length is <= 0 or > 32 * 1024 * 1024) throw new ReminderException("image");
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        if (decoder is not (JpegBitmapDecoder or PngBitmapDecoder) ||
            (long)decoder.Frames[0].PixelWidth * decoder.Frames[0].PixelHeight > 48000000)
            throw new ReminderException("image");
        var frame = decoder.Frames[0];
        file.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = file;
        if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = Math.Min(frame.PixelWidth, 2560);
        else bitmap.DecodePixelHeight = Math.Min(frame.PixelHeight, 2560);
        bitmap.EndInit();
        bitmap.Freeze();

        // Re-encode just the pixels. Do not transmit the filename, EXIF, camera or GPS metadata.
        using var output = new MemoryStream();
        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap, null, null, null));
        encoder.Save(output);
        if (output.Length > 8 * 1024 * 1024) throw new ReminderException("image");
        return (new(Convert.ToBase64String(output.ToArray()), bitmap.PixelWidth, bitmap.PixelHeight), bitmap);
    }

    private void SetImage(ReminderImage? data, BitmapSource? preview)
    {
        image = data;
        Thumbnail.Source = preview;
        Pending.Visibility = data == null ? Visibility.Collapsed : Visibility.Visible;
        if (data != null) Pending.BringIntoView();
    }
}
