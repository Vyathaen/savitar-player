using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SavitarPlayer.Interop;

namespace SavitarPlayer.Services;

/// <summary>
/// The two windows that keep Windows' own title bar - the watch party and the
/// export clip dialog - were drawn in the OS light theme: a white bar with black
/// caption text over a dark player, which reads as a different application. The
/// dark-mode attribute (20, falling back to 19 on builds that predate the name)
/// plus the caption, text and border colours taken from the theme make the bar
/// belong to the window, and re-applying on <see cref="ThemeService.Changed"/>
/// means a theme switch repaints it too.
/// </summary>
public static class WindowTitleBar
{
    /// <summary>Applies the theme to a window that has a native title bar, and
    /// keeps it applied while the window lives.</summary>
    public static void Attach(Window window)
    {
        Apply(window);
        EventHandler handler = (_, _) => Apply(window);
        ThemeService.Changed += handler;
        window.Closed += (_, _) => ThemeService.Changed -= handler;
    }

    /// <summary>The colours, once. Safe to call before the handle exists: a
    /// window without one is simply skipped.</summary>
    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            var dark = 1;
            if (NativeMethods.DwmSetWindowAttribute(
                    hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
            {
                NativeMethods.DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
            }

            var caption = Bgr(ThemeService.Color("titleBar"));
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            var text = Bgr(ThemeService.Color("text"));
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_TEXT_COLOR, ref text, sizeof(int));
            var border = Bgr(ThemeService.Color("borderSoft"));
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch
        {
            // Cosmetic and Windows-version dependent: never worth a failure.
        }
    }

    /// <summary>A theme colour in the BGR order DWM's colour attributes expect.</summary>
    private static int Bgr(Color colour) => colour.R | (colour.G << 8) | (colour.B << 16);
}
