using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SavitarPlayer.Services;

public sealed class MpvOptions
{
    public required string MpvPath { get; init; }
    public IntPtr Wid { get; init; }
    public FrameGenerationMode Mode { get; init; } = FrameGenerationMode.Off;
    public double SourceFps { get; init; }
    public double TargetFps { get; init; }

    /// <summary>
    /// The monitor's real refresh rate. mpv cannot reliably detect it for a
    /// video embedded with <c>--wid</c> and falls back to 60 Hz, which makes it
    /// present (and drop) a generated 120 fps stream as if the panel were 60 Hz.
    /// Passing the rate Windows reports keeps the presenter on the panel's
    /// actual cadence. 0 leaves mpv's own detection alone.
    /// </summary>
    public double DisplayFpsOverride { get; init; }

    /// <summary>
    /// 2, 3 or 4 when the presentation rate is that multiple of the source, or
    /// 0 when it is the display refresh (Match Display Hz). The generators use
    /// it to write an exact rational target rate.
    /// </summary>
    public int TargetMultiple { get; init; }
    public string? ColorMatrix { get; init; }
    public string? ColorRange { get; init; }
    public string? VapourSynthRoot { get; init; }

    /// <summary>True = D3D11VA (GPU video engine), false = software (CPU).</summary>
    public bool HardwareDecoding { get; init; } = true;

    /// <summary>True when HDR tone mapping should be configured at launch.</summary>
    public bool HdrCorrection { get; init; }

    /// <summary>True when HDR content should be passed through to an HDR display untouched.</summary>
    public bool HdrPassthrough { get; init; }

    /// <summary>
    /// HDR content on a desktop that is already in HDR. mpv must keep the HDR
    /// swapchain in that case, even for the corrected and Off modes.
    /// </summary>
    public bool NativeHdr { get; init; }

    /// <summary>
    /// Resolved panel capability from <see cref="DisplayHdrService"/>. Every
    /// HDR path targets these values instead of mpv's guessed 200/450 or a
    /// fixed 300: the SDR tone map needs a peak and a black floor, and the HDR
    /// path needs the peak it must not push past.
    /// </summary>
    public double HdrPeakNits { get; init; } = 1000;
    public double HdrContrast { get; init; } = 1000;
    public double HdrReferenceWhiteNits { get; init; } = 80;

    /// <summary>True when mpv's deband filter should be configured at launch.</summary>
    public bool Deband { get; init; }

    /// <summary>
    /// The deband tier <see cref="DebandTuning"/> picked for this file: its own
    /// bit depth decides the iteration count, and range/threshold keep the
    /// values measured in 0.19.
    /// </summary>
    public int DebandIterations { get; init; } = DebandTuning.StandardIterations;
    public int DebandRange { get; init; } = DebandTuning.Range;
    public int DebandThreshold { get; init; } = DebandTuning.Threshold;

    /// <summary>
    /// Picture offset the generated pipeline adds, in seconds: the lead measured
    /// for this mode on this machine (or the shared starting figure until it has
    /// been measured), and zero for the modes that generate no frames.
    /// </summary>
    public double PictureLeadSeconds { get; init; }

    public double FrameGenerationDelaySeconds => PictureLeadSeconds;

    /// <summary>
    /// Extra audio delay the PC hosting a network share applies, in seconds.
    /// The viewer's picture is this far behind the host's, so the host's own
    /// speakers move back by the same amount and both stay in sync.
    /// </summary>
    public double ShareDelaySeconds { get; init; }

    /// <summary>Render open-svpflow on the GPU instead of the CPU.</summary>
    public bool SvpFlowUseGpu { get; init; } = true;

    /// <summary>
    /// open-svpflow internal render scale (fraction of the source size). The
    /// output stays at that size and mpv scales it to the display.
    /// </summary>
    public double SvpFlowScale { get; init; } = 1.0;

    public RifeTuning? RifeTuning { get; init; }

    /// <summary>The interpolator Quality builds: the bundled Vulkan plugin, or the
    /// PyTorch runtime from an installed compute pack.</summary>
    public FrameEngineChoice RifeEngine { get; init; } =
        new(FrameEngine.Vulkan, ComputePackEngine.None, FrameEngineResolver.VulkanLabel, null);

    /// <summary>Folder holding the compute pack's packages, when the engine is Torch.</summary>
    public string? RifePackRoot { get; init; }
    public int VideoWidth { get; init; }
    public int VideoHeight { get; init; }
    public double Volume { get; init; } = 100;

    /// <summary>Complete lavfi graph for the Audio tab, without lavfi=[].</summary>
    public string? AudioFilterGraph { get; init; }

    /// <summary>Send raw Dolby/DTS to the HDMI sink instead of decoding to PCM.</summary>
    public bool AudioBitstream { get; init; }

    /// <summary>Open WASAPI in exclusive mode, bypassing the Windows mixer.</summary>
    public bool AudioExclusive { get; init; }

    public double Speed { get; init; } = 1.0;
    public double SubtitleScale { get; init; } = 1.0;

    /// <summary>
    /// The viewer's Show subtitles answer, applied per file: mpv resets
    /// per-file options on every new file, so the stored value has to travel
    /// with the launch rather than be written once (0.60.46).
    /// </summary>
    public bool SubtitlesVisible { get; init; }

    /// <summary>Preferred audio languages, mpv syntax (empty = mpv's choice).</summary>
    public string AudioLanguages { get; init; } = "";

    /// <summary>Preferred subtitle languages, mpv syntax (empty = mpv's choice).</summary>
    public string SubtitleLanguages { get; init; } = "";

    /// <summary>mpv <c>--audio-device</c> id; <c>auto</c> follows the default.</summary>
    public string AudioDevice { get; init; } = "auto";
    public bool Muted { get; init; }

    /// <summary>
    /// The file is being read from another PC over HTTP (a network share).
    /// mpv's default cache already reads ahead, but a viewer is chasing a clock
    /// on the other machine, so the shared path asks for an explicit, larger
    /// demuxer cache: a short stall then costs nothing instead of moving the
    /// viewer off the host's timeline.
    /// </summary>
    public bool SharedPlayback { get; init; }

    public bool Paused { get; init; } = true;
    public string? LogPath { get; init; }

    /// <summary>Headless instance used only to read the file's width, frame
    /// rate, duration and HDR transfer. No video output, no audio output and no
    /// window: the probe runs before playback, so a spare GPU context and an
    /// audio device are pure start-up cost.</summary>
    public bool ProbeOnly { get; init; }

    /// <summary>
    /// Where mpv/libplacebo keeps its compiled shader cache. Persistent, so the
    /// ArtCNN/SSimSuperRes compile cost is paid once rather than on every
    /// playback start.
    /// </summary>
    public static string ShaderCacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer",
        "shadercache");

    /// <summary>
    /// The gpu-api mpv is told to use. Vulkan by default because libplacebo caches
    /// its compiled SPIR-V there, which makes a user shader's first use 0.5 s
    /// instead of the 14 s D3DCompile takes on d3d11; set to d3d11 at startup when
    /// <see cref="VulkanProbe"/> finds no device, because mpv exits rather than
    /// falling back and a machine with an old driver must still play.
    /// </summary>
    public static string GpuApiBackend { get; set; } = "vulkan";

    /// <summary>
    /// True when mpv's own log is wanted at info level. It is `all=warn` in every
    /// normal run, which is why a user's `mpv.log` after a bad report holds four
    /// lines and cannot say why frames were late; a report of "drops on my machine"
    /// has to be reproducible before any pacing option is touched, and this is the
    /// switch that makes it so (`SAVITAR_MPV_VERBOSE=1`).
    /// </summary>
    public static bool MpvVerbose { get; set; }
}

public sealed class MpvPropertyChangedEventArgs(string name, JsonElement? data) : EventArgs
{
    public string Name { get; } = name;
    public JsonElement? Data { get; } = data;
}

public sealed class MpvEventEventArgs(string name, JsonElement data) : EventArgs
{
    public string Name { get; } = name;
    public JsonElement Data { get; } = data;
}

public sealed class MpvException(string message) : Exception(message);

/// <summary>
/// How a live filter change ended. The three failures are kept apart because the
/// caller treats them differently: a filter that refused to start is recovered
/// by the engine fallback, a change a newer click superseded is dropped without
/// touching the picture, and one mpv never answered is the case a restart is
/// the only way out of (0.60.79).
/// </summary>
public enum FrameApplyResult
{
    Applied,
    Failed,
    Cancelled,
    Unresponsive
}

public sealed class MpvClient : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();

    /// <summary>When each unanswered command was sent, for <see cref="IsResponsive"/>.</summary>
    private readonly ConcurrentDictionary<long, long> _pendingAt = new();

    /// <summary>
    /// Set once a command has gone unanswered past the grace, and cleared only
    /// when mpv is heard from again - never when the pending set happens to
    /// empty. A timed-out command is removed from the pending set, so a gate
    /// that only reads that set opens again a few seconds later and sends the
    /// next window call into a player that is still hung: that is exactly how
    /// the child resize froze the window a second time (0.60.80).
    /// </summary>
    private volatile bool _wedged;

    /// <summary>How long an unanswered command is tolerated before mpv counts as
    /// not answering. A property read is answered in milliseconds; the long
    /// waits this player makes are its own (a filter build) and those are not
    /// commands.</summary>
    public const int ResponsiveGraceMs = 2000;

    /// <summary>
    /// True while mpv is answering. Its window is another process's, so any
    /// window call into it - a resize - blocks on its message loop, and a player
    /// that has stopped answering must not be asked to move a window: that send
    /// holds the window manager's lock, which the player's own UI needs to draw
    /// (measured 121 900 ms of frozen window with mpv suspended, 0.60.80).
    /// </summary>
    public bool IsResponsive
    {
        get
        {
            if (!IsRunning)
                return false;

            if (_wedged)
                return false;

            var now = Environment.TickCount64;
            foreach (var pending in _pendingAt)
            {
                if (!_pending.ContainsKey(pending.Key))
                {
                    _pendingAt.TryRemove(pending.Key, out _);
                    continue;
                }

                if (now - pending.Value > ResponsiveGraceMs)
                {
                    _wedged = true;
                    return false;
                }
            }

            return true;
        }
    }
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private Process? _process;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private StreamWriter? _logWriter;
    private long _requestId;
    private long _observeId;
    private bool _stopping;
    private bool _shutdown;
    private readonly object _vapourSynthFailureLock = new();
    private volatile bool _vapourSynthFilterFailed;
    private string? _vapourSynthError;

    /// <summary>Last lines mpv printed, kept for a crash report. mpv's own
    /// output is the only place a VapourSynth or Vulkan failure is named before
    /// an access violation.</summary>
    private readonly Queue<string> _recentOutput = new();
    private const int RecentOutputLines = 60;

    public event EventHandler<MpvPropertyChangedEventArgs>? PropertyChanged;
    public event EventHandler<MpvEventEventArgs>? EventReceived;
    public event EventHandler? ProcessExited;

    /// <summary>
    /// Raised once per mpv process when mpv's own output reports
    /// <c>vkAllocateMemory failed</c>: the Vulkan device is out of memory. On a
    /// 7.8 GB card driving a 4K swapchain with the RIFE chain resident that is
    /// reachable, and it is not only this player that pays - every other
    /// application rendering on the same GPU can lose its device and restart,
    /// which is what a wallpaper engine restarting looks like from outside
    /// (tester report, 2026-11-27). Until this existed the line only reached
    /// <c>mpv.log</c>, so a restart of something else had no attribution.
    /// </summary>
    public event EventHandler? DeviceMemoryExhausted;

    /// <summary>The line that reported the allocation failure, if any.</summary>
    public string? DeviceMemoryError { get; private set; }

    private int _deviceMemoryReported;

    /// <summary>
    /// Raised once per mpv process when the vapoursynth filter cannot be
    /// created. mpv can log this after file-loaded, so this is event-driven
    /// rather than sampled once during startup.
    /// </summary>
    public event EventHandler? VapourSynthFilterCreationFailed;

    /// <summary>mpv accepts integer nits for target-peak/hdr-reference-white.</summary>
    private static string NitsOption(double nits)
        => ((int)Math.Round(Math.Clamp(nits, 10, 10000))).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Preferred-language arguments, in mpv's own syntax (<c>--alang=eng,en</c>).
    /// A blank preference emits nothing at all, so "no preference" stays mpv's
    /// own track selection instead of becoming an empty list that matches
    /// everything. Semicolons are accepted as separators because that is how
    /// language lists are written in most players' settings.
    /// </summary>
    private static IEnumerable<string> LanguageArguments(MpvOptions options)
    {
        var pairs = new (string Flag, string? Value)[]
        {
            ("--alang=", options.AudioLanguages),
            ("--slang=", options.SubtitleLanguages),
        };

        foreach (var (flag, value) in pairs)
        {
            var cleaned = (value ?? string.Empty).Replace(';', ',').Trim(' ', ',');
            if (cleaned.Length > 0)
                yield return flag + cleaned;
        }
    }

    /// <summary>target-contrast is a ratio, or the literal "inf" for OLED.</summary>
    private static string ContrastOption(double contrast)
        => double.IsPositiveInfinity(contrast)
            ? "inf"
            : ((int)Math.Round(Math.Clamp(contrast, 10, 10_000_000)))
                .ToString(CultureInfo.InvariantCulture);

    public bool IsRunning => _process is { HasExited: false } && _pipe is { IsConnected: true };

    /// <summary>The exit code of the last mpv process, or 0 while it runs.</summary>
    public int LastExitCode { get; private set; }

    /// <summary>The last <see cref="RecentOutputLines"/> of mpv output, with the
    /// stream it came from, for the crash report.</summary>
    public string RecentOutput
    {
        get
        {
            lock (_recentOutput)
                return string.Join(Environment.NewLine, _recentOutput);
        }
    }

    /// <summary>PID of the running mpv process, or 0 when it is not running.</summary>
    public int ProcessId
    {
        get
        {
            try
            {
                return _process is { HasExited: false } process ? process.Id : 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// Set when mpv logs that the vapoursynth filter could not be created.
    /// mpv keeps the filter in its <c>vf</c> list even after disabling it, so
    /// the log is the only reliable failure signal.
    /// </summary>
    public bool VapourSynthFilterFailed => _vapourSynthFilterFailed;

    public string? VapourSynthError => _vapourSynthError;

    /// <summary>
    /// The <c>vf</c> value this instance was started with, and the script file it
    /// points at. A scale, rate or engine change rewrites that file and re-applies
    /// the same filter, which mpv re-initialises in place: the file, position,
    /// audio and cache all stay, so the picture never restarts and never falls
    /// back to an older frame (0.60.70).
    /// </summary>
    private string? _frameGenerationFilter;
    private string? _frameGenerationScriptPath;

    /// <summary>
    /// Builds the generator's script and applies it to the running mpv, in any
    /// direction: Off clears the filter, Performance or Quality installs one,
    /// and a change between the two generators replaces it. Returns false when
    /// mpv is not running or the script cannot be built, so the caller restarts
    /// instead.
    ///
    /// A mode switch used to restart mpv because the filter was a launch
    /// option; it no longer is, so all three chips are live (0.60.71).
    /// </summary>
    public async Task<FrameApplyResult> ApplyFrameGenerationAsync(
        MpvOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!IsRunning || options.ProbeOnly)
            return FrameApplyResult.Failed;

        try
        {
            var isAdvanced = options.Mode == FrameGenerationMode.Advanced;
            var isSvpFlow = options.Mode == FrameGenerationMode.SvpFlow;
            if (!isAdvanced && !isSvpFlow)
            {
                if (cancellationToken.IsCancellationRequested)
                    return FrameApplyResult.Cancelled;

                await SetPropertyAsync("vf", string.Empty);
                await TrySetSeekFramedropAsync("yes");
                _frameGenerationFilter = null;
                _frameGenerationScriptPath = null;
                AppLog.Write("framegen live: off");
                return FrameApplyResult.Applied;
            }

            string script;
            if (isAdvanced)
            {
                var root = options.VapourSynthRoot ?? RifeFrameGenerator.RuntimeRoot;
                if (!RifeFrameGenerator.IsAvailable(root, options.RifeEngine.Runtime, options.RifePackRoot))
                    return FrameApplyResult.Failed;

                var tuning = options.RifeTuning
                    ?? RifeTuningService.Resolve(RifeTuningService.DefaultScale);
                script = RifeFrameGenerator.BuildScript(
                    tuning,
                    options.TargetFps,
                    options.SourceFps,
                    options.ColorMatrix,
                    options.ColorRange,
                    options.TargetMultiple,
                    root,
                    options.RifeEngine.Runtime,
                    options.RifePackRoot);
                AppLog.Write(
                    $"rife live: engine {options.RifeEngine.Label} · scale {tuning.Scale:0.##} · " +
                    $"threads {tuning.Threads} · target {options.TargetFps:0.##} fps");
            }
            else
            {
                script = SvpFlowFrameGenerator.BuildScript(
                    options.TargetFps,
                    options.SourceFps,
                    options.SvpFlowUseGpu,
                    options.ColorMatrix,
                    options.ColorRange,
                    options.TargetMultiple,
                    options.SvpFlowScale);
                AppLog.Write(
                    $"svpflow live: scale {options.SvpFlowScale:0.##} · " +
                    $"{(options.SvpFlowUseGpu ? "gpu" : "cpu")} · target {options.TargetFps:0.##} fps");
            }

            var (scriptPath, vfFile, suffix) = WriteFrameGenerationScript(options, script);
            var filter = "vapoursynth=file=" + vfFile + suffix;

            // mpv keeps the previous process's verdict until a new filter is
            // asked for, and the failure watcher ignores anything after the
            // first one. Clearing it here is what lets a second switch report
            // its own failure instead of failing silently (0.60.73).
            _vapourSynthFilterFailed = false;
            _vapourSynthError = null;

            // Clearing first is what makes an engine change take: the script keeps
            // its file name, so Torch -> Vulkan hands mpv the same `vf` string it
            // already holds, and mpv answers that write without rebuilding the
            // graph - the reported switch that highlighted Vulkan while ROCm kept
            // generating. Removing the filter first always forces a new one
            // (0.60.71).
            //
            // Checked between the writes, not during one: a write already inside
            // mpv's queue runs when the playloop frees up, so cancellation can
            // only stop the pair from being half-applied, and the caller's
            // single-flight gate keeps a newer request from overtaking it
            // (0.60.79).
            if (cancellationToken.IsCancellationRequested)
                return FrameApplyResult.Cancelled;

            await SetPropertyAsync("vf", string.Empty);
            if (cancellationToken.IsCancellationRequested)
                return FrameApplyResult.Cancelled;

            await SetPropertyAsync("vf", filter);
            await TrySetSeekFramedropAsync("no");
            _frameGenerationFilter = filter;
            _frameGenerationScriptPath = scriptPath;
            return FrameApplyResult.Applied;
        }
        catch (OperationCanceledException)
        {
            AppLog.Write("framegen apply cancelled: a newer switch owns the filter");
            return FrameApplyResult.Cancelled;
        }
        catch (Exception ex)
        {
            // "Timed out" means mpv stopped answering, which a retry cannot fix:
            // the playloop is inside the old filter and only a new process gets
            // it back. Reported separately so the caller can restart rather than
            // spend the same timeout again (0.60.79).
            AppLog.Write("framegen apply failed: " + ex.GetType().Name + ": " + ex.Message);
            return IsUnresponsive(ex) ? FrameApplyResult.Unresponsive : FrameApplyResult.Failed;
        }
    }

    /// <summary>
    /// True when the failure is a timeout, i.e. mpv stopped answering. A dead
    /// pipe reports as "not connected", which is the same state one step later.
    /// </summary>
    public static bool IsUnresponsive(Exception error)
        => error is MpvException &&
           (error.Message.StartsWith("Timed out", StringComparison.Ordinal) ||
            error.Message.StartsWith("mpv is not connected", StringComparison.Ordinal) ||
            error.Message.StartsWith("mpv's IPC connection was closed", StringComparison.Ordinal));

    /// <summary>
    /// A generating mode rebuilds its clock from frame counts, so a high-res seek
    /// must keep the preroll frames; Off can drop them. Applied live with the
    /// filter so a mode switch does not need a new process.
    /// </summary>
    private async Task TrySetSeekFramedropAsync(string value)
    {
        try
        {
            await SetPropertyAsync("hr-seek-framedrop", value);
        }
        catch
        {
            // Seeking keeps the launch value; playback is unaffected.
        }
    }

    /// <summary>
    /// Writes a rebuilt script where the running filter points, and returns the
    /// file name mpv should use plus its filter suboptions. A script beside
    /// mpv.exe is addressed relatively (a Windows drive colon reads as a
    /// suboption separator); the %n% absolute form carries no suffix.
    /// </summary>
    private (string Path, string VfFile, string Suffix) WriteFrameGenerationScript(
        MpvOptions options,
        string script)
    {
        var mpvDirectory = Path.GetDirectoryName(options.MpvPath)!;
        var suffix = FrameGenerationSuffix(options.Mode);
        string path;
        string vfFile;

        if (_frameGenerationScriptPath is { } existing)
        {
            path = existing;
            File.WriteAllText(path, script, new UTF8Encoding(false));
            if (string.Equals(
                    Path.GetDirectoryName(path), mpvDirectory, StringComparison.OrdinalIgnoreCase))
            {
                vfFile = "frame-generation.vpy";
            }
            else
            {
                vfFile = RifeFrameGenerator.QuoteForMpvOption(path);
                suffix = string.Empty;
            }

            return (path, vfFile, suffix);
        }

        try
        {
            path = Path.Combine(mpvDirectory, "frame-generation.vpy");
            File.WriteAllText(path, script, new UTF8Encoding(false));
            return (path, "frame-generation.vpy", suffix);
        }
        catch
        {
            path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SavitarPlayer",
                "frame-generation.vpy");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, script, new UTF8Encoding(false));
            return (path, RifeFrameGenerator.QuoteForMpvOption(path), string.Empty);
        }
    }

    /// <summary>The buffering suboptions shared by a launch and a live apply.</summary>
    private static string FrameGenerationSuffix(FrameGenerationMode mode)
        => $":buffered-frames={RifeFrameGenerator.BufferedFrames(mode)}" +
           $":concurrent-frames={ConcurrentFrames(mode)}";

    /// <summary>
    /// How many frames the filter wrapper may have in flight at once. Advanced
    /// asks the card, because the pack's CUDA module holds memory per worker and
    /// 12 of them on a 7.8 GB card is what killed mpv on 2026-11-27; an explicit
    /// environment override still wins, so a benchmark can pin the old figure.
    /// </summary>
    private static int ConcurrentFrames(FrameGenerationMode mode)
        => mode == FrameGenerationMode.Advanced
            ? RifeFrameGenerator.GetTuningOverride(
                "SAVITAR_RIFE_CONCURRENT_FRAMES",
                RifeFrameGenerator.ConcurrentFramesFor(VulkanProbe.Selected), 1, 16)
            : RifeFrameGenerator.GetTuningOverride(
                "SAVITAR_SVPFLOW_CONCURRENT_FRAMES", 8, 1, 16);

    public async Task StartAsync(MpvOptions options, CancellationToken cancellationToken = default)
    {
        // Once the window is closing nothing may start another mpv: the close
        // path kills the one an open is blocked on, and a replacement launched
        // a moment later would outlive the player.
        if (_shutdown)
            throw new MpvException("The player is shutting down.");

        await StopAsync().ConfigureAwait(false);
        _vapourSynthFilterFailed = false;
        _vapourSynthError = null;
        DeviceMemoryError = null;
        Interlocked.Exchange(ref _deviceMemoryReported, 0);
        _frameGenerationFilter = null;
        _frameGenerationScriptPath = null;
        LastExitCode = 0;
        lock (_recentOutput)
            _recentOutput.Clear();

        if (!File.Exists(options.MpvPath))
            throw new FileNotFoundException("mpv.exe was not found.", options.MpvPath);

        var pipeName = "SavitarPlayer_" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N");
        var pipePath = @"\\.\pipe\" + pipeName;

        Directory.CreateDirectory(MpvOptions.ShaderCacheDirectory);

        var args = new List<string>
        {
            "--no-config",
            "--idle=yes",
            options.ProbeOnly ? "--force-window=no" : "--force-window=yes",
            "--keep-open=yes",
            "--hr-seek=yes",
            // A high-res seek decodes from the keyframe before the target and
            // drops the frames in between. That is harmless without a filter,
            // because every decoded frame keeps its own timestamp. The
            // VapourSynth bridge does not: it discards the source timestamps and
            // rebuilds the picture clock from its own frame counter, starting at
            // the first frame it is given. A dropped preroll frame is then never
            // given back, so the generated picture starts that many frames ahead
            // of the sound and stays there for the rest of the session - mpv's
            // avsync reads 0 the whole time, because the pts it compares are the
            // reconstructed ones. Measured (screenshot against source frame, live
            // 4K playback): A Working Man at 305 s ran +0.44 s ahead with the
            // default, +0.04 s with the preroll passed through; Fantastic Four
            // (DV) went from +4.8 s to +0.007 s; Rings of Power was already 0.04.
            // The cost of the "no" is that a seek may show a fraction of the
            // preroll before it, which is one GOP at worst.
            "--hr-seek-framedrop=" + (options.Mode is FrameGenerationMode.Advanced or
                FrameGenerationMode.SvpFlow
                ? "no"
                : "yes"),
            "--fullscreen=no",
            "--ontop=no",
            "--no-border",
            "--no-window-dragging",
            "--osc=yes",
            "--script-opts=osc-visibility=never",
            // Level 1 is deliberate: the "Esc exits fullscreen" hint and the
            // seek percentages ("Beginning", "50%") are this player's own
            // show-text, and level 0 silences them too - measured in the
            // 2026-11-25 UI stress round, which set 0 and watched the hint
            // disappear. The tiny timecode at the top-left of the test clip is
            // burned into the file, not an OSD.
            "--osd-level=1",
            "--osd-playing-msg=",
            "--input-default-bindings=no",
            "--input-vo-keyboard=yes",
            "--input-builtin-drag-and-drop=yes",
            "--drag-and-drop=replace",
            "--sub-auto=fuzzy",
            // Hidden until the viewer says otherwise: a file's own track is
            // loaded and listed in the flyout, but nothing is drawn over the
            // picture until Show subtitles is ticked - and the answer is
            // remembered, so a viewer who ticked it once keeps it (0.60.45,
            // 0.60.46). mpv's own default was visible.
            "--sub-visibility=" + (options.SubtitlesVisible ? "yes" : "no"),
            "--sub-file-paths=sub:subs:subtitles",
            "--sub-codepage=auto",
            "--sub-scale=" + Math.Clamp(options.SubtitleScale, 0.6, 2.0).ToString("0.##", CultureInfo.InvariantCulture),

            "--terminal=yes",
            options.ProbeOnly ? "--vo=null" :             "--vo=gpu-next",
            // Vulkan, not d3d11: libplacebo caches the compiled SPIR-V for a user
            // shader, where d3d11 has to run D3DCompile over the generated HLSL on
            // one core - ArtCNN's passes cost 14 s there and 0.5 s here, which was
            // the multi-second freeze on a first maximise
            // (bench/shadercache-backend.py, docs/benchmarks/2026-11-27-artcnn-
            // compile-backend.md). Hardware decode stays on the GPU video engine
            // through d3d11va-copy, and 4K HDR 60 fps measured drops=0 here. The
            // backend is the probe's answer, not a constant: no vulkan device
            // means d3d11 rather than no picture.
            "--gpu-api=" + MpvOptions.GpuApiBackend,
            // libplacebo compiles every user-shader pass to HLSL and then to
            // DXBC through D3DCompile on the d3d11 backend, and ArtCNN pays for
            // six ~2.5 s passes. mpv's default cache location is not used by
            // this player (it runs --no-config against its own profile), so
            // without an explicit directory every playback start paid the full
            // ~16 s. With one, a warm cache brings that to ~1.9 s and holds for
            // any resolution or decode format; only the first run of a new
            // pixel format adds passes.
            "--gpu-shader-cache=yes",
            "--gpu-shader-cache-dir=" + MpvOptions.ShaderCacheDirectory,
            "--hwdec=" + (options.HardwareDecoding ? "auto-safe" : "no"),
            // Embedded video (--wid) hides the monitor from mpv's display-fps
            // detection, so it assumes 60 Hz. At 120 fps that presents every
            // second frame and counts the rest as VO drops, and the generated
            // picture falls behind the audio on high-refresh panels. The app
            // already reads the real refresh through EnumDisplaySettings.
            "--display-fps-override=" + (options.DisplayFpsOverride > 0.01
                ? options.DisplayFpsOverride.ToString("0.###", CultureInfo.InvariantCulture)
                : "0"),
            // The audio clock is authoritative in every remaining mode.
            // Display-sync modes skip the video that was due while the renderer
            // was interrupted — a window resize, a fullscreen toggle, the exact
            // seek that follows a mode switch — and then continue with whatever
            // A/V offset that left behind, since the resampler only corrects
            // small drift. The plan already paces generated frames on an exact
            // divisor of the refresh, so the audio clock keeps the cadence even
            // and cannot drift; it is also what keeps Off close to a plain mpv
            // run.
            "--video-sync=audio",
            // With the audio clock as master a picture that falls behind would
            // otherwise be pushed later and later. Dropping the frame that is
            // already outdated keeps audio and video locked together, and the
            // drop counter in the status bar reports the shortfall. Every mode
            // gets it, because every mode can fall behind. Off used to pass
            // "no" - stricter than mpv's own default (this build's is "vo") -
            // and a 2026-11-23 report shows the cost: a 1440p60 clip whose
            // picture ran at half rate logged `avsync` 1.272s -> 14.579s over
            // 30 s with `drops=0` throughout, so the sound ran on and the
            // picture was never allowed to skip back onto it.
            "--framedrop=vo",
            "--tscale=mitchell",
            "--scale=lanczos",
            "--cscale=lanczos",
            "--dscale=lanczos",
            options.ProbeOnly
                ? "--ao=null"
                : "--wid=" + options.Wid.ToInt64().ToString(CultureInfo.InvariantCulture),
            // Bitstream is decided before the file loads: mpv negotiates the
            // raw codec with the HDMI sink and falls back to decoding when the
            // sink cannot accept it. Exclusive mode reopens WASAPI outside the
            // Windows mixer; both are launch options because changing them on a
            // live stream would leave the old audio device negotiated.
            "--audio-spdif=" + (options.AudioBitstream ? AudioDsp.BitstreamCodecs : string.Empty),
            "--audio-exclusive=" + (options.AudioExclusive ? "yes" : "no"),
            "--audio-device=" + (string.IsNullOrWhiteSpace(options.AudioDevice) ? "auto" : options.AudioDevice),
            "--input-ipc-server=" + pipePath,
            "--pause=" + (options.Paused ? "yes" : "no"),
            "--volume=" + options.Volume.ToString("0.##", CultureInfo.InvariantCulture),
            "--speed=" + options.Speed.ToString("0.##", CultureInfo.InvariantCulture),
            "--mute=" + (options.Muted ? "yes" : "no"),
            "--volume-max=150",
            // Audio is the clock in every mode that generates frames, so it must
            // play at its own speed: nothing here resamples audio to chase the
            // generated rate. The generator's own picture lead measured at zero,
            // so no audio delay is applied and the sound and the picture leave
            // the pipeline together. Off adds nothing either.
            "--audio-delay=" + (-options.FrameGenerationDelaySeconds + options.ShareDelaySeconds)
                .ToString("0.###", CultureInfo.InvariantCulture),
            "--autosync=0",
            "--audio-client-name=Savitar Player",
            "--title=Savitar Player",
            "--no-resume-playback",
            "--save-position-on-quit=no",
            "--msg-level=" + (MpvOptions.MpvVerbose ? "all=info" : "all=warn")
        };

        // Language rules the user set. Blank preferences are omitted rather
        // than passed empty, so "no preference" stays mpv's own choice.
        foreach (var language in LanguageArguments(options))
            args.Add(language);

        // Audio processing is one lavfi graph built by AudioDsp. It is omitted
        // for the probe and while bitstream is on (mpv bypasses PCM filters for
        // a raw bitstream).
        if (options.SharedPlayback)
        {
            // mpv's defaults (cache=auto, 150 MiB forward, 50 MiB back) are
            // sized for a local file's seek history, not for a stream that must
            // survive a Wi-Fi hiccup. 256 MiB forward is roughly half a minute
            // of a 4K remux and several minutes of anything smaller; the
            // readahead is raised to four seconds so the picture starts full.
            args.Add("--cache=yes");
            args.Add("--demuxer-max-bytes=256MiB");
            args.Add("--demuxer-max-back-bytes=64MiB");
            args.Add("--cache-secs=120");
            args.Add("--demuxer-readahead-secs=4");
        }
        else if (!options.ProbeOnly)
        {
            // A local file is fast on its own, but it is not alone: the player
            // decodes 320-pixel frames for the hover badge and reads the whole
            // soundtrack for the waveform while this same file is playing, and
            // each of those is a queue of reads on the disk mpv is reading
            // from. With mpv's default cache (`auto`, ~1 s of readahead here)
            // a two-second stall in that queue is a starved demuxer and a
            // dropped frame, which is what the 2026-11-27 report measured while
            // scrubbing. A minute of forward cache is the same argument the
            // share path makes for a Wi-Fi hiccup, sized for measurement: the
            // 1440p60 capture that report used is ~7 Mbit/s, so a minute is
            // ~50 MiB and 1080p is a few MiB.
            args.Add("--cache=yes");
            args.Add("--demuxer-max-bytes=128MiB");
            args.Add("--demuxer-max-back-bytes=32MiB");
            args.Add("--cache-secs=60");
            args.Add("--demuxer-readahead-secs=4");
        }

        if (!options.ProbeOnly && !string.IsNullOrWhiteSpace(options.AudioFilterGraph))
            args.Add("--af=lavfi=[" + options.AudioFilterGraph + "]");

        // Tone mapping and debanding are known before the file is loaded, so they
        // go in as launch options instead of a dozen set_property round trips.
        // Setting them after load costs about 1.1 s on a frame-generation mode,
        // because mpv does not answer property writes while the VapourSynth
        // filter is still producing its first frame. The runtime toggles in the
        // sidebar still apply the same values live.
        //
        // Every value below is measured with bench/hdr-tonemap.py on a PQ chart
        // and on two frames of an HDR10 clip, not chosen by preference:
        //  - curve: BT.2390 is the ITU HDR->SDR reference curve; ST 2094-40 adds
        //    HDR10+ per-scene metadata. The old BT.2446a also threw away highlight
        //    detail (p99.5 204.6 -> 163.7 on a glass frame).
        //  - hdr-compute-peak=no: per-frame peak detection lifted the shadows of a
        //    dark clip by 36 % (14.4 -> 19.6 codes) and the content's own green
        //    cast with them (1.23 -> 3.11 codes), and pumped with the shot. That
        //    was the green shadow complaint.
        //  - gamut-mapping-mode=perceptual: "clip" pinned single channels at 255
        //    on 2.0 % of bright pixels in a glass shot (perceptual: 0.1 %), which
        //    is the red fringe around highlights.
        //  - target-peak/contrast: no longer "auto" (mpv assumes ~200 on an SDR
        //    desktop and 1000:1 everywhere) and no longer a fixed 300. The panel
        //    capability resolves from EDID, a DisplayHDR tier, or the HDR10
        //    baseline; the status line names which one it used.
        if (options.HdrCorrection)
        {
            var peak = NitsOption(options.HdrPeakNits);
            var white = NitsOption(options.HdrReferenceWhiteNits);
            var contrast = ContrastOption(options.HdrContrast);

            if (options.NativeHdr)
            {
                // Desktop already in HDR: the panel is the destination, so the
                // curve that is right for an SDR destination is the wrong tool.
                // Measured on the PQ chart through this 450-nit HDR desktop
                // (bench/hdr-tonemap.py --hdr): bt.2390 lifts the 18-nit patch to
                // 31.7 and the 100-nit one to at least 157, because against a PQ
                // target libplacebo runs its EETF over the content's 4000-nit
                // range instead of the panel peak -- neither --target-peak=450
                // nor --target-contrast changes that. The peak-aware default
                // leaves those patches at 18.0 and 93.0, i.e. untouched below the
                // panel peak. Dynamic therefore adds no curve here; it only
                // hands mpv the panel's own peak/contrast. hdr-compute-peak
                // stays on auto: the "no" that fixed the SDR path measured
                // 23.8/110 on this one, because it maps against the container's
                // 4000-nit peak.
                args.Add("--target-colorspace-hint=yes");
                args.Add("--target-peak=" + peak);
                args.Add("--target-contrast=" + contrast);
                args.Add("--hdr-reference-white=" + white);
                args.Add("--tone-mapping=auto");
                args.Add("--tone-mapping-param=default");
                args.Add("--hdr-compute-peak=auto");
                // The destination is the same BT.2020 panel the signal is
                // already in, so there is no gamut to map; clip leaves in-gamut
                // colour alone.
                args.Add("--gamut-mapping-mode=clip");
                args.Add("--target-trc=auto");
                args.Add("--target-prim=auto");
            }
            else
            {
                args.Add("--tone-mapping=st2094-40");
                args.Add("--tone-mapping-param=default");
                args.Add("--hdr-compute-peak=no");
                args.Add("--gamut-mapping-mode=perceptual");
                args.Add("--target-peak=" + peak);
                args.Add("--target-contrast=" + contrast);
                args.Add("--hdr-reference-white=" + white);
                args.Add("--target-trc=gamma2.2");
                args.Add("--target-prim=bt.709");
            }

            args.Add("--target-gamut=auto");
            args.Add("--icc-profile-auto=no");
            args.Add("--icc-profile=");
        }
        else if (options.NativeHdr)
        {
            // Off / Passthrough on an HDR desktop still needs mpv to claim an
            // HDR swapchain: without it the native signal is mapped into an SDR
            // surface that Windows then stretches back into HDR. On an SDR
            // desktop Off adds nothing at all, which is the point of the mode.
            args.Add("--target-colorspace-hint=yes");
        }

        if (options.Deband)
        {
            // Measured, not guessed (docs/HANDOFF-HISTORY.md, Alpha 0.19): on a
            // synthetic 8-bit ramp with 38 px bands plus dark flat frames from
            // two films, iterations 4 / threshold 48 / range 16 with grain 0
            // softened a 1-code contour to a 0.077 RMS step (the banded source
            // is 0.200) and shifted the local tone by only 0.013 code. Grain
            // 24 put 1.76 code of noise in flat areas - that is the "synthetic
            // grain" the debander used to inject. Threshold 56+ and range 24+
            // smeared fine texture (texture correlation 0.94 / 0.96) and
            // range 32 broke the reconstruction outright (step 0.22).
            args.Add("--deband=yes");
            // The tier comes from the file's own bit depth (DebandTuning): a
            // 10-bit master is already smooth, so the extra iterations cost
            // texture instead of removing contour it does not have.
            args.Add("--deband-iterations=" + options.DebandIterations);
            args.Add("--deband-range=" + options.DebandRange);
            args.Add("--deband-threshold=" + options.DebandThreshold);
            args.Add("--deband-grain=0");
        }

        // Blue-noise dither at delivery. Compared in mpv's own renderer against
        // no dither, ordered, and error-diffusion on the same banded ramp:
        // residual step 0.124 (fruit) vs 0.144 (none), 0.129 (error diffusion)
        // and 0.392 (ordered). Error diffusion is a tie at best and the manual
        // discourages it, so the default blue noise stays - now explicit so a
        // future mpv default cannot quietly change it.
        args.Add("--dither=fruit");

        string? vapourSynthRoot = null;
        var isAdvanced = options.Mode == FrameGenerationMode.Advanced;
        var isSvpFlow = options.Mode == FrameGenerationMode.SvpFlow;
        if (isAdvanced || isSvpFlow)
        {
            var root = options.VapourSynthRoot ?? RifeFrameGenerator.RuntimeRoot;
            var available = isAdvanced
                ? RifeFrameGenerator.IsAvailable(
                    root, options.RifeEngine.Runtime, options.RifePackRoot)
                : SvpFlowFrameGenerator.IsAvailable(root);
            if (!available)
            {
                _vapourSynthFilterFailed = true;
                _vapourSynthError = isAdvanced
                    ? "The portable VapourSynth/RIFE runtime is missing."
                    : "The open-svpflow plugins are missing from the VapourSynth runtime.";
            }
            else
            {
                vapourSynthRoot = root;
                var tuning = options.RifeTuning
                    ?? RifeTuningService.Resolve(RifeTuningService.DefaultScale);
                var script = isAdvanced
                    ? RifeFrameGenerator.BuildScript(
                        tuning,
                        options.TargetFps,
                        options.SourceFps,
                        options.ColorMatrix,
                        options.ColorRange,
                        options.TargetMultiple,
                        root,
                        options.RifeEngine.Runtime,
                        options.RifePackRoot)
                    : SvpFlowFrameGenerator.BuildScript(
                        options.TargetFps,
                        options.SourceFps,
                        options.SvpFlowUseGpu,
                        options.ColorMatrix,
                        options.ColorRange,
                        options.TargetMultiple,
                        options.SvpFlowScale);

                if (isAdvanced)
                {
                    AppLog.Write(
                        $"rife script: engine {options.RifeEngine.Label} · " +
                        $"scale {tuning.Scale:0.##} · threads {tuning.Threads} · " +
                        $"concurrent {ConcurrentFrames(options.Mode)} · " +
                        "gpu " + (tuning.DeviceIndex >= 0
                            ? tuning.DeviceIndex.ToString(CultureInfo.InvariantCulture)
                            : "auto") +
                        // The pack resolves its own torch ordinal from this card,
                        // so the log has to name the card the plan pinned.
                        (options.RifeEngine.IsTorch && VulkanProbe.Selected is { } pinned
                            ? " (" + pinned.Name + ")"
                            : string.Empty) +
                        (options.RifeEngine.IsTorch
                            ? " · pack " + options.RifePackRoot
                            : string.Empty));
                }
                else
                {
                    AppLog.Write(
                        $"svpflow script: scale {RifeTuningService.ClampScale(options.SvpFlowScale):0.##} · " +
                        (options.SvpFlowUseGpu ? "gpu" : "cpu"));
                }

                // Keeping the script beside mpv.exe lets the filter specification
                // use a plain relative name; a Windows drive colon is otherwise
                // parsed as a suboption separator. The absolute-path fallback is
                // quoted with mpv's fixed-length syntax instead.
                string vfFile;
                var vfSuffix = FrameGenerationSuffix(options.Mode);
                try
                {
                    var localScript = Path.Combine(
                        Path.GetDirectoryName(options.MpvPath)!,
                        "frame-generation.vpy");
                    File.WriteAllText(localScript, script, new UTF8Encoding(false));
                    vfFile = "frame-generation.vpy";
                    _frameGenerationScriptPath = localScript;
                }
                catch
                {
                    var scriptPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "SavitarPlayer",
                        "frame-generation.vpy");
                    Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
                    File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
                    vfFile = RifeFrameGenerator.QuoteForMpvOption(scriptPath);
                    vfSuffix = string.Empty;
                    _frameGenerationScriptPath = scriptPath;
                }

                _frameGenerationFilter = "vapoursynth=file=" + vfFile + vfSuffix;
                args.Add("--vf=" + _frameGenerationFilter);
            }
        }

        // The bridge has to be reachable from mpv's environment even when this
        // launch installs no filter. A mode switched during playback applies one
        // live by writing `vf`, and a process that was started without
        // VSSCRIPT_PATH cannot create it: mpv answered every such write with
        // "Failed to load VapourSynth VSScript library (0x7e)", so opening a film
        // with frame generation Off and then choosing a mode did nothing at all
        // (0.60.73).
        vapourSynthRoot ??= options.VapourSynthRoot ?? RifeFrameGenerator.RuntimeRoot;
        if (!File.Exists(RifeFrameGenerator.GetVsscriptPath(vapourSynthRoot)))
            vapourSynthRoot = null;

        AppLog.Write("mpv start: " + string.Join(" ", args));
        if (options.FrameGenerationDelaySeconds > 0.0005)
        {
            AppLog.Write($"framegen latency: measured {options.FrameGenerationDelaySeconds * 1000:0} ms " +
                         $"of picture lead at {options.TargetFps:0.##} fps, pulled back out of the audio");
        }

        if (!string.IsNullOrWhiteSpace(options.LogPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.LogPath)!);
            _logWriter = new StreamWriter(options.LogPath, append: false, Encoding.UTF8) { AutoFlush = true };
            _logWriter.WriteLine($"=== Savitar Player mpv session {DateTime.Now:O} ===");
            _logWriter.WriteLine("args: " + string.Join(" ", args));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = options.MpvPath,
            WorkingDirectory = Path.GetDirectoryName(options.MpvPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        if (vapourSynthRoot is not null)
        {
            startInfo.Environment["VSSCRIPT_PATH"] =
                RifeFrameGenerator.GetVsscriptPath(vapourSynthRoot);

            var pathKey = startInfo.Environment.Keys
                .FirstOrDefault(key => string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase));
            var currentPath = pathKey is null ? null : startInfo.Environment[pathKey];
            var combinedPath = string.IsNullOrEmpty(currentPath)
                ? vapourSynthRoot
                : vapourSynthRoot + ";" + currentPath;
            startInfo.Environment[pathKey ?? "PATH"] = combinedPath;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += (_, _) =>
        {
            var code = -1;
            try { code = process.ExitCode; } catch { }
            LastExitCode = code;
            AppLog.Write($"mpv exited with code {code} (stopping={_stopping})");
            if (!_stopping)
                ProcessExited?.Invoke(this, EventArgs.Empty);
        };
        process.Start();
        // mpv is the player's child too: in the job, a crash or a TerminateProcess
        // takes the video window down with it instead of leaving it orphaned.
        HelperJob.Attach(process);
        _process = process;
        _wedged = false;

        // Deliberately left at Normal priority. Dropping mpv to BelowNormal was
        // tried to protect the WPF thread, but it starves mpv's own decode, audio
        // and frame-generation threads instead: start-up got slower and playback
        // hit the framedrop path. The player's window stays responsive because
        // its work is GPU-bound, not because mpv is throttled.

        _ = DrainAsync(process.StandardOutput, "stdout");
        _ = DrainAsync(process.StandardError, "stderr");

        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var deadline = DateTime.UtcNow.AddSeconds(12);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new MpvException("mpv exited before its IPC pipe became available.");
                try
                {
                    await pipe.ConnectAsync(250, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new MpvException("Timed out waiting for mpv's IPC pipe.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("mpv startup failed: " + ex);
            // Never leave an orphaned mpv process behind if startup fails,
            // and do not report the teardown as an unexpected exit.
            _stopping = true;
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort.
            }
            pipe.Dispose();
            _process = null;
            process.Dispose();
            throw;
        }

        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        _cts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    private async Task DrainAsync(StreamReader reader, string stream)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                // With --terminal=yes mpv may report filter failures on either
                // stream, so do not assume stderr.
                if (line.Contains("vkAllocateMemory failed", StringComparison.Ordinal))
                    ReportDeviceMemoryExhausted(line);

                if (line.Contains("Disabling filter vapoursynth", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Creating filter 'vapoursynth' failed", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Script evaluation failed", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Failed to initialize VapourSynth", StringComparison.OrdinalIgnoreCase))
                {
                    ReportVapourSynthFailure(line);
                }

                if (_logWriter is not null)
                {
                    lock (_logWriter)
                        _logWriter.WriteLine($"[{stream}] {line}");
                }

                lock (_recentOutput)
                {
                    _recentOutput.Enqueue($"[{stream}] {line}");
                    while (_recentOutput.Count > RecentOutputLines)
                        _recentOutput.Dequeue();
                }
            }
        }
        catch
        {
            // Process went away; nothing useful to report.
        }
    }

    private void ReportDeviceMemoryExhausted(string line)
    {
        if (Interlocked.Exchange(ref _deviceMemoryReported, 1) != 0)
            return;

        DeviceMemoryError = line.Trim();
        DeviceMemoryExhausted?.Invoke(this, EventArgs.Empty);
    }

    private void ReportVapourSynthFailure(string line)
    {
        EventHandler? handler;
        // Every failure is published, not just the first: a switch can fail
        // while the caller has not published its plan yet, and the old
        // once-per-process latch then swallowed the one notification that would
        // have reported the switch - the card kept claiming a filter that mpv
        // had already disabled (0.60.73).
        lock (_vapourSynthFailureLock)
        {
            _vapourSynthFilterFailed = true;
            _vapourSynthError = line.Trim();
            handler = VapourSynthFilterCreationFailed;
        }

        handler?.Invoke(this, EventArgs.Empty);
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _reader is not null)
            {
                string? line;
                try
                {
                    line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }

                if (line is null)
                    break;
                if (line.Length == 0)
                    continue;

                try
                {
                    HandleLine(line);
                }
                catch
                {
                    // A malformed line should never take down the IPC reader.
                }
            }
        }
        finally
        {
            var error = new MpvException("mpv's IPC connection was closed.");
            foreach (var kvp in _pending)
            {
                if (_pending.TryRemove(kvp.Key, out var tcs))
                    tcs.TrySetException(error);
            }
        }
    }

    private void HandleLine(string line)
    {
        // Anything at all from mpv - a reply, an event, a property change - is
        // proof that its loop is running again.
        _wedged = false;

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;

        if (root.TryGetProperty("request_id", out var requestIdElement) && requestIdElement.TryGetInt64(out var requestId))
        {
            if (_pending.TryRemove(requestId, out var tcs))
            {
                if (root.TryGetProperty("error", out var errorElement) && errorElement.GetString() == "success")
                {
                    JsonElement? data = null;
                    if (root.TryGetProperty("data", out var dataElement))
                        data = dataElement.Clone();
                    tcs.TrySetResult(data);
                }
                else
                {
                    var error = root.TryGetProperty("error", out var e) ? e.GetString() : "unknown error";
                    tcs.TrySetException(new MpvException("mpv command failed: " + error));
                }
            }
            return;
        }

        if (!root.TryGetProperty("event", out var eventElement))
            return;

        var eventName = eventElement.GetString() ?? string.Empty;
        if (eventName == "property-change")
        {
            var name = root.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
            JsonElement? data = null;
            if (root.TryGetProperty("data", out var dataElement))
                data = dataElement.Clone();
            PropertyChanged?.Invoke(this, new MpvPropertyChangedEventArgs(name, data));
            return;
        }

        EventReceived?.Invoke(this, new MpvEventEventArgs(eventName, root.Clone()));
    }

    public async Task<JsonElement?> CommandAsync(double timeoutSeconds, params object?[] args)
    {
        if (_writer is null || _pipe is null || !_pipe.IsConnected)
            throw new MpvException("mpv is not connected.");

        var requestId = Interlocked.Increment(ref _requestId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;
        _pendingAt[requestId] = Environment.TickCount64;

        var payload = new Dictionary<string, object?>
        {
            ["command"] = args,
            ["request_id"] = requestId
        };
        var json = JsonSerializer.Serialize(payload);

        try
        {
            // Bounded: an mpv that stops reading its pipe (a blocked device, a
            // suspended process) leaves the previous write stuck inside this
            // lock, and an unbounded wait here made the caller - and anything
            // waiting on it, including the closing window - hang forever.
            if (!await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                throw new MpvException("Timed out waiting to send a command to mpv.");
            try
            {
                await _writer.WriteLineAsync(json).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _wedged = true;
            _pending.TryRemove(requestId, out _);
            throw new MpvException("Timed out waiting for mpv to respond.");
        }
    }

    public Task<JsonElement?> CommandAsync(params object?[] args) => CommandAsync(10, args);

    public async Task<JsonElement?> GetPropertyAsync(string name, double timeoutSeconds = 5)
        => await CommandAsync(timeoutSeconds, "get_property", name).ConfigureAwait(false);

    public async Task<double?> GetDoubleAsync(string name)
    {
        var data = await GetPropertyAsync(name).ConfigureAwait(false);
        return data is { ValueKind: JsonValueKind.Number } ? data.Value.GetDouble() : null;
    }

    public async Task<int?> GetIntAsync(string name)
    {
        var data = await GetPropertyAsync(name).ConfigureAwait(false);
        return data is { ValueKind: JsonValueKind.Number } ? data.Value.GetInt32() : null;
    }

    public async Task<bool?> GetBoolAsync(string name)
    {
        var data = await GetPropertyAsync(name).ConfigureAwait(false);
        return data?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public async Task<string?> GetStringAsync(string name)
    {
        var data = await GetPropertyAsync(name).ConfigureAwait(false);
        return data?.ValueKind == JsonValueKind.String ? data.Value.GetString() : null;
    }

    public Task SetPropertyAsync(string name, object? value)
        => CommandAsync("set_property", name, value);

    /// <summary>
    /// The same write with its own reply timeout. A <c>pause</c> write is
    /// answered immediately by a healthy mpv, so five seconds is already
    /// generous; the ten-second default is what made one unresponsive player
    /// cost ten seconds per retry (0.60.79).
    /// </summary>
    public Task SetPropertyAsync(string name, object? value, double timeoutSeconds)
        => CommandAsync(timeoutSeconds, "set_property", name, value);

    /// <summary>
    /// Writes a command without waiting for its reply. For fire-and-forget
    /// batches (the key-binding table is ~35 commands) this turns dozens of
    /// serialised round trips on the playback-start path into plain writes;
    /// mpv still processes them in order.
    /// </summary>
    public async Task SendCommandAsync(params object?[] args)
    {
        if (_writer is null || _pipe is null || !_pipe.IsConnected)
            throw new MpvException("mpv is not connected.");

        var json = JsonSerializer.Serialize(
            new Dictionary<string, object?> { ["command"] = args });

        // Bounded for the same reason as CommandAsync: a write to an mpv that is
        // not reading must fail, not hold every later command behind it.
        if (!await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            throw new MpvException("Timed out waiting to send a command to mpv.");
        try
        {
            await _writer.WriteLineAsync(json).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task ObservePropertyAsync(string name)
    {
        var id = Interlocked.Increment(ref _observeId);
        return CommandAsync("observe_property", id, name);
    }

    /// <summary>Starts observing a property without waiting for the reply: a
    /// subscription is a one-way instruction, and waiting for ten of them in a
    /// row put ten round trips on the playback-start path.</summary>
    public Task ObservePropertyNoReplyAsync(string name)
    {
        var id = Interlocked.Increment(ref _observeId);
        return SendCommandAsync("observe_property", id, name);
    }

    public Task LoadFileAsync(string path, string? mode = null)
        => mode is null ? CommandAsync("loadfile", path) : CommandAsync("loadfile", path, mode);

    /// <summary>
    /// Writes the frame mpv is presenting to a file, without subtitles or OSD.
    ///
    /// It is the picture itself, not the screen: the player's own sidebar and any
    /// other window on top are not in it, which is what makes a frame safe to hold
    /// over a restart when a screen grab would paste the sidebar into the film.
    /// Keep-at-most one call per restart: it encodes the frame synchronously.
    /// </summary>
    public Task ScreenshotToFileAsync(string path)
        => CommandAsync(5, "screenshot-to-file", path, "video");

    /// <summary>
    /// Takes mpv down without the IPC round trip <see cref="StopAsync"/> uses,
    /// and refuses any later start. The closing window calls this when an open
    /// still holds the lifecycle lock: mpv is the one thing an open can be
    /// waiting on, so killing it unwinds that open immediately instead of making
    /// the user wait for it. The refusal is what stops an in-flight open from
    /// launching a replacement mpv after the window has gone.
    /// </summary>
    public void ShutdownProcessTree()
    {
        _shutdown = true;
        _stopping = true;
        try
        {
            if (_process is { HasExited: false } process)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort.
        }
    }

    public async Task StopAsync()
    {
        // Serialised: an open that is unwinding and the closing window can both
        // stop mpv at the same time, and the second call used to race with the
        // first over the process handle, the pipe and the reader task.
        await _stopLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        _stopping = true;
        var process = _process;
        _process = null;

        if (process is not null)
        {
            // Ask, then take it down. mpv does not answer its IPC while it is
            // compiling a shader chain or waiting on a blocked device, so the
            // old request/response quit (1.5 s for the reply) plus a 3 s exit
            // wait left closing and file switching sitting for up to 4.5 s on a
            // player that was busy rather than dead. The quit is still sent - a
            // healthy mpv exits on it in a few milliseconds - but the wait after
            // it is a grace period, not a round trip.
            try
            {
                if (!process.HasExited)
                {
                    // Short even against the bounded write lock: closing must not
                    // wait seconds for a courtesy.
                    await SendCommandAsync("quit")
                        .WaitAsync(TimeSpan.FromMilliseconds(400))
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                // Best effort.
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort.
                }

                // A killed process still has to be reaped before its handle is
                // dropped; this returns in milliseconds when the kill landed.
                try
                {
                    using var reap = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                    await process.WaitForExitAsync(reap.Token).ConfigureAwait(false);
                }
                catch
                {
                    // The handle is disposed below even if the wait ran out.
                }
            }

            process.Dispose();
        }

        try { _cts?.Cancel(); } catch { }

        // Flush and detach the writer before closing the pipe. Disposing a
        // StreamWriter after its pipe is gone throws while flushing.
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }

        if (_readTask is not null)
        {
            try { await _readTask.ConfigureAwait(false); } catch { }
        }

        try { _reader?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }

        _reader = null;
        _writer = null;
        _pipe = null;
        _readTask = null;
        _cts = null;

        foreach (var kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out var tcs))
                tcs.TrySetException(new MpvException("mpv was stopped."));
        }

        if (_logWriter is not null)
        {
            try { _logWriter.Dispose(); } catch { }
            _logWriter = null;
        }

        _stopping = false;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
