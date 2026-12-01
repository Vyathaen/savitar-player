using SavitarPlayer.Services.Share;

namespace SavitarPlayer.Services;

/// <summary>
/// How HDR content is presented. There is one tone-mapping path and one
/// untouched path:
/// <list type="bullet">
/// <item><see cref="Dynamic"/> maps PQ/HLG to the panel (ST 2094-40 with
/// per-scene metadata on an SDR output; the peak-aware default with no added
/// curve on an HDR output).</item>
/// <item><see cref="Off"/> touches nothing. On an HDR desktop that is
/// passthrough; on an SDR desktop it cannot be offered, because Windows reads
/// PQ codes on an SDR surface as gamma and the picture comes out dark and
/// flat. The selector greys it there and the card says why.</item>
/// </list>
/// Auto / Static / Passthrough / Off were five entries that could contradict
/// each other; 0.50 folds them into these two, and the settings migration maps
/// the old values (see <c>SettingsService.ReadHdrMode</c>).
/// </summary>
public enum HdrMode
{
    Dynamic = 0,
    Off = 1
}

/// <summary>
/// Where a file was left. Size and write time are stored with the position so
/// a re-encoded or replaced file at the same path starts over instead of
/// resuming into the middle of a different cut.
/// </summary>
public sealed class ResumePoint
{
    public double Seconds { get; set; }
    public long Size { get; set; }
    public long Ticks { get; set; }
}

public sealed class AppSettings
{
    /// <summary>
    /// A second launch becomes another copy beside the running one instead of
    /// handing its file to it. Off, which is what a double-click expects: the
    /// film replaces the picture in the player that is already open. On is for a
    /// second screen or a second film beside the first (2026-12-01).
    /// </summary>
    public bool AllowMultipleInstances { get; set; }

    /// <summary>
    /// Stop the picture when the player is not the window in front, and carry on
    /// when it is again. Only a pause this setting made is resumed: a pause the
    /// user asked for stays a pause (2026-12-01).
    /// </summary>
    public bool PauseWhenUnfocused { get; set; }

    /// <summary>
    /// Settings file schema. Bumped when a rename needs a one-time migration,
    /// so a future change can tell an old file from a new one instead of
    /// guessing from absent keys. 3 is the two-row display-capability schema,
    /// where a black of 0 means infinite contrast (0.60.75); 2 is the two-mode
    /// HDR schema, and a file without the key is read as 1, where HdrMode used
    /// the five-entry ordering. A fresh file is written as the current version,
    /// so it never claims to predate a migration it already has.
    /// </summary>
    public int SettingsVersion { get; set; } = 3;

    public double Volume { get; set; } = 100;
    public bool Muted { get; set; }

    // The generator's own picture lead is separate from this user-facing trim;
    // the applied delay is the manual value minus that lead (see AudioDelaySeconds).
    /// <summary>
    /// Display-side ArtCNN refinement and sharpening. The property names are
    /// kept from the FSR era so an existing settings file keeps its values; the
    /// pipeline behind them is now ArtCNN + adaptive-sharpen. There is no tier
    /// setting any more - SSimSuperRes was removed - so an old
    /// <c>UpscaleQuality</c> key in the file is simply ignored on load
    /// (System.Text.Json skips unknown members by default).
    /// </summary>
    public bool FsrEnabled { get; set; } = true;

    /// <summary>Sharpness slider, 0-100 (0 bypasses the sharpening pass).</summary>
    public int FsrSharpness { get; set; } = 100;
    /// <summary>
    /// HDR presentation mode. Replaces the three independent booleans
    /// (correction / dynamic / passthrough) that used to be able to contradict
    /// each other; old files are migrated in <see cref="SettingsService"/>.
    /// </summary>
    public HdrMode HdrMode { get; set; } = HdrMode.Dynamic;

    /// <summary>
    /// What the panel can actually do. <see cref="HdrDisplayProfile.Auto"/>
    /// reads the EDID HDR static-metadata block through
    /// <see cref="DisplayHdrService"/>; a tier overrides it; Manual uses
    /// <see cref="HdrDisplayPeakNits"/>. This is one selection for both output
    /// paths, so the SDR tone map and the HDR target cannot disagree about the
    /// panel.
    /// </summary>
    public HdrDisplayProfile HdrDisplay { get; set; } = HdrDisplayProfile.Auto;

    /// <summary>Peak nits for <see cref="HdrDisplayProfile.Manual"/>; 0 = unset.</summary>
    public int HdrDisplayPeakNits { get; set; }

    /// <summary>
    /// Black floor in nits for <see cref="HdrDisplayProfile.Manual"/>; 0 = unset,
    /// which falls back to the panel's declared black (or peak/1000 without one).
    /// </summary>
    public double HdrDisplayBlackNits { get; set; }

    /// <summary>
    /// Manual audio delay in milliseconds (positive delays the audio). When
    /// non-zero the automatic standing-offset alignment stands down.
    /// </summary>
    public int AudioDelayMs { get; set; }

    /// <summary>Raw Dolby/DTS bitstream to an HDMI AVR instead of PCM.</summary>
    public bool AudioBitstream { get; set; }

    /// <summary>WASAPI exclusive output, bypassing the Windows mixer.</summary>
    public bool AudioExclusive { get; set; }

    /// <summary>
    /// Downward compression with no make-up gain: explosions and gunshots come
    /// down, dialogue and quiet passages pass untouched. One setting - the three
    /// strengths were removed because none of them changed the loud/quiet gap
    /// usefully.
    /// </summary>
    public bool AudioNightMode { get; set; }

    public bool AudioSpatializer { get; set; }

    /// <summary>Preset name shown by the EQ card; Custom means the bands are edited.</summary>
    public string AudioEqPreset { get; set; } = "Flat";

    /// <summary>
    /// Which EQ target the sliders edit: <c>All</c> for the whole mix, or
    /// <c>cN</c> for one speaker by ffmpeg channel index. Every curve is applied
    /// at once; the target only decides which one the sliders show.
    /// </summary>
    public string AudioEqTarget { get; set; } = AudioDsp.AllTarget;

    /// <summary>Ten gains in dB, in <see cref="AudioDsp.EqBands"/> order - the whole mix.</summary>
    public double[] AudioEqBands { get; set; } = new double[10];

    /// <summary>
    /// Ten gains in dB per speaker, indexed by ffmpeg channel index (stereo
    /// L=0 R=1, then C, LFE, BL, BR and the 7.1 side pair). A null entry is a
    /// flat speaker; <see cref="AudioDsp.Curve"/> repairs the array on use.
    /// </summary>
    public double[][] AudioEqChannelBands { get; set; } = new double[AudioDsp.MaxChannels][];

    public bool AudioLoudnessNormalization { get; set; }
    public bool AudioPeakLimiter { get; set; }

    /// <summary>
    /// Stereo downmix with the centre channel lifted: dialogue comes from FC in
    /// almost every film mix, and mpv's own matrix puts it at −3 dB. On, the
    /// chain ends in a pan that mixes to two channels with FC at full level —
    /// for a stereo output, at the cost of the discrete surround speakers.
    /// </summary>
    public bool AudioDialogueBoost { get; set; }

    /// <summary>Decode on the GPU (D3D11VA) instead of the CPU.</summary>
    public bool HardwareDecoding { get; set; } = true;
    // Enhancement passes (deband, upscaling) and the HDR tone map are on by
    // default now; a fresh install plays debanded and upscaled, with only the
    // HDR tone mapping correction layered on top.
    public bool DebandingEnabled { get; set; } = true;
    public FrameGenerationMode SmoothMotion { get; set; } = FrameGenerationMode.Off;

    /// <summary>
    /// Which interpolator Quality should use. Auto is the shipped default and
    /// follows the compute pack: the moment one is installed it takes over, and
    /// picking Vulkan is the remembered fallback.
    /// </summary>
    public FrameEngine FrameEngine { get; set; } = FrameEngine.Auto;
    /// <summary>Advanced AI internal render scale: 0.5–1.0 in 0.05 steps.</summary>
    public double RifeScale { get; set; } = RifeTuningService.DefaultScale;

    /// <summary>
    /// Presentation-rate preset: 2×, 3× or 4× the source rate, or exactly the
    /// display refresh. 2× is the default because it is the cheapest rate that
    /// still clears film judder, and it passes every source frame through.
    /// </summary>
    public FrameRatePreset RifeRatePreset { get; set; } = FrameRatePreset.Double;

    /// <summary>
    /// SVPflow internal render scale: 0.5-1.0 in 0.05 steps. SmoothFps renders
    /// every output frame, so its cost scales with pixels; rendering at a
    /// fraction of the source size and letting mpv's GPU scaler restore the
    /// display size buys headroom for a higher rate. 1.0 keeps the previous
    /// behaviour, where SVPflow ran at the source resolution.
    /// </summary>
    public double SvpFlowScale { get; set; } = 1.0;

    /// <summary>
    /// SVPflow presentation-rate preset. Independent of the Advanced AI preset
    /// because the two modes have different costs. Quadruple is the default so a
    /// fresh install keeps the old "fastest sustainable rate" behaviour: the
    /// planner resolves it to the nearest rate the chosen path can actually
    /// hold, and 4x is the fastest preset it can offer.
    /// </summary>
    public FrameRatePreset SvpFlowRatePreset { get; set; } = FrameRatePreset.Quadruple;

    /// <summary>Run open-svpflow's rendering (and part of its search) on the GPU.</summary>
    public bool SvpFlowUseGpu { get; set; } = true;

    /// <summary>
    /// Picture lead each generating mode measured on this machine the first time
    /// it ran, keyed by <see cref="FrameGenerationMode"/> name. A mode that is
    /// missing uses <see cref="FrameGenerationPlanner.GeneratedPictureLeadSeconds"/>
    /// until its own measurement lands.
    /// </summary>
    public Dictionary<string, double> PictureLeadByMode { get; set; } = new();
    public double PlaybackSpeed { get; set; } = 1.0;

    /// <summary>
    /// The cheapest picture this PC can draw: bilinear scaling, no upscaling
    /// shader chain (ArtCNN and adaptive sharpen), no debanding and no frame
    /// generation. A choice the user makes for an old machine; the player never
    /// turns it on by itself.
    /// </summary>
    public bool LowPowerMode { get; set; }

    /// <summary>
    /// How far a network viewer's picture sits behind the host's clock, in
    /// seconds (<see cref="Services.Share.ShareRules.BufferChoices"/>). The
    /// host takes the same amount onto its own audio while that is inaudible
    /// (<see cref="Services.Share.ShareRules.HostAudioCompensation"/>), so this
    /// is the delay budget of the whole feature above the 50 ms cap.
    /// </summary>
    public double ShareBufferSeconds { get; set; } = ShareRules.DefaultBufferSeconds;

    /// <summary>
    /// Play a shared video through this PC's usual picture chain - upscaling,
    /// debanding and frame generation - instead of the source frames. Off is
    /// the bare stream for a machine that cannot keep up with its own
    /// enhancements on top of the network picture.
    /// </summary>
    public bool ShareUsePlayerSettings { get; set; } = true;

    public double SubtitleScale { get; set; } = 1.0;

    /// <summary>
    /// Draw subtitle cues over the picture. Off on a fresh install and
    /// remembered once the viewer answers: the tick is the only control that
    /// hides every track, so it outlives the file it was set on (0.60.46).
    /// </summary>
    public bool SubtitlesVisible { get; set; }

    /// <summary>
    /// Automatic subtitles from the soundtrack. Off by default and off means
    /// nothing at all: no child process, no weights read, nothing resident in
    /// RAM or VRAM. Most playback never asks for a transcript, so the feature
    /// costs those machines exactly nothing.
    /// </summary>
    public bool AsrEnabled { get; set; }

    // 0.51-0.55 wrote an "AsrTier" key here for a ladder of speech models. There
    // is one model now and no tier to resolve, so the property is gone; the key
    // in an old settings file is ignored on load (unknown members are), and the
    // next save simply drops it.

    /// <summary>
    /// Translate the transcript into this FLORES-200 language code; empty means
    /// no translation. The model is downloaded once (packages\translate) and
    /// then runs offline on the CPU - nothing is sent anywhere.
    /// </summary>
    public string AsrTranslateTo { get; set; } = "";

    /// <summary>
    /// Preferred audio languages, comma separated, in mpv's own syntax
    /// (<c>--alang</c>): <c>eng,en</c>, or empty for "whatever mpv picks".
    /// </summary>
    public string AudioLanguages { get; set; } = "";

    /// <summary>Preferred subtitle languages (<c>--slang</c>), same syntax.</summary>
    public string SubtitleLanguages { get; set; } = "";

    /// <summary>mpv <c>--audio-device</c> id; <c>auto</c> follows the default device.</summary>
    public string AudioDevice { get; set; } = "auto";

    /// <summary>
    /// Crop baked-in letterboxing: the black bars are detected once per file
    /// with ffmpeg's cropdetect and the result is applied as mpv's
    /// <c>video-crop</c>, so the picture fills the window instead of sitting in
    /// its own black frame.
    /// </summary>
    public bool CropBlackBars { get; set; }

    /// <summary>
    /// Per-file resume positions, keyed by full path. Written when playback
    /// pauses, when another file is opened and when the window closes; a file
    /// watched past its last ten seconds forgets its entry.
    /// </summary>
    public Dictionary<string, ResumePoint> ResumePoints { get; set; } = new();
    public bool FileHistoryEnabled { get; set; }

    /// <summary>Codec a re-encoded clip is written with, remembered between
    /// exports. The lossless Original tier stream-copies, so this only applies
    /// to a downscale tier or a frame-accurate re-encode.</summary>
    public ExportCodec ExportCodec { get; set; } = ExportCodec.H264;

    public Dictionary<string, string> Shortcuts { get; set; } = ShortcutCatalog.CreateDefaults();
    /// <summary>
    /// Start the next video in the folder by itself when the current one ends.
    /// Off by default: a film that starts another without a click is a
    /// surprise, so the transport-offer rather than assumes it. Only folder
    /// neighbours count (see <see cref="FolderVideos"/>), never audio, stills
    /// or a playlist, which mpv advances on its own.
    /// </summary>
    public bool AutoplayNext { get; set; }

    /// <summary>
    /// The first-launch tour has been played (or skipped) once, so it never runs
    /// again on this install. Remembered the moment it starts rather than when it
    /// ends: a tour cut short by a close is still a tour the user has seen.
    /// </summary>
    public bool TourSeen { get; set; }

    /// <summary>
    /// The theme id last picked in the Themes menu. An id that no longer exists
    /// (a deleted file) starts the player on the default theme; the file itself
    /// is untouched.
    /// </summary>
    public string ThemeId { get; set; } = ThemePalette.DefaultThemeId;

    /// <summary>
    /// The paid licence key, exactly as the seller sent it. Empty means the
    /// player is free; the key is checked on this machine and never sent
    /// anywhere (see <see cref="Entitlement"/>).
    /// </summary>
    public string ExportKey { get; set; } = "";

    /// <summary>The interface language pack id (see <see cref="LocalizationService"/>).
    /// Empty means "not chosen yet", which is what makes the first launch pick the
    /// Windows display language instead of pinning English for ever.</summary>
    public string Language { get; set; } = "";

    public string? LastFolder { get; set; }
    public List<string> RecentFiles { get; set; } = new();
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 820;
    public bool WindowMaximized { get; set; }
}
