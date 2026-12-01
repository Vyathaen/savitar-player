namespace SavitarPlayer.Services;

/// <summary>
/// How the presentation rate relates to the source. Every generating mode now
/// presents at a whole-number multiple of the source rate, or at exactly the
/// display refresh, and never at a fraction of the refresh.
///
/// A fraction is what the old FPS slider offered (`154 ÷ 4 = 38.5 fps` on a
/// 23.976 fps film). That rate is not a multiple of the source, so no output
/// frame lands on a source frame's timestamp: RIFE synthesizes every one of the
/// 38.5 frames per second, and the real frame that should have been shown
/// untouched is replaced by an interpolated one - a slightly softer picture at
/// a higher GPU cost. An integer multiple puts every second (or third, or
/// fourth) output frame exactly on a source frame, so the source frames pass
/// through and only the gaps are synthesized: `2×` on 24p generates 24 frames
/// per second instead of 38.5, and shows the 24 original frames as they were
/// mastered.
/// </summary>
public enum FrameRatePreset
{
    /// <summary>2× the source rate - the lowest-load, universal choice.</summary>
    Double = 0,

    /// <summary>3× the source rate.</summary>
    Triple = 1,

    /// <summary>4× the source rate - the cap, for high-refresh and VRR panels.</summary>
    Quadruple = 2,

    /// <summary>
    /// Exactly the display refresh. Not a multiple of the source on most films,
    /// so every frame is synthesized; it exists for fixed-refresh panels where
    /// a strict 1:1 VSync lock matters more than the extra work.
    /// </summary>
    MatchHz = 3
}

/// <summary>One offered rate: the preset, the rate it produces, and its multiple.</summary>
public sealed record RatePresetOption(FrameRatePreset Preset, double Rate, int Multiple)
{
    /// <summary>
    /// Exact source multiple (2, 3 or 4), or 0 when the rate is the display
    /// refresh instead. The generators use it to write an exact rational rate
    /// (<c>fps_num = source_num × multiple</c>) so the source frames really do
    /// land on whole output timestamps.
    /// </summary>
    public int SourceMultiple => Multiple;
}

public sealed record FrameGenerationPlan(
    double SourceFps,
    int SyncInterval,
    double DisplayFps,
    FrameGenerationMode Mode,
    string? Note = null)
{
    /// <summary>True when any intermediate frames are generated.</summary>
    public bool Interpolation => Mode != FrameGenerationMode.Off;

    public bool IsAdvanced => Mode == FrameGenerationMode.Advanced;

    public bool IsSvpFlow => Mode == FrameGenerationMode.SvpFlow;

    /// <summary>True when open-svpflow renders on the GPU.</summary>
    public bool SvpFlowUseGpu { get; init; } = true;

    /// <summary>The chosen rate preset.</summary>
    public FrameRatePreset RatePreset { get; init; } = FrameRatePreset.Double;

    /// <summary>
    /// Exact source multiple of the presentation rate (2, 3 or 4), or 0 when
    /// the rate is the display refresh rather than a multiple of the source.
    /// </summary>
    public int SourceMultiple => RatePreset == FrameRatePreset.MatchHz
        ? 0
        : (int)RatePreset + 2;

    /// <summary>Presentation rate divided by source rate.</summary>
    public double EffectiveMultiplier => SourceFps > 0.01 ? DisplayFps / SourceFps : 1;

    /// <summary>Internal RIFE render scale (fraction of source size) used for Advanced.</summary>
    public double RifeScale { get; init; } = RifeTuningService.DefaultScale;

    /// <summary>GPU thread count used for Advanced inference.</summary>
    public int RifeThreads { get; init; } = RifeTuningService.DefaultThreads;

    /// <summary>
    /// Internal open-svpflow render scale (fraction of the source size). The
    /// script renders Super/Analyse/SmoothFps at this size and mpv's GPU scaler
    /// restores the display size, exactly like the RIFE path.
    /// </summary>
    public double SvpFlowScale { get; init; } = 1.0;

    /// <summary>
    /// Vulkan device RIFE should run on, or -1 to leave ncnn on its default.
    /// </summary>
    public int RifeDeviceIndex { get; init; } = -1;

    public string DetailLabel => Mode switch
    {
        FrameGenerationMode.Advanced => SourceMultiple > 0
            ? $"{DisplayFps:0.##} fps · {SourceMultiple}× source · Quality · RIFE 4.25 · {RifeScale:0.##}× render"
            : $"{DisplayFps:0.##} fps · display rate · Quality · RIFE 4.25 · {RifeScale:0.##}× render",
        FrameGenerationMode.SvpFlow => SourceMultiple > 0
            ? $"{DisplayFps:0.##} fps · {SourceMultiple}× source · Performance " +
              $"{(SvpFlowUseGpu ? "GPU" : "CPU")} · {SvpFlowScale:0.##}× render"
            : $"{DisplayFps:0.##} fps · display rate · Performance " +
              $"{(SvpFlowUseGpu ? "GPU" : "CPU")} · {SvpFlowScale:0.##}× render",
        _ => "Source frames · no generation"
    };
}

public static class FrameGenerationPlanner
{
    /// <summary>Highest source multiple offered.</summary>
    public const int MaxFactor = 4;

    /// <summary>
    /// How far the generated picture runs ahead of the audio clock, in seconds.
    ///
    /// Zero, and measured rather than assumed. The VapourSynth wrapper buffers
    /// frames so the filter never stalls, but every frame keeps its media
    /// timestamp and mpv presents it at that timestamp, so the buffering adds
    /// latency, not offset. Capture evidence (2026-11-17): window luma sampled
    /// at 70-120 Hz and indexed by mpv's audio-pts, compared over the same film
    /// window. Off against itself is the reference; Advanced and SVPflow measure
    /// within a few milliseconds of it with no delay applied, while the old
    /// 0.45 s compensation put them 0.450 s behind the sound. A plain mpv run
    /// with --audio-delay=-0.45 measured -0.445 s against --audio-delay=0
    /// (r=0.997), i.e. the whole offset was the compensation. mpv's own
    /// playing_audio_pts() reports the sample actually written to the AO, so it
    /// does see this offset even though avsync reads zero.
    /// </summary>
    public const double GeneratedPictureLeadSeconds = 0.0;

    /// <summary>
    /// Lowest presentation rate the planner will offer. Below this each frame is
    /// held for several refreshes and the result reads as stutter on film.
    /// </summary>
    private const double MinPresentationFps = 35;

    /// <summary>Every preset, in the order the card shows them.</summary>
    public static readonly FrameRatePreset[] AllPresets =
    [
        FrameRatePreset.Double,
        FrameRatePreset.Triple,
        FrameRatePreset.Quadruple,
        FrameRatePreset.MatchHz
    ];

    /// <summary>The source multiple a preset stands for, or 0 for Match Display Hz.</summary>
    public static int MultipleOf(FrameRatePreset preset)
        => preset == FrameRatePreset.MatchHz ? 0 : (int)preset + 2;

    /// <summary>Short button label.</summary>
    public static string LabelOf(FrameRatePreset preset) => preset switch
    {
        FrameRatePreset.Double => "2×",
        FrameRatePreset.Triple => "3×",
        FrameRatePreset.Quadruple => "4×",
        _ => "Match Hz"
    };

    /// <summary>The rate a preset would present at for this source and display.</summary>
    public static double RateOf(FrameRatePreset preset, double sourceFps, double displayFps)
    {
        var multiple = MultipleOf(preset);
        if (multiple > 0)
            return sourceFps > 0.01 ? sourceFps * multiple : 0;

        return displayFps > 0.01 ? displayFps : 60;
    }

    /// <summary>
    /// The presets that are valid for this source and display, slowest first
    /// (2×, 3×, 4×, Match Hz). A preset within half a frame per second of one
    /// already in the list is treated as the same rate and dropped - that is
    /// what keeps `Match Hz` off a 60 Hz panel whose 2× of 29.97 fps already
    /// lands at 59.94. A multiple is dropped when it lands at or below
    /// the source rate, above the 4× cap, above the display refresh, or below
    /// the stutter floor - which is what keeps a 60 Hz fixed panel to `2×` and
    /// Match Hz while a 144 Hz panel also gets `3×` and `4×`. A Match Hz rate
    /// that lands on a multiple (48 Hz display, 24p source) is dropped as a
    /// duplicate. With no source rate loaded only Match Hz is well defined.
    /// </summary>
    public static IReadOnlyList<RatePresetOption> GetRatePresets(
        double sourceFps,
        double displayFps)
    {
        if (displayFps <= 0.01)
            displayFps = 60;

        var hasSource = sourceFps > 0.01;
        var options = new List<RatePresetOption>(AllPresets.Length);
        foreach (var preset in AllPresets)
        {
            var multiple = MultipleOf(preset);
            if (multiple > 0 && !hasSource)
                continue;

            var rate = RateOf(preset, sourceFps, displayFps);
            if (rate < MinPresentationFps)
                continue;
            if (hasSource && (rate < sourceFps * 1.02 || rate > sourceFps * MaxFactor))
                continue;
            // Presenting faster than the panel refreshes would only repeat frames.
            if (rate > displayFps * 1.001)
                continue;
            if (options.Any(option => Math.Abs(option.Rate - rate) < 0.5))
                continue;

            options.Add(new RatePresetOption(preset, rate, multiple));
        }

        return options;
    }

    /// <summary>
    /// Maps the stored preset onto one that is valid here, so a saved `4×` on a
    /// 60 Hz panel falls back to the closest rate it can actually present
    /// instead of silently doing nothing. Order of preference: the stored
    /// preset itself, then the nearest rate (slower wins a tie).
    /// </summary>
    public static RatePresetOption ResolvePreset(
        IReadOnlyList<RatePresetOption> options,
        FrameRatePreset preferred,
        double sourceFps,
        double displayFps)
    {
        if (options.Count == 0)
            return new RatePresetOption(preferred, 0, MultipleOf(preferred));

        var exact = options.FirstOrDefault(option => option.Preset == preferred);
        if (exact is not null)
            return exact;

        var wanted = RateOf(preferred, sourceFps, displayFps);
        return options
            .OrderBy(option => Math.Abs(option.Rate - wanted))
            .ThenBy(option => option.Rate)
            .First();
    }

    /// <summary>
    /// Builds the single frame-generation plan used by the player.
    ///
    /// Both generating modes present at the rate preset chosen on the card (or
    /// the closest valid one) at the internal render scale chosen with the
    /// Resolution slider. Both honour their preset as far as the panel can
    /// physically show it and go no further, so each takes exactly the rate the
    /// card asked for and the drop counter is the only real limit. When a
    /// generator cannot be used at all - runtime missing, or no usable rate
    /// above the source - the plan is Off rather than a different generator: the
    /// two fallback modes were removed because they looked worse than plain
    /// source frames.
    /// </summary>
    public static FrameGenerationPlan Create(
        double sourceFps,
        double currentDisplayFps,
        FrameGenerationMode mode,
        bool advancedAvailable,
        int videoWidth = 0,
        int videoHeight = 0,
        double rifeScale = RifeTuningService.DefaultScale,
        FrameRatePreset ratePreset = FrameRatePreset.Double,
        bool svpFlowAvailable = false,
        bool svpFlowUseGpu = true,
        double svpFlowScale = 1.0,
        FrameRatePreset svpFlowRatePreset = FrameRatePreset.Quadruple)
    {
        if (currentDisplayFps <= 0.01)
            currentDisplayFps = 60;

        if (mode == FrameGenerationMode.Off || sourceFps <= 0.01)
        {
            return new FrameGenerationPlan(
                sourceFps,
                1,
                currentDisplayFps,
                FrameGenerationMode.Off);
        }

        var effectiveMode = mode;
        string? note = null;

        if (mode == FrameGenerationMode.Advanced && !advancedAvailable)
        {
            effectiveMode = FrameGenerationMode.Off;
            note = "AI runtime unavailable · playing source frames";
        }
        else if (mode == FrameGenerationMode.SvpFlow && !svpFlowAvailable)
        {
            effectiveMode = FrameGenerationMode.Off;
            note = "Performance is unavailable here · open-svpflow runtime missing · playing source frames";
        }

        if (effectiveMode == FrameGenerationMode.Advanced)
            return CreateAdvanced(
                sourceFps, currentDisplayFps, rifeScale, ratePreset, note);

        if (effectiveMode == FrameGenerationMode.SvpFlow)
        {
            return CreateSvpFlow(
                sourceFps,
                currentDisplayFps,
                videoWidth,
                videoHeight,
                svpFlowUseGpu,
                svpFlowScale,
                svpFlowRatePreset,
                note);
        }

        return new FrameGenerationPlan(
            sourceFps, 1, currentDisplayFps, FrameGenerationMode.Off, note);
    }

    private static FrameGenerationPlan CreateAdvanced(
        double sourceFps,
        double displayFps,
        double scale,
        FrameRatePreset preferred,
        string? note)
    {
        var options = GetRatePresets(sourceFps, displayFps);
        if (options.Count == 0)
        {
            // No multiple fits the panel and none of them is presentable.
            return new FrameGenerationPlan(
                sourceFps,
                1,
                displayFps,
                FrameGenerationMode.Off,
                note ?? "No presentation rate fits this panel · playing source frames");
        }

        var choice = ResolvePreset(options, preferred, sourceFps, displayFps);
        var tuning = RifeTuningService.Resolve(scale);

        return new FrameGenerationPlan(
            sourceFps,
            SyncIntervalFor(displayFps, choice.Rate),
            choice.Rate,
            FrameGenerationMode.Advanced,
            note)
        {
            RatePreset = choice.Preset,
            RifeScale = tuning.Scale,
            RifeThreads = tuning.Threads,
            RifeDeviceIndex = tuning.DeviceIndex,
        };
    }

    /// <summary>
    /// Builds the open-svpflow plan at the chosen internal scale. The rate is
    /// exactly the preset the user picked, filtered only by what the panel can
    /// physically present - there is no throughput veto and no projected
    /// figure. The plan is logged, the card shows the rate in use, and the drop
    /// counter is the real limit. (The old automatic refusal protected against a
    /// 4K film drifting behind the audio, but it also hid the true ceiling from
    /// the person tuning it.)
    /// </summary>
    private static FrameGenerationPlan CreateSvpFlow(
        double sourceFps,
        double displayFps,
        int width,
        int height,
        bool useGpu,
        double scale,
        FrameRatePreset preferred,
        string? note)
    {
        var renderScale = RifeTuningService.ClampScale(scale);
        var (internalWidth, internalHeight) =
            RifeTuningService.InternalSize(width, height, renderScale);
        var options = GetRatePresets(sourceFps, displayFps);

        if (options.Count == 0)
        {
            return new FrameGenerationPlan(
                sourceFps,
                1,
                displayFps,
                FrameGenerationMode.Off,
                note ?? "no presentable rate above the source for this panel · " +
                        "playing source frames");
        }

        var choice = ResolvePreset(options, preferred, sourceFps, displayFps);

        AppLog.Write($"svpflow plan: {width}x{height} -> " +
                     $"{internalWidth}x{internalHeight} ({renderScale:0.##}x) " +
                     $"{(useGpu ? "GPU" : "CPU")} " +
                     $"target={choice.Rate:0.##}fps " +
                     $"({LabelOf(choice.Preset)})");

        return new FrameGenerationPlan(
            sourceFps,
            SyncIntervalFor(displayFps, choice.Rate),
            choice.Rate,
            FrameGenerationMode.SvpFlow,
            note)
        {
            RatePreset = choice.Preset,
            SvpFlowUseGpu = useGpu,
            SvpFlowScale = renderScale,
        };
    }

    /// <summary>
    /// How many display refreshes each presented frame covers, rounded. Purely
    /// informational now: the rate itself is exact, so nothing is derived from
    /// this figure.
    /// </summary>
    private static int SyncIntervalFor(double displayFps, double rate)
        => rate > 0.01 ? Math.Max(1, (int)Math.Round(displayFps / rate)) : 1;
}
