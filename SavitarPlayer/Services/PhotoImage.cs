using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SavitarPlayer.Services;

/// <summary>
/// Decodes a still for photo mode. A still was decoded at its native size, so a
/// 45-megapixel JPEG became a ~180 MB image and cost a fifth of a second on the
/// UI thread before anything was on screen. The picture is only ever shown
/// scaled to fit a window, so it is decoded straight to the size of the screen;
/// the header is read first so a small image is never upscaled.
/// </summary>
internal static class PhotoImage
{
    /// <summary>Frozen, display-sized bitmap, or null if the file could not be
    /// read as an image (the reason is logged).</summary>
    public static BitmapImage? Load(string path)
    {
        try
        {
            var uri = new Uri(path, UriKind.Absolute);
            var frame = BitmapFrame.Create(uri, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var nativeWidth = frame.PixelWidth;
            var target = DisplayWidth();

            var image = new BitmapImage();
            image.BeginInit();
            // OnLoad reads the file now. A deferred BitmapImage holds the file
            // open for as long as the picture is on screen, which is enough to
            // block a rename or the next folder listing.
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = uri;
            if (nativeWidth > target)
                image.DecodePixelWidth = target;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            AppLog.Write($"photo decode failed ({path}): {ex.Message}");
            return null;
        }
    }

    /// <summary>How wide the picture can ever be drawn: the primary screen in
    /// physical pixels. Photos open with nothing around them, so the window
    /// never grows past its monitor.</summary>
    private static int DisplayWidth()
    {
        var scale = 1.0;
        try
        {
            var dpi = GetDpiForSystem();
            if (dpi > 0)
                scale = dpi / 96.0;
        }
        catch
        {
            // Older Windows: the DIP width is the physical width at 100%.
        }

        return (int)Math.Ceiling(SystemParameters.PrimaryScreenWidth * scale);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
