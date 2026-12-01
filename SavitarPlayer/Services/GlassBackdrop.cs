using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SavitarPlayer.Interop;

namespace SavitarPlayer.Services;

/// <summary>
/// One shot of the desktop behind the window, with what it cost: <see cref="WorkMs"/>
/// is the blit and its conversion on the pool, <see cref="UiMs"/> is the part that
/// had to wait for the window's own thread (the capture exclusion toggle), and
/// <see cref="Mean"/> is the average brightness of what came back - a capture that
/// is excluded to black shows as a mean near 0 instead of silently painting a flat
/// window, which is what the frost look looked like on a bright desktop.
/// </summary>
public readonly record struct GlassCapture(BitmapSource? Image, double WorkMs, double UiMs, double Mean, byte Alpha);

/// <summary>
/// What the frosted glass look is looking through.
///
/// The shell is a borderless WPF window, and this Windows build refuses to blur
/// anything behind one: the system backdrop attribute and the older composition
/// attribute both report success and composite nothing (a bare WPF probe shows a
/// solid window either way). So the player takes the picture itself - the screen
/// under its own rectangle, captured with the window excluded from the capture -
/// and softens it by sampling it down and letting WPF scale it back up, which is
/// a fast, stable blur with no shader pass and nothing to band.
///
/// The blit is a StretchBlt straight into a surface a 24th of the window, so the
/// full-size bitmap and its copy never exist, and it runs on a pool thread: only
/// the exclusion toggle and the assignment stay on the window's thread, which is
/// what keeps a refresh twice a second off the frame (0.60.80).
/// </summary>
public static class GlassBackdrop
{
    /// <summary>One pixel kept out of this many on each axis - a 12x12 box,
    /// averaged by the blit itself. The image is stretched back over the window,
    /// so the loss is the blur, and this is the coarser half of it: 24 was a
    /// wash the desktop could not be recognised through (2026-11-29).</summary>
    private const int Downscale = 12;

    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int SRCCOPY = 0x00CC0020;

    /// <summary>Average each source block instead of picking one pixel: the box
    /// filter, and the only stretch mode that looks like a blur.</summary>
    private const int HALFTONE = 4;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int rasterOperation);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    /// <summary>
    /// The screen under <paramref name="window"/>, softened, or a null image when
    /// the window is not on screen yet or the capture could not be made. The blit
    /// itself runs off the calling thread; the returned task resumes wherever it
    /// was awaited.
    /// </summary>
    public static async Task<GlassCapture> CaptureAsync(Window window)
    {
        var uiClock = Stopwatch.StartNew();

        if (!window.IsVisible || window.WindowState == WindowState.Minimized)
            return new GlassCapture(null, 0, 0, 0, 0);

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
            return new GlassCapture(null, 0, 0, 0, 0);

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            return new GlassCapture(null, 0, 0, 0, 0);

        // The player is excluded for the length of the grab only: a capture that
        // included it would show the chrome looking through itself. The switch is
        // taken back before the image is used, so screenshots and screen sharing
        // of the player behave as before. It is the one part that needs the
        // window's thread.
        var excluded = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        var uiMs = uiClock.Elapsed.TotalMilliseconds;

        double workMs;
        double mean;
        byte alpha;
        BitmapSource? image;
        try
        {
            var left = rect.Left;
            var top = rect.Top;
            (image, workMs, mean, alpha) = await Task
                .Run(() => CaptureRect(left, top, width, height))
                .ConfigureAwait(true);
        }
        finally
        {
            uiClock.Restart();
            if (excluded)
                SetWindowDisplayAffinity(hwnd, WDA_NONE);
            uiMs += uiClock.Elapsed.TotalMilliseconds;
        }

        return new GlassCapture(image, workMs, uiMs, mean, alpha);
    }

    /// <summary>The pool half: the blit, the conversion and nothing that knows
    /// what thread it is on.</summary>
    private static (BitmapSource? Image, double WorkMs, double Mean, byte Alpha) CaptureRect(
        int left, int top, int width, int height)
    {
        var clock = Stopwatch.StartNew();

        // The sample is the destination: blitting straight into a surface a 24th
        // of the window means the full-size bitmap, its copy into a BitmapSource
        // and a separate down-scale never happen (0.60.80).
        var smallWidth = Math.Max(1, width / Downscale);
        var smallHeight = Math.Max(1, height / Downscale);

        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
            return (null, clock.Elapsed.TotalMilliseconds, 0, 0);

        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, smallWidth, smallHeight);
        BitmapSource? result = null;
        var mean = 0.0;
        byte alpha = 0;

        try
        {
            if (memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                return (null, clock.Elapsed.TotalMilliseconds, 0, 0);

            SelectObject(memory, bitmap);
            SetStretchBltMode(memory, HALFTONE);
            // HALFTONE keeps its own origin; pinning it to 0,0 is what the docs
            // ask for so the dither pattern does not wander between captures.
            SetBrushOrgEx(memory, 0, 0, IntPtr.Zero);

            // Plain SRCCOPY, not SRCCOPY | CAPTUREBLT: CAPTUREBLT pulls layered
            // windows into the blit through a slower path, and on a drag the
            // capture is on the critical path of the window's own movement
            // (2026-11-29). A layered window behind the player can therefore be
            // missing from the snapshot, which is the cheaper trade.
            if (StretchBlt(memory, 0, 0, smallWidth, smallHeight,
                    screen, left, top, width, height, SRCCOPY))
            {
                // Twelve taps on the sample, not a walk of it: enough to say whether
                // the blit brought the desktop back or a black excluded rectangle,
                // and fractions of a millisecond on a surface 24x24 smaller.
                var taps = 0.0;
                for (var ty = 1; ty <= 3; ty++)
                for (var tx = 1; tx <= 4; tx++)
                {
                    var pixel = GetPixel(memory, tx * smallWidth / 5, ty * smallHeight / 4);
                    if (pixel == 0xFFFFFFFF)
                        continue;
                    taps += ((pixel & 0xFF) + ((pixel >> 8) & 0xFF) + ((pixel >> 16) & 0xFF)) / 3.0;
                }

                mean = taps / 12.0;

                // WPF scales this back over the window at high quality: that is
                // the rest of the blur, and it is free next to the capture.
                var image = Imaging.CreateBitmapSourceFromHBitmap(
                    bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();

                // A screen-compatible bitmap's alpha byte is undefined, and WPF
                // reads it: the snapshot came back with RGB but alpha 0, so the
                // glass drew a fully transparent picture and the window showed
                // the flat 14 the veil leaves over its own background. Copy the
                // sample to Bgra32 and write 255 into every fourth byte - 4 080
                // pixels, well under a millisecond, and the only thing that was
                // standing between the capture and the screen (found 0.60.80).
                var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
                var stride = bgra.PixelWidth * 4;
                var pixels = new byte[stride * bgra.PixelHeight];
                bgra.CopyPixels(pixels, stride, 0);
                alpha = pixels.Length >= 4 ? pixels[3] : (byte)0;
                for (var i = 3; i < pixels.Length; i += 4)
                    pixels[i] = 255;

                var opaque = BitmapSource.Create(
                    bgra.PixelWidth, bgra.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                opaque.Freeze();
                result = opaque;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"theme glass: backdrop capture failed ({ex.GetType().Name})");
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            if (memory != IntPtr.Zero)
                DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
            clock.Stop();
        }

        return (result, clock.Elapsed.TotalMilliseconds, mean, alpha);
    }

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
    private static extern uint GetPixel(IntPtr dc, int x, int y);
}
