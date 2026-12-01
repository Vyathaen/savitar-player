using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace SavitarPlayer.Services;

/// <summary>
/// Applies the display-side shader chain: the ArtCNN upscale refinement plus
/// adaptive sharpening whose strength comes from the existing 0-100 sharpness
/// slider. Pre-shaders (deband) stay ahead of it in the chain and trailing
/// shaders (HDR display correction) are appended after it, because OUTPUT hooks
/// execute in list order.
///
/// Stage placement is fixed by mpv/libplacebo and the order below is the one
/// it actually runs: deband happens while the planes are read, before any
/// scaling; ArtCNN hooks LUMA and only generates its passes when the output is
/// more
/// than 1.3x the delivered frame; adaptive-sharpen and the HDR trim hook
/// OUTPUT, in list order, before libplacebo's dither. Both resolution guards
/// read the size of the frame the renderer was handed - which with
/// <c>--vf=vapoursynth</c> is the generated frame, not the file's source - so
/// they follow the RIFE/SVPflow render scale automatically.
///
/// ArtCNN C4F16 is a small CNN luma doubler for content at roughly half the
/// display resolution; it refines mpv's own upscaler instead of replacing it,
/// so the base scaler can stay a good one - <c>ewa_lanczos</c> with the
/// 0.981251 blur of ewa_lanczossharp - and the sharpening is a separate,
/// content-adaptive pass. This replaced the FSR 1.0 (EASU + RCAS) stack, whose
/// EASU *replaced* mpv's scaler, forcing <c>scale=bilinear</c> and accepting
/// its painterly edge reconstruction at fractional ratios (a 0.65x RIFE render
/// fed to a 4K display is a 1.54x scale, exactly where EASU is least
/// convincing). SSimSuperRes was the first tier of this chain and was removed
/// on the user's verdict that ArtCNN is visibly better; only one refinement
/// pass ships now.
/// </summary>
public sealed class UpscaleShaderService
{
    private const string SharpenResource = "SavitarPlayer.Assets.AdaptiveSharpen.glsl";
    private const string ArtCnnResource = "SavitarPlayer.Assets.ArtCNN_C4F16.glsl";

    /// <summary>Shader file name written into the cache directory.</summary>
    private const string ArtCnnFileName = "ArtCNN_C4F16.glsl";

    /// <summary>
    /// Base upscaler used while the chain is active. ArtCNN builds on it rather
    /// than replacing it, so it should be a good one: ewa_lanczos with
    /// libplacebo's ewa_lanczossharp blur.
    /// </summary>
    private const string BaseScaler = "ewa_lanczos";

    /// <summary>The same blur factor libplacebo uses for ewa_lanczossharp.</summary>
    private const double BaseScalerBlur = 0.981251;

    /// <summary>
    /// Sharpness 100 maps here. adaptive-sharpen's documentation calls 0.3-2.0
    /// the sensible range, but the top of this slider has to reach what the old
    /// RCAS control did at 100 (three times AMD's reference strength), so the
    /// mapping deliberately runs past it; from about 2.5 the halos around hard
    /// edges start to show, which is the same trade the RCAS slider offered.
    /// </summary>
    private const double MaxCurveHeight = 3.0;

    /// <summary>
    /// PQ-mode strength at and below the knee. Measured on two real frames at
    /// slider 100 (`bench/pq-sharpen.py --match-pq`): the PQ path's 0-1 nit
    /// local-contrast gain was +111.7 % against SDR's +34.0 % on the dark demo
    /// and +36.7 % against +18.4 % on the bright film. Holding the correction at
    /// 0.4 there reads +29.6 % / +18.8 % against the same SDR +29.8 % / +18.4 %,
    /// with the 1-100 nit bands within a point of SDR on both frames.
    /// </summary>
    public const double PqStrengthFloor = 0.4;

    /// <summary>Below this many nits the PQ curve is held at the floor.</summary>
    public const double PqKneeLowNits = 0.2;

    /// <summary>At and above this many nits the PQ correction is full strength:
    /// the 1-300 nit bands already measured within a few points of SDR (45.2 %
    /// vs 44.1 %, 46.8 % vs 46.2 %, 42.8 % vs 42.7 % on the bright film).</summary>
    public const double PqKneeHighNits = 1.0;

    private readonly string _sharpenTemplate;
    private readonly string _artCnnTemplate;
    private readonly string _directory;

    public UpscaleShaderService()
    {
        _directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SavitarPlayer",
            "shaders");
        Directory.CreateDirectory(_directory);

        _sharpenTemplate = ReadResource(SharpenResource);
        _artCnnTemplate = ReadResource(ArtCnnResource);

        CleanupOldShaders();
    }

    /// <summary>
    /// Slider 0-100 to adaptive-sharpen's <c>curve_height</c>, 0 to 3.0. 0 is a
    /// real bypass: the shader is left out of the chain entirely, because
    /// curve_height 0 still runs the pass and only cancels the correction.
    /// </summary>
    public static double SharpnessPercentToCurveHeight(int percent)
        => Math.Clamp(percent, 0, 100) / 100.0 * MaxCurveHeight;

    /// <summary>
    /// The multiplier the PQ path applies to <see cref="SharpnessPercentToCurveHeight"/>
    /// at a given luminance. Mirrors the branch in AdaptiveSharpen.glsl (whose
    /// constants are written from these same fields), so the status line and the
    /// checks can state the curve without guessing at the shader's maths.
    /// </summary>
    public static double PqStrengthScale(double nits)
    {
        var t = Math.Clamp(
            (nits - PqKneeLowNits) / (PqKneeHighNits - PqKneeLowNits), 0, 1);
        var smooth = t * t * (3 - 2 * t);
        return PqStrengthFloor + (1 - PqStrengthFloor) * smooth;
    }

    /// <summary>
    /// Writes the sharpening pass with this slider position baked in. Each
    /// position gets its own path because mpv caches compiled shaders by path,
    /// so rewriting one shared file can leave the old program active.
    /// </summary>
    public string WriteSharpnessShader(int sharpnessPercent, bool pqSignal = false)
    {
        var percent = Math.Clamp(sharpnessPercent, 0, 100);
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var text = Regex.Replace(
            _sharpenTemplate,
            @"#define\s+curve_height\s+[0-9.]+",
            "#define curve_height    " + SharpnessPercentToCurveHeight(percent)
                .ToString("0.####", culture));

        // The PQ branch and its three constants come from the same fields the
        // tests read, so the shader cannot drift from the stated mapping.
        text = Regex.Replace(text, @"#define\s+pq_signal\s+\d",
            "#define pq_signal       " + (pqSignal ? 1 : 0));
        text = Regex.Replace(text, @"#define\s+pq_floor\s+[0-9.]+",
            "#define pq_floor        " + PqStrengthFloor.ToString("0.####", culture));
        text = Regex.Replace(text, @"#define\s+pq_knee_low\s+[0-9.]+",
            "#define pq_knee_low     " + PqKneeLowNits.ToString("0.####", culture));
        text = Regex.Replace(text, @"#define\s+pq_knee_high\s+[0-9.]+",
            "#define pq_knee_high    " + PqKneeHighNits.ToString("0.####", culture));

        // A separate path keeps mpv's compiled-shader cache from ever serving
        // the SDR program for a PQ signal (the cache is keyed by path).
        var name = $"adaptive-sharpen-{percent:000}" + (pqSignal ? "-pq" : "") + ".glsl";
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    public async Task ApplyAsync(
        MpvClient mpv,
        bool enabled,
        int sharpnessPercent,
        IReadOnlyList<string>? preShaderPaths = null,
        IReadOnlyList<string>? postShaderPaths = null,
        bool pqSignal = false,
        bool cheap = false)
    {
        if (cheap)
        {
            // Light path for a share on a weak PC. A share sends the source
            // untouched, so the only place its cost can be cut is here: plain
            // bilinear scaling and no shader chain at all. ArtCNN, adaptive
            // sharpen and ewa_lanczos are what a 4K share spends its GPU time on
            // (the measured laptop sat at 93-96 % 3D while dropping five frames
            // a second), and none of them is worth a stuttering picture.
            await mpv.SetPropertyAsync("scale", "bilinear");
            await mpv.SetPropertyAsync("scale-blur", 1.0);
            await mpv.SetPropertyAsync("cscale", "bilinear");
            await mpv.SetPropertyAsync("dscale", "bilinear");
            await mpv.SetPropertyAsync("glsl-shaders", System.Array.Empty<string>());
            return;
        }

        // ArtCNN builds on mpv's scaler, so leave it at a good one and only
        // drop back to plain Lanczos when the chain is off.
        await mpv.SetPropertyAsync("scale", enabled ? BaseScaler : "lanczos");
        await mpv.SetPropertyAsync("scale-blur", enabled ? BaseScalerBlur : 1.0);
        await mpv.SetPropertyAsync("cscale", "lanczos");
        await mpv.SetPropertyAsync("dscale", "lanczos");

        var shaders = new List<string>();
        if (preShaderPaths is not null)
        {
            foreach (var path in preShaderPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    shaders.Add(path);
            }
        }

        if (enabled)
        {
            shaders.Add(WriteArtCnnShader());

            if (sharpnessPercent > 0)
                shaders.Add(WriteSharpnessShader(sharpnessPercent, pqSignal));
        }

        // Trailing passes are deliberately last: they hook OUTPUT too, so list
        // order is execution order, and whatever they adjust should be the final
        // operation before dither.
        if (postShaderPaths is not null)
        {
            foreach (var path in postShaderPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    shaders.Add(path);
            }
        }

        // One atomic set avoids mpv briefly running with an empty chain.
        await mpv.SetPropertyAsync("glsl-shaders", shaders.ToArray());
    }

    private string WriteArtCnnShader()
        => WriteStatic(ArtCnnFileName, _artCnnTemplate);

    private string WriteStatic(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded shader {name} was not found.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private void CleanupOldShaders()
    {
        // Startup housekeeping: the FSR stack, the removed SSimSuperRes pass, the
        // removed HDR white-point trim and the strength variants are never
        // referenced again, and stale strength variants would otherwise
        // accumulate one file per slider position ever used.
        foreach (var path in Directory.EnumerateFiles(_directory, "FSR*.glsl")
                     .Concat(Directory.EnumerateFiles(_directory, "SSimSuperRes.glsl"))
                     .Concat(Directory.EnumerateFiles(_directory, "HDRCorrection.glsl"))
                     .Concat(Directory.EnumerateFiles(_directory, "adaptive-sharpen-*.glsl")))
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup; the chain still applies below.
            }
        }
    }
}
