using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SavitarPlayer.Services;

/// <summary>
/// One JPEG of the player window, for a bug report.
///
/// The video surface is mpv's own window in another process, so a WPF
/// <c>RenderTargetBitmap</c> of the window would come back with an empty hole
/// where the picture is - which is the part a report usually needs. This asks the
/// desktop instead: one <c>StretchBlt</c> of the window's rectangle, scaled to at
/// most <c>maxWidth</c> on the way in, so the copy never materialises at 4K.
///
/// It is a best-effort grab: a window that is minimised, occluded or on a lost
/// display returns null, and the report is sent without a picture rather than
/// failing.
/// </summary>
public static class ScreenGrab
{
    private const int SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    // gdi32, not user32: declared under the wrong library this threw
    // EntryPointNotFoundException and every report came back without a picture.
    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int rop);

    /// <summary>
    /// Any image as a JPEG the report can carry: a picture pasted from the
    /// clipboard, or a still whose file was dropped on the card. Scaled to the same
    /// <paramref name="maxWidth"/> as the window grab so a 4K paste does not triple
    /// the post, and flattened onto white because a PNG can carry the alpha a JPEG
    /// cannot.
    /// </summary>
    public static byte[]? EncodeJpeg(BitmapSource source, int maxWidth = 1600, int quality = 82)
    {
        try
        {
            BitmapSource image = source;
            if (image.CanFreeze)
                image.Freeze();

            if (image.PixelWidth > maxWidth)
            {
                var scale = maxWidth / (double)image.PixelWidth;
                image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            }

            var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var stride = bgra.PixelWidth * 4;
            var pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);

            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = pixels[i + 3] / 255.0;
                for (var channel = 0; channel < 3; channel++)
                    pixels[i + channel] = (byte)Math.Round(pixels[i + channel] * alpha + 255 * (1 - alpha));
                pixels[i + 3] = 255;
            }

            var opaque = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96,
                PixelFormats.Bgra32, null, pixels, stride);

            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(opaque));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception ex)
        {
            AppLog.Write("report: pasted image failed - " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The window as a JPEG, or null when nothing can be grabbed. Blocks
    /// for the length of the blit and the encode (tens of milliseconds at 1600 px),
    /// so call it from a click handler that can wait, not from a timer.</summary>
    /// <remarks>
    /// Takes the window handle, not the <see cref="Window"/>: asking a WPF window
    /// for its handle from a pool thread throws, and the caller would rather do that
    /// one call on its own thread and hand this the result than have the picture
    /// fail every time. It was the first bug this feature had.
    /// </remarks>
    public static byte[]? CaptureJpeg(IntPtr handle, int maxWidth = 1600, int quality = 82)
    {
        try
        {
            if (handle == IntPtr.Zero || IsIconic(handle))
                return null;
            if (!GetWindowRect(handle, out var rect))
                return null;

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < 32 || height < 32)
                return null;

            var targetWidth = Math.Min(maxWidth, width);
            var targetHeight = Math.Max(1, (int)Math.Round(height * (targetWidth / (double)width)));

            var screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero)
                return null;

            var memory = CreateCompatibleDC(screen);
            var bitmap = CreateCompatibleBitmap(screen, targetWidth, targetHeight);
            try
            {
                if (memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                    return null;

                SelectObject(memory, bitmap);
                SetStretchBltMode(memory, HALFTONE);
                SetBrushOrgEx(memory, 0, 0, IntPtr.Zero);

                if (!StretchBlt(memory, 0, 0, targetWidth, targetHeight,
                        screen, rect.Left, rect.Top, width, height, SRCCOPY))
                    return null;

                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

                // A screen-compatible bitmap's alpha byte is undefined and WPF reads
                // it; without this the JPEG encodes a see-through picture.
                var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                var stride = bgra.PixelWidth * 4;
                var pixels = new byte[stride * bgra.PixelHeight];
                bgra.CopyPixels(pixels, stride, 0);
                for (var i = 3; i < pixels.Length; i += 4)
                    pixels[i] = 255;

                var opaque = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96,
                    PixelFormats.Bgra32, null, pixels, stride);

                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(opaque));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.ToArray();
            }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (memory != IntPtr.Zero) DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("report: screenshot failed - " + ex.GetType().Name);
            return null;
        }
    }
}
