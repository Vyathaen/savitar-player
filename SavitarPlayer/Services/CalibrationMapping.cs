using System.Globalization;
using System.Text;

namespace SavitarPlayer.Services;

/// <summary>
/// The mapping the Manual calibration card draws and prints, in one place so
/// the swatches, the code column and the tests cannot disagree.
///
/// A patch's grey is its ST 2084 (PQ) signal relative to the resolved peak,
/// with everything at or below the black floor crushed to zero. That is a
/// simulation of the mapping - the floor is treated as the pane's black and the
/// peak as its white - not the light the panel emits, which no WPF rectangle
/// can place at an absolute level. The 10-bit code is what mpv is handed for
/// the same nits, so a reading from <c>bench/hdr-tonemap.py</c> can be compared
/// with the card's own line instead of judged by eye.
/// </summary>
public static class CalibrationMapping
{
    /// <summary>Full scale of the 10-bit PQ signal mpv receives.</summary>
    public const int Code10Max = 1023;

    /// <summary>SMPTE ST 2084 inverse EOTF: nits -> normalised signal.</summary>
    public static double Pq(double nits)
    {
        const double m1 = 2610.0 / 16384.0;
        const double m2 = 2523.0 / 4096.0 * 128.0;
        const double c1 = 3424.0 / 4096.0;
        const double c2 = 2413.0 / 4096.0 * 32.0;
        const double c3 = 2392.0 / 4096.0 * 32.0;

        var y = Math.Max(nits, 0) / 10000.0;
        var p = Math.Pow(y, m1);
        return Math.Pow((c1 + c2 * p) / (1 + c3 * p), m2);
    }

    /// <summary>
    /// The patch's signal between the floor and the peak, 0 at or below the
    /// floor and 1 at the peak. Anything brighter than the peak is clipped,
    /// exactly like the mapper's own ceiling.
    ///
    /// Both ends are PQ codes and the floor is subtracted, because the floor is
    /// what the screen shows as black: the range the mapper draws into starts
    /// there, not at code 0. Dividing by Pq(peak) alone made a step one
    /// hundredth of a nit above the floor jump straight to its absolute code
    /// (0.05 nit on a 0.0499 floor read as 70 of 1023, a visible grey beside the
    /// pure black it had been at 0.0500) - a cliff where the panel has a toe.
    /// </summary>
    public static double Signal(double nits, double black, double peak)
    {
        if (peak <= 0)
            return 0;

        var top = Pq(peak);
        var floor = Pq(Math.Clamp(black, 0, peak));
        if (top <= floor)
            return nits >= peak ? 1 : 0;

        if (nits <= black)
            return 0;

        var value = (Pq(Math.Min(nits, peak)) - floor) / (top - floor);
        return Math.Clamp(value, 0, 1);
    }

    /// <summary>The 10-bit PQ code mpv would receive for this nits value.</summary>
    public static int Code10(double nits, double black, double peak)
        => (int)Math.Round(Signal(nits, black, peak) * Code10Max);

    /// <summary>The 8-bit grey the card's swatch is filled with.</summary>
    public static byte Code8(double nits, double black, double peak)
        => (byte)Math.Round(Signal(nits, black, peak) * 255);

    /// <summary>
    /// The card's pipeline line: the code each reference patch resolves to, so
    /// the numbers the sliders produce are readable and metreable rather than
    /// only visible as a grey.
    /// </summary>
    public static string Describe(double black, double peak)
    {
        var text = new StringBuilder("pipeline 10-bit PQ: ");
        var steps = new[] { 0.05, 0.1, 0.2, 0.5, 1, 8, 100, peak };
        for (var i = 0; i < steps.Length; i++)
        {
            if (i > 0)
                text.Append(" · ");
            var nits = Math.Min(steps[i], peak);
            text.Append(nits.ToString("0.####", CultureInfo.InvariantCulture));
            text.Append("→");
            text.Append(Code10(nits, black, peak).ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }
}
