namespace SavitarPlayer.Services;

/// <summary>
/// What the sharpness slider means once the picture is being enlarged.
///
/// The slider is the user's target: how sharp they want the picture. Above a
/// 1.3x output-to-frame ratio the chain also runs ArtCNN, so the same slider
/// sharpens the picture twice. Measured on a real frame rendered through the
/// bundled mpv (`bench/sharpen-artcnn.py`, 2x upscale of the Avatar UHD master):
/// ArtCNN on its own adds +7.3 % edge acutance against a 2.86-code overshoot,
/// and adaptive sharpen at slider 80 adds +49.7 % alone but +58.7 % on top of
/// ArtCNN. Slider 60 on top of ArtCNN measures +50.8 % — the same total as
/// slider 80 with no ArtCNN, one code of extra halo. The same holds at the top
/// of the slider: 75 on top of ArtCNN lands between 60 and 80 (+56.8 %) against
/// 100 alone (+56.2 %). So an upscaled title takes 75 % of the slider to land on
/// the same picture as a title shown at native size.
///
/// That compensation is not optional: without it, slider 100 on a 1080p title
/// meant roughly 133 of total edge enhancement while slider 100 on a UHD title
/// meant 100, so the same setting produced two different pictures depending on
/// the file. Applying it always keeps the slider meaning one thing.
///
/// The ratio itself is not a sharpening signal: measured across 1x, 1.5x and 2x
/// upscales the pass gained 28/27/25 % at slider 25 and 66/64/59 % at slider 100,
/// with halos of 17.0/16.8/16.6 codes, and a thin encode (crf 32) gained *less*
/// (56.8 %) rather than costing more. Only ArtCNN's presence changes what a
/// given slider delivers, so that is the only term here.
/// </summary>
public static class SharpenTuning
{
    /// <summary>
    /// The output-to-frame ratio ArtCNN's own guard needs, from the shader:
    /// <c>OUTPUT.w/LUMA.w &gt; 1.3 &amp;&amp; OUTPUT.h/LUMA.h &gt; 1.3</c>. Both axes
    /// must clear it, so the ratio used here is the smaller of the two.
    /// </summary>
    public const double ArtCnnRatio = 1.3;

    /// <summary>
    /// Slider multiplier while ArtCNN is in the chain. 0.75 is the measured
    /// equivalence (60 of 80); it is applied to any slider position because the
    /// two passes add up along the same line at every strength that was measured.
    /// </summary>
    public const double UpscaledFactor = 0.75;

    /// <summary>
    /// The ratio ArtCNN gates on: the smaller of the horizontal and vertical
    /// output-to-source ratios. 1 is returned for unknown geometry, which reads
    /// as "not upscaled" and so leaves the slider untouched.
    /// </summary>
    public static double ScaleRatio(
        double sourceWidth, double sourceHeight, double outputWidth, double outputHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || outputWidth <= 0 || outputHeight <= 0)
            return 1.0;

        return Math.Min(outputWidth / sourceWidth, outputHeight / sourceHeight);
    }

    /// <summary>
    /// The same ratio for a picture a frame generator rendered smaller. Both
    /// generators stay at their inference resolution and let mpv scale the
    /// result up (`RifeFrameGenerator`'s "stay at the inference resolution"), so
    /// the frame ArtCNN's guard compares is <c>source × renderScale</c>, not the
    /// file's own size: a 4K title generated at 0.65× on a 4K panel is a 1.54x
    /// upscale and does run ArtCNN, even though file-to-panel is 1.0.
    /// </summary>
    public static double DeliveredRatio(
        double sourceWidth, double sourceHeight, double renderScale,
        double outputWidth, double outputHeight)
    {
        var scale = renderScale > 0 ? Math.Min(renderScale, 1.0) : 1.0;
        return ScaleRatio(
            sourceWidth * scale, sourceHeight * scale, outputWidth, outputHeight);
    }

    /// <summary>Whether the ArtCNN pass runs at this ratio (strict, as the shader tests it).</summary>
    public static bool ArtCnnRuns(double scaleRatio) => scaleRatio > ArtCnnRatio;

    /// <summary>
    /// The slider position the chain actually uses: the slider itself on a title
    /// shown at native size, and the slider scaled by the measured ArtCNN
    /// compensation once the chain upscales.
    /// </summary>
    public static int Resolve(int manualPercent, double scaleRatio)
    {
        var target = Math.Clamp(manualPercent, 0, 100);
        if (!ArtCnnRuns(scaleRatio))
            return target;

        return (int)Math.Round(target * UpscaledFactor, MidpointRounding.AwayFromZero);
    }

    /// <summary>One line for the log: what the slider resolved to and why.</summary>
    public static string Describe(int manualPercent, double scaleRatio)
    {
        var resolved = Resolve(manualPercent, scaleRatio);
        return ArtCnnRuns(scaleRatio)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{resolved} (from {manualPercent} x {UpscaledFactor:0.##}, {scaleRatio:0.##}x upscale)")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{resolved} (from {manualPercent}, {scaleRatio:0.##}x upscale)");
    }
}
