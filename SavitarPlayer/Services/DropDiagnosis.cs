using System.Globalization;

namespace SavitarPlayer.Services;

/// <summary>How loudly the dropped-frame box should speak.</summary>
public enum DropSeverity
{
    /// <summary>Nothing is being lost: the box reads as a calm reassurance.</summary>
    Smooth = 0,

    /// <summary>Frames are going missing: amber glow.</summary>
    Warning = 1,

    /// <summary>Playback is visibly broken: red glow.</summary>
    Critical = 2
}

/// <summary>
/// Everything the diagnosis needs, gathered once a second by the window.
///
/// The point of the struct is that the reasoning is pure: the window supplies
/// counters and the features it knows are on, and <see cref="DropDiagnosis"/>
/// decides which one is to blame and what to switch off. That is also what
/// makes the answers testable without mpv.
/// </summary>
public readonly record struct DropSignals(
    /// <summary>Share of frames lost over the recent window, 0-100.</summary>
    double DropPercent,
    /// <summary>Frames lost over the recent window.</summary>
    int DroppedFrames,
    /// <summary>Frames presented over the recent window.</summary>
    int PresentedFrames,
    double CpuPercent,
    double Engine3D,
    double EngineCompute,
    double EngineDecode,
    /// <summary>The media engine's load - the hardware decoder or encoder.</summary>
    double CodecPercent,
    double MemoryPercent,
    /// <summary>Rate the player is presenting at, source rate for no generation.</summary>
    double PresentationFps,
    double SourceFps,
    /// <summary>Whole-number source multiple, or 0 when presenting at the panel's rate.</summary>
    int RateMultiple,
    /// <summary>Internal render scale the generator draws at.</summary>
    double RenderScale,
    FrameGenerationMode Mode,
    /// <summary>True only when the shader chain is actually enlarging the picture.</summary>
    bool Upscaling,
    bool HardwareDecoding,
    string Codec = "--",
    /// <summary>Playback says it is running, yet nothing has been presented for
    /// several seconds. A stalled pipeline reports no drops because it is not
    /// showing anything at all, so the rate alone reads "smooth" while the
    /// picture sits frozen.</summary>
    bool Stalled = false,
    /// <summary>This player's own CPU share, beside the machine-wide figure: a
    /// player burning the CPU itself needs different advice from one that is
    /// losing it to another app.</summary>
    double PlayerCpuPercent = -1,
    /// <summary>Debanding is on, so it shares the 3D engine with the picture
    /// chain and can be the thing that saturates it on a weak GPU.</summary>
    bool DebandEnabled = false,
    /// <summary>A subtitle track is on screen. mpv draws each cue over the
    /// finished frame in the video output, which is 3D engine work at the
    /// output size - so subtitles are a GPU load as well as the CPU load the
    /// CPU branch already knew about.</summary>
    bool SubtitlesShown = false,
    /// <summary>Automatic subtitles are being generated while the film plays:
    /// whisper.cpp on the compute queue when the machine has a Vulkan device,
    /// the CPU otherwise. A pass still running is real load beside playback.</summary>
    bool Transcribing = false,
    /// <summary>This playback is another PC's file over the network (Share), so
    /// frames can also arrive late from outside this machine.</summary>
    bool SharedStream = false,
    /// <summary>mpv's cache-buffering-state, 0-100, or -1 when unknown. A
    /// shared stream at 100 is reading ahead of the network; anything under it
    /// means the picture is waiting on the link.</summary>
    double CacheBuffering = -1)
{
    public bool FrameGeneration => Mode != FrameGenerationMode.Off;

    /// <summary>The GPU engine frame generation and the shader chain both use.</summary>
    public double GpuLoad => Math.Max(Engine3D, EngineCompute);
}

/// <summary>One line of headline, one line of advice, and the reason in the tooltip.</summary>
public readonly record struct DropAdvice(
    DropSeverity Severity,
    string Headline,
    string Advice,
    string Reason);

/// <summary>
/// Turns a set of counters into one sentence naming what to turn off.
///
/// The problem this replaces was a bare "Dropped 41/18,300" in the bottom bar:
/// it told the user that frames were lost, never which feature was spending the
/// machine. The rule here is to suggest a feature only when it is switched on
/// *and* its own engine is the busiest thing on the machine - frame generation
/// and upscaling both live on the 3D engine, so the generator (which multiplies
/// the frame count) is scored above the shader chain, and a saturated decoder or
/// a full CPU or RAM outranks both.
///
/// Every load source the player puts on the machine is a candidate: the
/// generator and the shader chain (3D), subtitles drawn over the frame (3D) and
/// automatic subtitles being transcribed (compute), hardware or software
/// decoding (the video engine or the CPU), and - for a Share - the network
/// itself, which is the one source that is not on this machine at all.
///
/// Thresholds are deliberately conservative. A drop percentage over a window of
/// a few seconds is noisy at the start of a file (one lost frame in sixty is
/// 1.6 %), so the warning needs either a real share of frames or a handful of
/// them, and the box stays calm below that.
/// </summary>
public static class DropDiagnosis
{
    /// <summary>Share of recent frames that turns the box amber.</summary>
    public const double WarningPercent = 0.4;

    /// <summary>Share of recent frames that turns it red.</summary>
    public const double CriticalPercent = 2.5;

    /// <summary>Frames lost in the window before the box speaks at all.</summary>
    private const int WarningFrames = 6;

    /// <summary>Frames lost in the window that always read as critical.</summary>
    private const int CriticalFrames = 45;

    /// <summary>
    /// A candidate must clear this to be named. Everything below it means "no
    /// single feature is obviously spending the machine", and the advice becomes
    /// honest about that instead of blaming something that is idle.
    /// </summary>
    private const double MinimumScore = 0.62;

    /// <summary>
    /// Memory in use at which memory may *explain* a loss - never a caution of
    /// its own. A machine at 91 % can play perfectly and is left alone; the level
    /// only speaks once frames are actually going missing and nothing in the
    /// picture pipeline is near its limit, where the missing headroom for mpv's
    /// cache and the player's buffers is the remaining honest explanation
    /// (0.60.5; before it, this level nagged on every smooth playback).
    /// </summary>
    public const double MemoryWarningPercent = 90;

    public static DropSeverity SeverityOf(in DropSignals signals)
    {
        if (signals.DropPercent >= CriticalPercent ||
            signals.DroppedFrames >= CriticalFrames)
        {
            return DropSeverity.Critical;
        }

        if (signals.DropPercent >= WarningPercent ||
            signals.DroppedFrames >= WarningFrames)
        {
            return DropSeverity.Warning;
        }

        return DropSeverity.Smooth;
    }

    /// <summary>
    /// The box while no picture is moving - which is not the same thing as a
    /// pause the viewer asked for.
    ///
    /// <c>--keep-open=yes</c> leaves mpv paused on the last frame, so a film that
    /// ran out reached the stopped line in exactly the state a click on Pause
    /// does, and the box read "Paused · Playback is stopped": as if the viewer
    /// had stopped it and there was nothing left to do. The end of a file is a
    /// fact worth naming, and the two things anyone wants next are a replay or
    /// the next file (0.60.4).
    /// </summary>
    public static DropAdvice Stopped(bool atEnd)
        => atEnd
            ? new DropAdvice(
                DropSeverity.Smooth,
                "The file ended",
                "Replay it, or pick the next one",
                "The file reached its end. mpv keeps the last frame up, so the " +
                "picture is still there, but nothing is playing.")
            : new DropAdvice(
                DropSeverity.Smooth,
                "Paused",
                "Playback is stopped",
                "Playback is paused, so no frames are being presented.");

    public static DropAdvice Diagnose(in DropSignals signals)
    {
        // A frozen picture outranks every drop rate: nothing is being shown, so
        // there is no rate to report and "smooth" would be a lie.
        if (signals.Stalled)
        {
            // A share can freeze with every engine idle: the frames are not late
            // from the decoder or the generator, they have not arrived over the
            // network yet.
            var stuck = signals.SharedStream
                ? "Check the connection \u2014 the stream is not arriving"
                : signals.FrameGeneration
                    ? "Lower Frame Generation, or switch it off"
                    : "Open the file again";
            return new DropAdvice(
                DropSeverity.Critical,
                signals.SharedStream ? "The stream has stopped" : "Playback is stalled",
                stuck,
                signals.SharedStream
                    ? "Playback is running but no frame has been presented for several seconds, " +
                      (signals.CacheBuffering is >= 0 and < 95
                          ? $"and mpv's cache is at {Pct(signals.CacheBuffering)}: the picture is waiting on the network, not on this machine."
                          : "so the stream from the host has stopped arriving.")
                    : "Playback is running but no frame has been presented for several seconds, " +
                      (signals.FrameGeneration
                          ? "so the generator is not delivering frames at this rate and resolution."
                          : "so the picture has stopped arriving from the decoder."));
        }

        var severity = SeverityOf(signals);
        if (severity == DropSeverity.Smooth)
        {
            // Nothing is being lost, so the box says exactly that. Memory used
            // to add "close other apps to be safe" here on every playback of a
            // machine that simply sits at 91 % - a caution that never earned its
            // place, because memory on its own drops no frame. If it is ever the
            // explanation, it is the explanation for a loss (0.60.5).
            return new DropAdvice(
                DropSeverity.Smooth,
                "No dropped frames",
                "Playback is smooth",
                SmoothReason(signals));
        }

        var best = new Candidate(0, string.Empty, string.Empty);

        void Consider(double score, string advice, string reason)
        {
            if (score > best.Score)
                best = new Candidate(score, advice, reason);
        }

        // Frame generation first: it is the only feature whose cost grows with
        // the rate it is asked for, and it multiplies every frame it touches.
        if (signals.FrameGeneration)
        {
            var load = signals.GpuLoad;
            var score = 0.45
                        + 0.55 * (load / 100.0)
                        + (signals.RateMultiple >= 3 ? 0.08 : 0)
                        + (signals.RenderScale >= 0.85 ? 0.05 : 0);

            var name = signals.Mode == FrameGenerationMode.Advanced
                ? "Frame Generation"
                : "Performance frame generation";
            var target = signals.PresentationFps > 0.01
                ? Fps(signals.PresentationFps)
                : RateText(signals.RateMultiple);
            // On AMD the generator runs on the compute queue rather than 3D, so
            // the sentence names the engine that is actually carrying it.
            var engine = signals.EngineCompute > signals.Engine3D ? "compute engine" : "3D engine";
            var reason = $"{name} is asking for {target} and using {Pct(load)} of the {engine}.";

            // The cheapest lever first, and only then the feature itself: a
            // rate above 2× is halved (same sharpness, fewer frames), then the
            // render scale comes down (same rate, softer picture - 0.65 -> 0.5
            // is 41 % fewer pixels and roughly 1.7x the throughput), and only
            // when both are already at the floor does the generator go off.
            // "Turn it off" is the last resort, not the first sentence.
            var advice =
                signals.RateMultiple > 2
                    ? "Switch Frame Generation to 2× for smooth playback"
                    : signals.RenderScale > 0.5
                        ? "Lower the Frame Generation resolution"
                        : "Turn Frame Generation off for smooth playback";

            Consider(score, advice, reason);
        }

        // The shader chain shares the 3D engine with the generator, so it can
        // only win when frame generation is off or idle.
        if (signals.Upscaling)
        {
            Consider(
                0.28 + 0.55 * (signals.Engine3D / 100.0),
                "Turn Upscaling off for smooth playback",
                $"Upscaling is using {Pct(signals.Engine3D)} of the 3D engine on this {signals.Codec} file.");
        }

        // Debanding runs in the same shader chain, so it is offered only when
        // upscaling is not already the thing filling the 3D engine.
        if (signals.DebandEnabled && !signals.Upscaling)
        {
            Consider(
                0.22 + 0.5 * (signals.Engine3D / 100.0),
                "Turn debanding off for smooth playback",
                $"Debanding is using {Pct(signals.Engine3D)} of the 3D engine on this {signals.Codec} file.");
        }

        // Automatic subtitles transcribe the soundtrack while the film plays:
        // whisper.cpp on the compute queue when the machine has a Vulkan device,
        // the CPU when it does not. That pass is load of its own and it is not
        // part of the picture chain, so nothing else in this list explains it.
        if (signals.Transcribing)
        {
            var onGpu = signals.EngineCompute >= 20;
            Consider(
                0.40 + 0.5 * (signals.EngineCompute / 100.0),
                "Turn automatic subtitles off for smooth playback",
                "Automatic subtitles are being generated on the " +
                (onGpu ? "compute engine" : "CPU") +
                $" (compute {Pct(signals.EngineCompute)}, CPU {Pct(signals.CpuPercent)}), beside the picture.");
        }

        // Software decoding puts the file's own cost on the CPU whatever the
        // machine-wide figure reads - one core can be pinned while that number
        // stays low - so it is offered on any drop report, not only at 100 %.
        if (!signals.HardwareDecoding)
        {
            Consider(
                0.5 + 0.45 * (signals.CpuPercent / 100.0),
                "Turn hardware decoding on (SW → HW) for smooth playback",
                $"This {signals.Codec} file is decoded in software, so the decoder competes for the CPU with the rest of the machine and with the player's own work.");
        }

        // A decoder sitting at its ceiling is the file's own cost, and no
        // display-side feature can help: the picture is arriving too slowly.
        // The video engine is read from whichever figure the build publishes -
        // the combined codec block, or the decode engine beside it.
        var decoderLoad = Math.Max(signals.CodecPercent, signals.EngineDecode);
        if (decoderLoad >= 85)
        {
            // With software decoding the file outruns the CPU, and the honest
            // lever there is throughput, not patience: the decoder cannot carry
            // the file's frame rate, so a copy with less to decode - fewer frames a
            // second, or fewer pixels in each - is what fixes it. It used to say
            // "play this file at a lower speed", which reads as watch it in slow
            // motion: the same complaint that retired that line from the idle case
            // (2026-12-01). Hardware decoding gives a real switch instead, so that
            // branch still names one.
            var advice = signals.HardwareDecoding
                ? "Switch decoding to the CPU (HW → SW) — the video decoder is saturated"
                : "Play a lighter copy — this decoder cannot carry the file's frame rate";
            Consider(
                0.35 + 0.5 * ((decoderLoad - 85) / 15.0),
                advice,
                $"The {(signals.HardwareDecoding ? "hardware" : "software")} decoder is at {Pct(decoderLoad)} on this {signals.Codec} file, so frames arrive late before anything is drawn. " +
                (signals.HardwareDecoding
                    ? "No display-side feature can bring those frames back."
                    : "A copy with fewer frames or fewer pixels a second is the one lever here - the player's own features cannot make the decoder faster."));
        }

        // Software decoding puts the file's cost on the CPU; with hardware
        // decoding a busy CPU is somebody else's work, and closing it is the
        // only advice that helps.
        if (signals.CpuPercent >= 80)
        {
            var score = 0.4 + 0.5 * ((signals.CpuPercent - 80) / 20.0);
            if (!signals.HardwareDecoding)
                score += 0.1;

            // With hardware decoding the picture chain is on the GPU, so a busy
            // CPU is somebody else's work - unless the player is the one
            // spending it, in which case its own extras are the thing to shed.
            var playerBusy = signals.PlayerCpuPercent >= 0 &&
                             signals.PlayerCpuPercent >= signals.CpuPercent * 0.55;
            // Subtitles are a CPU cost, and that is the only place they are
            // named. Measured at 4K (bench/subtitle-cost.ps1): a 4K ASS cue moved
            // the 3D engine by 0.0-0.1 pp in every run and the player's own CPU
            // by 1-4 % of one core, karaoke included - libass rasterises text on
            // the CPU and the video output blends a cached bitmap, so "subtitles
            // fill the 3D engine" was reasoning no counter ever showed (0.60.5).
            var advice = signals.HardwareDecoding
                ? playerBusy
                    ? signals.SubtitlesShown
                        ? "Turn subtitles off — the CPU is the limit"
                        : "Turn off audio effects — the CPU is the limit"
                    : "Close other apps — the CPU is the limit"
                : "Turn hardware decoding on (SW → HW) for smooth playback";
            var reason = $"The CPU is at {Pct(signals.CpuPercent)}";
            if (!signals.HardwareDecoding)
                reason += " because this file is being decoded in software.";
            else if (playerBusy && signals.PlayerCpuPercent >= 0)
                reason += $", and {Pct(signals.PlayerCpuPercent)} of it is this player's own work" +
                          (signals.SubtitlesShown
                              ? ", where the subtitles' cost lands - they are rasterised on the CPU, not drawn by the 3D engine."
                              : ".");
            else
                reason += ", so other work is competing with playback.";

            Consider(score, advice, reason);
        }

        // A share is the one playback whose frames arrive from outside this
        // machine, so the link is a load source of its own. mpv reports how far
        // ahead of the network it is reading; anything under full means the
        // picture is waiting on the wire, and no display-side lever brings those
        // frames back.
        if (signals.SharedStream && signals.CacheBuffering is >= 0 and < 95)
        {
            Consider(
                0.70 + 0.30 * ((100 - signals.CacheBuffering) / 100.0),
                "Check the connection — the party is buffering",
                $"The stream from the host has mpv's cache at {Pct(signals.CacheBuffering)}, so the picture is waiting on the network rather than on this machine's GPU or CPU.");
        }

        // Memory is named only when it can explain a loss that nothing else
        // does. At 91 % all day it drops no frame by itself, and offering "close
        // other apps" over a smooth picture on every playback was a nag that
        // earned nothing (0.60.5). With frames actually going missing and no
        // engine near its limit, the missing headroom for mpv's cache and the
        // player's buffers is the one honest explanation left.
        if (best.Score < MinimumScore && signals.MemoryPercent >= MemoryWarningPercent)
        {
            Consider(
                MinimumScore,
                $"Close other apps — memory is {Pct(signals.MemoryPercent)} full and frames are being lost",
                $"The machine is using {Pct(signals.MemoryPercent)} of its memory. Memory on its own loses no frame " +
                "and no picture engine is near its limit, so what is left is headroom: mpv's cache and the " +
                "player's buffers have little room on a machine this full.");
        }

        if (best.Score < MinimumScore)
        {
            // Nothing is saturated. Say that plainly rather than blaming an idle
            // feature: the file itself, the panel's rate, or another app's work
            // is what is left.
            //
            // One lever, not a list. Nothing here is near a limit, so which
            // switch is worth trying cannot be measured from these signals - and
            // naming two at once asks the user to give up both before either has
            // shown it helped, which is how a machine that only needed one thing
            // ends up playing a cheaper picture than it had to. The generator is
            // the one named first: it costs a pass over every frame and sets the
            // rate as well, where upscaling is a shader chain on frames that are
            // drawn anyway. Upscaling is offered when the generator is off, and
            // only then is it the one picture feature left to shed. With nothing
            // in the player to blame, the remaining cost is another GPU client -
            // a browser tab, a recording overlay, a wallpaper - so the advice
            // asks for that app to be closed. It used to offer "lower the
            // playback speed or close other apps", and slowing a film down is
            // not a fix anybody wants: it makes the thing worse to watch to
            // rescue a cost the player is not paying (2026-11-30).
            var advice = signals.FrameGeneration
                ? "Turn Frame Generation off for smooth playback"
                : signals.Upscaling
                    ? "Turn Upscaling off for smooth playback"
                    : "Close other apps that use the GPU";
            best = new Candidate(
                MinimumScore,
                advice,
                "No engine is near its limit, so the drops come from outside the picture pipeline - " +
                "another app keeping the GPU busy is the remaining suspect.");
        }

        return new DropAdvice(
            severity,
            HeadlineOf(signals, severity),
            best.Advice,
            best.Reason);
    }

    /// <summary>
    /// "Dropped frames 2.4%" - two decimals under one percent, so a single lost
    /// frame in a thousand does not read as "0.0%".
    /// </summary>
    public static string HeadlineOf(in DropSignals signals, DropSeverity severity)
    {
        if (severity == DropSeverity.Smooth)
            return "No dropped frames";

        var percent = signals.DropPercent;
        var format = percent < 1 ? "0.00" : percent < 10 ? "0.0" : "0";
        return "Dropped frames " +
               percent.ToString(format, CultureInfo.InvariantCulture) + "%";
    }

    private static string SmoothReason(in DropSignals signals)
    {
        var reason = signals.PresentedFrames > 0
            ? $"{signals.PresentedFrames.ToString("N0", CultureInfo.InvariantCulture)} frames presented"
            : "No frames lost";

        if (signals.PresentationFps > 0.01)
            reason += " at " + Fps(signals.PresentationFps);

        reason += $" · 0 dropped · CPU {Pct(signals.CpuPercent)} · 3D {Pct(signals.Engine3D)}";

        if (signals.FrameGeneration)
            reason += $" · {RateText(signals.RateMultiple)} frame generation";

        if (signals.Upscaling)
            reason += " · upscaling on";

        return reason;
    }

    private static string RateText(int multiple) => multiple > 0
        ? multiple.ToString(CultureInfo.InvariantCulture) + "×"
        : "display-rate";

    private static string Fps(double fps)
        => fps.ToString("0.##", CultureInfo.InvariantCulture) + " fps";

    private static string Pct(double percent)
        => Math.Clamp(percent, 0, 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private readonly record struct Candidate(double Score, string Advice, string Reason);
}
