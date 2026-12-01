namespace SavitarPlayer.Services;

/// <summary>
/// The one-second samples behind the drop diagnosis.
///
/// The rate itself is computed in the window (it owns mpv's counters), but the
/// "is the picture moving at all" test lives here so it can be checked without
/// mpv: a stalled pipeline loses no frames, so the rate reads smooth while the
/// picture sits frozen.
/// </summary>
public static class DropWindow
{
    /// <summary>Seconds of running playback with nothing presented before the
    /// picture counts as frozen.</summary>
    public const double StallSeconds = 4;

    /// <summary>
    /// True when every sample in the last <paramref name="stallSeconds"/> carries
    /// the same presented and dropped counts, i.e. mpv has produced nothing at
    /// all for that long.
    ///
    /// Both counters are compared: a file losing every frame moves the dropped
    /// counter and is a drop report, not a stall.
    /// </summary>
    public static bool IsStalled(
        IEnumerable<(DateTime At, int Dropped, int Presented)> samples,
        DateTime now,
        double stallSeconds = StallSeconds)
    {
        (DateTime At, int Dropped, int Presented) first = default;
        (DateTime At, int Dropped, int Presented) last = default;
        var count = 0;

        foreach (var sample in samples)
        {
            if ((now - sample.At).TotalSeconds > stallSeconds * 2)
                continue;

            if (count == 0)
                first = sample;

            last = sample;
            count++;
        }

        if (count < 2 || (last.At - first.At).TotalSeconds < stallSeconds)
            return false;

        // The window has to reach back to the start: if the oldest sample inside
        // it is newer than the stall period, there is not enough evidence yet.
        if ((now - first.At).TotalSeconds < stallSeconds)
            return false;

        return last.Presented == first.Presented && last.Dropped == first.Dropped;
    }
}
