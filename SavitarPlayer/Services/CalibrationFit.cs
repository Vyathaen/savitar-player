using System.Runtime.InteropServices;
using SavitarPlayer.Interop;

namespace SavitarPlayer.Services;

/// <summary>
/// Fits the calibration card into the work area of the monitor the player is on.
/// The card is taller than that area on a 1080p screen at 125 % or 150 % (908 DIP
/// against 832 or 672), which put "Done" off the bottom of the screen; the window
/// is clamped here and its ramps give way, with a floor below which the body
/// scrolls instead of hiding the buttons. The area must come from the owner's
/// monitor - <see cref="SystemParameters.WorkArea"/> is the primary display only,
/// so a player sitting on a 1080p second screen was sized for a work area it was
/// not on and the card could still overrun the screen it opened on.
/// </summary>
public static class CalibrationFit
{
    /// <summary>A work area in the DIP the window's own Left/Top use.</summary>
    public readonly record struct WorkArea(double Left, double Top, double Width, double Height);

    /// <summary>
    /// A monitor's work rect arrives in device pixels and the window places itself
    /// in DIP. The origin is divided by the same scale the player already uses when
    /// it compares a monitor rect against window geometry, so a second monitor at
    /// 1920 px lands at its own offset (1280 DIP at 150 %) instead of at 0.
    /// </summary>
    public static WorkArea ToDip(WorkArea physical, double scaleX, double scaleY) =>
        new(physical.Left / (scaleX > 0 ? scaleX : 1),
            physical.Top / (scaleY > 0 ? scaleY : 1),
            physical.Width / (scaleX > 0 ? scaleX : 1),
            physical.Height / (scaleY > 0 ? scaleY : 1));

    /// <summary>
    /// The work area of the monitor a window sits on, in that window's DIP, with
    /// <paramref name="fallback"/> (the primary display) used when no handle or
    /// monitor is available yet.
    /// </summary>
    public static WorkArea ForWindow(
        IntPtr hwnd, double scaleX, double scaleY, WorkArea fallback)
    {
        if (hwnd == IntPtr.Zero)
            return fallback;

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return fallback;

        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return fallback;

        var physical = new WorkArea(
            info.rcWork.Left,
            info.rcWork.Top,
            info.rcWork.Right - info.rcWork.Left,
            info.rcWork.Bottom - info.rcWork.Top);

        return ToDip(physical, scaleX, scaleY);
    }

    /// <summary>Space kept clear at each edge of the work area.</summary>
    public const double Edge = 16;

    /// <summary>The smallest the two ramps are allowed to get before the body
    /// starts scrolling: one readable strip of patches each, plus their titles.</summary>
    public const double MinRampCard = 232;

    /// <summary>
    /// How much headroom over the reference white an HDR peak needs before the
    /// highlights stop meaning anything. A grade puts its diffuse white near the
    /// reference and its speculars far above it, so a peak at 1.5x the white is
    /// already a compressed pair - 50 % of room for everything above paper white.
    /// </summary>
    public const double CompressedHeadroom = 1.5;

    /// <summary>
    /// Whether the card should say the highlights are being compressed.
    ///
    /// The line is about the *choice*, never about the panel: a television whose
    /// own peak sits just above its reference white is not doing anything wrong,
    /// it is what the viewer owns, and a card that nagged about it would be
    /// asking them to fix something they cannot. So it speaks only when the peak
    /// in force is below what the gear declares *and* under the headroom a grade
    /// needs - the two together mean a played-with slider, which is the one case
    /// where the reader can act (2026-12-01).
    /// </summary>
    public static bool WarnsCompression(double peak, double white, double panelPeak)
    {
        if (white <= 0 || peak <= 0)
            return false;

        // A peak at or above what the panel declares is the panel's own limit.
        if (peak >= panelPeak - 1)
            return false;

        return peak < CompressedHeadroom * white;
    }

    public static (double Width, double Height) Size(
        double preferredWidth,
        double preferredHeight,
        double areaWidth,
        double areaHeight) =>
        (Math.Min(preferredWidth, Math.Max(320, areaWidth - Edge * 2)),
         Math.Min(preferredHeight, Math.Max(320, areaHeight - Edge * 2)));

    /// <summary>
    /// Centres on the owner like a dialog, but inside the work area: a maximised
    /// player is larger than the screen it sits on, so centring on the owner alone
    /// can leave the card hanging off the display.
    /// </summary>
    public static (double Left, double Top) Position(
        double width,
        double height,
        double areaLeft,
        double areaTop,
        double areaWidth,
        double areaHeight,
        double ownerLeft,
        double ownerTop,
        double ownerWidth,
        double ownerHeight)
    {
        var left = ownerLeft + (ownerWidth - width) / 2;
        var top = ownerTop + (ownerHeight - height) / 2;

        return (Clamp(left, areaLeft, areaWidth, width),
                Clamp(top, areaTop, areaHeight, height));
    }

    private static double Clamp(double value, double areaStart, double areaSize, double size)
    {
        var min = areaStart + Edge;
        var max = areaStart + areaSize - size - Edge;

        // A work area narrower than the card keeps the card at the edge it can
        // reach rather than throwing on an inverted range.
        return max < min ? areaStart + Math.Max(0, (areaSize - size) / 2) : Math.Clamp(value, min, max);
    }
}
