using System.Globalization;
using System.IO;
using System.Text;

namespace SavitarPlayer.Services;

/// <summary>
/// Writes the VapourSynth script that drives open-svpflow: svpflow1 for the
/// motion search (Super + Analyse) and svpflow2 for SmoothFps rendering. It is a
/// drop-in reimplementation of SVPFlow in Rust, and it takes the same JSON
/// parameter strings.
///
/// There used to be three presets. Medium and Quality were measured against
/// this one - on a 4K film, scoring interpolated frames against the real frames
/// they replace - and neither came out better (Quality was 0.0520 mean luma
/// error against 0.0513, and slower), while this coarser, cheaper search with a
/// light artefacts mask scored best and runs fastest. So only the one recipe is
/// left. What that comparison never covered is the GPU: those presets ran on the
/// CPU, and the card spends most of a film idle, so the search got finer there
/// first; the CPU path was measured holding 4K at the same rate afterwards and
/// now uses it too (see <see cref="GetOptions"/>). The mask and scene handling are
/// unchanged - a heavier mask, occlusion failure detection and a still-frame
/// mask (open-svpflow's `still`) all measured equal or worse.
///
/// The plugins sit beside the RIFE plugin in the bundled runtime and expose the
/// svp1/svp2 namespaces, so VapourSynth's plugin autoload finds them. The CPU
/// path runs the whole chain on the CPU; the GPU path moves the rendering (and
/// part of the motion search) onto the GPU.
/// </summary>
public static class SvpFlowFrameGenerator
{
    public static string RuntimeRoot => RifeFrameGenerator.RuntimeRoot;

    public static string GetPluginDirectory(string runtimeRoot)
        => Path.Combine(
            runtimeRoot,
            "Lib",
            "site-packages",
            "vapoursynth",
            "plugins");

    public static string GetPluginPath(string runtimeRoot, string file)
        => Path.Combine(GetPluginDirectory(runtimeRoot), file);

    public static bool IsAvailable(string? runtimeRoot = null)
    {
        runtimeRoot ??= RuntimeRoot;
        return File.Exists(RifeFrameGenerator.GetVsscriptPath(runtimeRoot)) &&
               File.Exists(GetPluginPath(runtimeRoot, "svpflow1_vs.dll")) &&
               File.Exists(GetPluginPath(runtimeRoot, "svpflow2_vs.dll"));
    }

    /// <summary>
    /// The Super options and the Analyse options for a path.
    ///
    /// The GPU path searches 8-pixel blocks at quarter-pel with a SATD cost, and
    /// the cards' idle time pays for it. Measured on a 12 s fast-motion scene of a
    /// 4K film, decimated to half rate and interpolated back so every synthesised
    /// frame can be scored against the real one it replaced: mean luma RMSE 4.295
    /// -> 4.095 and SSIM 0.96030 -> 0.96160 against 16-pixel half-pel blocks. The
    /// finer field is what reduces the smearing in fast motion; the subpel Super
    /// only accounts for 4.276 and the block size for 4.133 on their own. Cost is
    /// 1.74x the search time (133 frames: 456 -> 794 ms of filter time, GPU), and
    /// a 3840x1600 film still holds its 48 fps target with no drops.
    ///
    /// The CPU path uses the same search, with one difference the renderer
    /// forces: it rejects an odd overlap ("overlap must be even with CPU
    /// rendering"), so CPU blocks overlap by 2 eighths instead of the GPU's 1.
    /// That value was measured inside the shipped recipe's bracket - overlap 1
    /// scored 4.095 and overlap 3 scored 4.129, both better than the old
    /// 16-pixel half-pel search's 4.295 - so the quality carries over. What had
    /// to be measured was the cost, and it fits: a 3840x2160 film at 1.0x render
    /// and 2x (47.95 fps) held `drops=0` across five consecutive sync reports
    /// (90 s), using 24-44% CPU against 10% for the old search, because 4K
    /// decode runs on the GPU's video engine. A 3840x1600 film held at 21-25%.
    /// </summary>
    public static (string Super, string Analyse) GetOptions(bool useGpu)
    {
        if (useGpu)
        {
            return (
                "{pel:2,gpu:1}",
                "{block:{w:8,overlap:1}," +
                "main:{search:{coarse:{distance:-1,trymany:true," +
                "bad:{sad:2000},satd:true}}}}");
        }

        // Overlap is expressed in eighths of the block, must be 0-3, and must be
        // even for the CPU renderer.
        return (
            "{pel:2,gpu:0}",
            "{block:{w:8,overlap:2}," +
            "main:{search:{coarse:{distance:-1,trymany:true," +
            "bad:{sad:2000},satd:true}}}}");
    }

    public static string BuildScript(
        double targetFps,
        double sourceFps,
        bool useGpu,
        string? colorMatrix,
        string? colorRange,
        int sourceMultiple = 0,
        double scale = 1.0)
    {
        var (sourceNum, sourceDen) = RationalizeSourceFps(sourceFps);
        var internalScaleText = RifeTuningService.ClampScale(scale)
            .ToString("0.####", CultureInfo.InvariantCulture);
        // A whole-number multiple of the source rate is written as an exact
        // rational, so the output timesteps land on source frames and SmoothFps
        // passes those through instead of rendering a new frame for every one.
        var multiple = Math.Clamp(sourceMultiple, 0, FrameGenerationPlanner.MaxFactor);
        var (targetNum, targetDen) = multiple >= 2
            ? (sourceNum * multiple, sourceDen)
            : Rationalize(targetFps);
        var (superOptions, analyseOptions) = GetOptions(useGpu);
        var matrix = MapMatrix(colorMatrix);
        var range = string.Equals(colorRange, "full", StringComparison.OrdinalIgnoreCase)
            ? "full"
            : "limited";
        var rgbMatrix = string.Equals(matrix, "rgb", StringComparison.Ordinal)
            ? "709"
            : matrix;
        // The mask is SVP's artefacts-masking: "cover" is how strongly
        // interpolated pixels are held back where the flow is uncertain, "area"
        // the smallest region that gets masked. A light mask scored best here -
        // a heavier one was slightly worse (0.0517-0.0520 against 0.0514 mean
        // luma error) because it falls back to real frames more often.
        //
        // Deliberately no `gpu` key here: asking SVP2 to render on the card
        // crashed the Radeon driver on this machine (gfx1100) during playback.
        // The Super and Analyse stages keep their own gpu flag - that path is
        // stable - while the blend stage stays on the CPU.
        var smoothOptions =
            "{rate:{num:" + targetNum.ToString(CultureInfo.InvariantCulture) +
            ",den:" + targetDen.ToString(CultureInfo.InvariantCulture) +
            ",abs:true},algo:23" +
            ",mask:{cover:80,area:0,area_sharp:1.2}," +
            "scene:{blend:true,mode:0,limits:{blocks:50}}}";

        // SVPflow works on 8-bit YUV in the source pixel format and supports I444
        // natively, so the conversion keeps chroma and the source matrix instead
        // of dropping to 4:2:0.
        //
        // Anything that is not already YUV420P8/YUV444P8 has to be converted:
        // SVSuper rejects every other format outright ("Clip must be YUV420P8
        // or YUV444P8"), which is what made a 10-bit HDR source fail instantly
        // while 8-bit SDR sources worked. A 4:2:0 source stays 4:2:0 - only the
        // depth changes - and everything else (4:2:2, 4:4:4, 16-bit) goes to
        // 4:4:4 so no chroma is thrown away. The conversion is undone after
        // SmoothFps, so mpv's colour pipeline still sees the source's own
        // format and depth.
        var svpIs8Bit420Or444 =
            "clip.format.id == vs.YUV420P8 or clip.format.id == vs.YUV444P8";
        var svpTarget = "YUV444P8";
        return $"""
import vapoursynth as vs

core = vs.core
clip = video_in

# SmoothFps needs a constant source rate on the filter node.
clip = core.std.AssumeFPS(
    clip,
    fpsnum={sourceNum.ToString(CultureInfo.InvariantCulture)},
    fpsden={sourceDen.ToString(CultureInfo.InvariantCulture)},
)

# Super, Analyse and SmoothFps all run at a fraction of the source size; mpv's
# GPU scaler restores the display size afterwards, exactly like the RIFE path.
# Even dimensions keep the ratio exact, and the same formula lives in
# RifeTuningService.InternalSize so the card and the script agree on the pixel
# count.
internal_scale = {internalScaleText}
int_w = max(64, int(round(clip.width * internal_scale / 2)) * 2)
int_h = max(64, int(round(clip.height * internal_scale / 2)) * 2)
same_size = int_w == clip.width and int_h == clip.height

if clip.format.color_family == vs.RGB:
    work = core.resize.Bicubic(
        clip,
        int_w,
        int_h,
        format=vs.YUV444P8,
        matrix_s="{rgbMatrix}",
        range_in_s="full",
        range_s="{range}",
    )
elif {svpIs8Bit420Or444}:
    work = clip if same_size else core.resize.Bicubic(clip, int_w, int_h)
else:
    # SVSuper only accepts 8-bit 4:2:0 or 4:4:4. Keep 4:2:0 subsampling when
    # the source already has it (just drop the depth), otherwise go to 4:4:4 so
    # a 4:2:2 or 4:4:4 source does not lose chroma on the way in.
    narrow = (
        vs.YUV420P8
        if clip.format.subsampling_w == 1 and clip.format.subsampling_h == 1
        else vs.{svpTarget}
    )
    work = core.resize.Bicubic(clip, int_w, int_h, format=narrow)

# svpflow1 prepares the multi-level super clip and the forward/backward motion
# vectors; svpflow2 renders the interpolated timesteps from them.
super = core.svp1.Super(work, "{superOptions}")
vectors = core.svp1.Analyse(super["clip"], super["data"], work, "{analyseOptions}")
out = core.svp2.SmoothFps(
    work,
    super["clip"],
    super["data"],
    vectors["clip"],
    vectors["data"],
    "{smoothOptions}",
)

if clip.format.color_family == vs.RGB:
    # Colour conversion only: the output stays at the internal render size and
    # mpv upscales it, so this never pays a full-resolution Lanczos pass here.
    out = core.resize.Bicubic(
        out,
        format=clip.format.id,
        matrix_in_s="{rgbMatrix}",
        range_in_s="{range}",
        range_s="full",
    )
elif work.format.id != clip.format.id:
    # Undo the depth/subsampling narrowing so mpv gets the source format back.
    out = core.resize.Bicubic(
        out,
        format=clip.format.id,
    )

out.set_output()
""";
    }

    /// <summary>
    /// Matches common broadcast/film rates exactly so the render never
    /// accumulates a fractional-frame cadence error.
    /// </summary>
    private static (int Num, int Den) RationalizeSourceFps(double fps)
    {
        if (fps > 0.01)
        {
            foreach (var rate in KnownRates)
            {
                if (Math.Abs(fps - rate.Value) <= 0.02)
                    return (rate.Num, rate.Den);
            }
        }

        return Rationalize(fps);
    }

    private static (int Num, int Den) Rationalize(double fps)
    {
        if (fps <= 0.01)
            fps = 24.0;

        var numerator = (long)Math.Round(fps * 1000.0);
        var denominator = 1000L;
        var divisor = GreatestCommonDivisor(numerator, denominator);
        numerator /= divisor;
        denominator /= divisor;
        return ((int)numerator, (int)denominator);
    }

    private static long GreatestCommonDivisor(long a, long b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            var remainder = a % b;
            a = b;
            b = remainder;
        }

        return a == 0 ? 1 : a;
    }

    private static readonly (double Value, int Num, int Den)[] KnownRates =
    [
        (24000.0 / 1001.0, 24000, 1001),
        (30000.0 / 1001.0, 30000, 1001),
        (48000.0 / 1001.0, 48000, 1001),
        (60000.0 / 1001.0, 60000, 1001),
        (120000.0 / 1001.0, 120000, 1001),
        (24.0, 24, 1),
        (25.0, 25, 1),
        (30.0, 30, 1),
        (48.0, 48, 1),
        (50.0, 50, 1),
        (60.0, 60, 1),
        (72.0, 72, 1),
        (75.0, 75, 1),
        (90.0, 90, 1),
        (100.0, 100, 1),
        (120.0, 120, 1),
        (144.0, 144, 1)
    ];

    /// <summary>Maps mpv's colour matrix name onto VapourSynth's resize names.</summary>
    private static string MapMatrix(string? matrix)
        => matrix?.Trim().ToLowerInvariant() switch
        {
            "bt709" or "bt.709" => "709",
            "smpte170m" or "bt601" or "bt.601" => "170m",
            "bt470bg" or "bt.470bg" => "470bg",
            "smpte240m" or "smpte-240m" or "bt.240m" => "240m",
            "fcc" => "fcc",
            "bt2020nc" or "bt2020" or "bt.2020" => "2020ncl",
            "bt2020c" or "bt2020cl" or "bt.2020-cl" => "2020cl",
            "gbr" or "rgb" => "rgb",
            _ => "709"
        };
}
