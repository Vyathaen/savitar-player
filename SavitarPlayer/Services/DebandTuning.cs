namespace SavitarPlayer.Services;

/// <summary>
/// The deband pass a file gets, chosen from the file's own bit depth.
///
/// The pass removes the steps a quantiser leaves in a gentle gradient. An 8-bit
/// master leaves ~26 of them across a shallow ramp; the same ramp at 10 bits is
/// ~105 steps, i.e. already smooth, so the four iterations that measured best on
/// 8-bit material only cost texture there. Measured 2026-11-24 on a synthetic
/// ramp and two real frames (`bench/deband-tiers.py`): the four-iteration tier
/// removed 80 % of the 8-bit contour and 9 % of the 10-bit one while dropping
/// the texture correlation to 0.53; one iteration removed 33 % of the 10-bit
/// contour at 0.64. Range and threshold never move between titles - 0.19
/// measured range 24+ and threshold 56+ smearing fine texture and range 32
/// breaking the reconstruction - so the per-title part is iterations only.
/// Both were retuned for every title in the same round: 12 / 40 removed more
/// contour than 16 / 48 on both depths while keeping far more texture.
/// </summary>
public readonly record struct DebandSettings(int Iterations, int Range, int Threshold, string Label)
{
    public bool Enabled => Iterations > 0;

    public static DebandSettings Off => new(0, 0, 0, string.Empty);

    /// <summary>Plain-language tier for the card, e.g. "10-bit · 1 iteration".</summary>
    public string Describe() => !Enabled
        ? LocalizationService.T("off")
        : LocalizationService.Format(
            Iterations == 1 ? "{0} · {1} iteration" : "{0} · {1} iterations",
            LocalizationService.T(Label), Iterations);
}

public static class DebandTuning
{
    /// <summary>
    /// Deband search radius, the same for every source. 0.19 shipped 16; the
    /// 2026-11-24 sweep measured 12 removing *more* contour (step 0.058 against
    /// 0.069 on an 8-bit ramp) while keeping texture correlation at 0.74
    /// instead of 0.54, because a narrower search cannot reach into texture.
    /// </summary>
    public const int Range = 12;

    /// <summary>
    /// Deband threshold, the same for every source. 0.19 shipped 48 and this
    /// round measured 40 on both depths: it removes more contour at range 12
    /// and shifts local tone by 0.149 against 0.191. 0.19 measured 56+ smearing
    /// fine texture, so this is inside the safe band, not below the useful one.
    /// </summary>
    public const int Threshold = 40;

    /// <summary>Iterations for an 8-bit (or unknown-depth) source.</summary>
    public const int StandardIterations = 4;

    /// <summary>Iterations for a 10-bit-or-deeper source, which is already smooth.</summary>
    public const int DeepIterations = 1;

    public static DebandSettings Resolve(int bitDepth, bool enabled)
    {
        if (!enabled)
            return DebandSettings.Off;

        return bitDepth >= 10
            ? new DebandSettings(DeepIterations, Range, Threshold, "10-bit")
            : new DebandSettings(StandardIterations, Range, Threshold, "8-bit");
    }

    /// <summary>
    /// Bit depth of an mpv <c>video-params/pixelformat</c> name. Only the
    /// planar and semi-planar deeper layouts carry it - <c>yuv420p10</c>,
    /// <c>p010</c>, <c>gray10</c>. Layout digits that are not a depth
    /// (<c>nv12</c>, <c>nv21</c>, <c>yuv420p</c>) must stay 8-bit, so a
    /// trailing number only counts after a 'p' or "gray".
    /// </summary>
    public static int BitDepthOf(string? pixelFormat)
    {
        if (string.IsNullOrWhiteSpace(pixelFormat))
            return 8;

        var name = pixelFormat.Trim().ToLowerInvariant();
        if (name.EndsWith("le", StringComparison.Ordinal) ||
            name.EndsWith("be", StringComparison.Ordinal))
        {
            name = name[..^2];
        }

        // p010 / p012 / p016 are semi-planar; the digits are the depth.
        if (name.StartsWith("p0", StringComparison.Ordinal) &&
            int.TryParse(name[2..], out var semiPlanar))
        {
            return semiPlanar is >= 10 and <= 16 ? semiPlanar : 8;
        }

        var digits = 0;
        for (var i = name.Length - 1; i >= 0 && char.IsAsciiDigit(name[i]); i--)
            digits++;

        if (digits is > 0 and < 3 && int.TryParse(name[^digits..], out var depth))
        {
            var stem = name[..^digits];
            if ((stem.EndsWith('p') || stem.EndsWith("gray", StringComparison.Ordinal)) &&
                depth is >= 9 and <= 16)
            {
                return depth;
            }
        }

        return 8;
    }
}
