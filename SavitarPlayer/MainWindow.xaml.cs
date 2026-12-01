using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SavitarPlayer.Controls;
using SavitarPlayer.Interop;
using SavitarPlayer.Services;
using SavitarPlayer.Services.Share;

namespace SavitarPlayer;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService = new();
    private readonly DisplayModeService _displayModes = new();
    private readonly PerformanceMonitor _performanceMonitor = new();
    private readonly MpvClient _mpv = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly DispatcherTimer _sharpnessDebounce;
    private readonly DispatcherTimer _framegenDebounce;
    private readonly DispatcherTimer _audioDspDebounce;
    private readonly Slider[] _eqSliders = new Slider[AudioDsp.EqBands.Length];
    private readonly TextBlock[] _eqValueTexts = new TextBlock[AudioDsp.EqBands.Length];
    private bool _updatingEq;

    // The EQ target the sliders are showing: AudioDsp.AllTarget or "cN". Kept
    // apart from _settings.AudioEqTarget so an unavailable speaker (a stored
    // "c2" opened on a stereo file) does not get erased from settings.json.
    private string _eqTarget = AudioDsp.AllTarget;
    private int _eqTargetChannels = -1;

    /// <summary>The channel count mpv has reported for the running chain, from
    /// <c>audio-params/channel-count</c>. Kept because the observation can land
    /// before the open has stored its media info (2026-12-01).</summary>
    private int _chainChannels;
    private readonly DispatcherTimer _fullscreenChromeTimer;
    private readonly DispatcherTimer _cursorIdleTimer;
    private readonly DispatcherTimer _statusToastTimer;
    private readonly DispatcherTimer _volumeNoticeTimer;
    private readonly DispatcherTimer _performanceTimer;
    private readonly DispatcherTimer _shaderCompileTimer;
    private int _shaderCompileCount;
    private int _shaderCompileQuiet;
    private bool _shaderCompileNotified;

    /// <summary>
    /// How many 500 ms ticks without a new cache object mean the compile is over.
    /// Eight (4 s) was set for the d3d11 backend, where ArtCNN's six passes arrive
    /// with gaps of a few seconds; on vulkan the whole set lands in about half a
    /// second (bench/shadercache-backend.py), so the old window held a "compiling"
    /// notice over nothing for 4 s after the work had finished. Three ticks (1.5 s)
    /// still bridges a slow pass's gap.
    /// </summary>
    private const int ShaderCompileQuietTicks = 3;
    private readonly Dictionary<string, string> _shortcutMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _managedMpvKeys = new(StringComparer.Ordinal);
    private readonly List<SubtitleTrack> _subtitleTracks = new();
    private sealed record AudioTrack(int Id, string Title, string Detail, bool IsSelected);
    private readonly List<AudioTrack> _audioTracks = new();
    private bool _updatingAudioUi;
    private readonly UpscaleShaderService _upscale;
    private readonly HdrCorrectionService _hdr;

    private AppSettings _settings;
    // At most one Manual calibration card: two of them would write the same pair.
    private DisplayCalibrationWindow? _calibration;
    private MediaInfo? _media;
    private bool _hdrContent;
    private FrameGenerationPlan? _plan;
    // What the running filter was actually built with, as opposed to what the
    // card's buttons select. The Active line reads these, so a click that has
    // not reached mpv yet cannot claim the picture is already using it (0.60.71).
    private FrameEngineChoice? _runningFrameEngine;
    private FrameGenerationMode _runningFrameMode = FrameGenerationMode.Off;
    // The plan built for the file being opened. Kept before playback starts
    // because the shader chain is applied while mpv is still idle, which is
    // where the ArtCNN ratio (and so the sharpening Auto term) is decided.
    private FrameGenerationPlan? _pendingPlan;
    private string? _currentFile;
    // Photo mode: the player stripped to an image viewer. No mpv process, no
    // frame generation, no timeline, no display-mode switch - the picture and
    // the two arrows that walk the folder it came from.
    private bool _photoMode;

    /// <summary>Where the sidebar column's width is right now, in DIP, and the ramp
    /// moving it. One number drives the backdrop, the picture's inset and the
    /// flyout's offset (0.60.47).</summary>
    private double _sidebarColumn;
    private IDisposable? _sidebarRamp;

    private readonly DragTrace _seekTrace = new("seek drag");
    private readonly DragTrace _volumeTrace = new("volume drag");
    private DispatcherTimer? _volumeTraceIdle;

    // One push's instrumentation (2026-11-27): the time each step spends in the
    // column writes, in mpv's own window refitting to them, and in what is left -
    // layout, render and present - so a push that feels choppy can be attributed
    // rather than described.
    private Stopwatch _sidebarTraceClock = Stopwatch.StartNew();
    private int _sidebarTraceSteps;
    private int _sidebarTraceLongGaps;
    private double _sidebarTraceWorstGap;
    private double _sidebarTraceLastStepAt;

    /// <summary>
    /// Shortest gap between two steps of the sidebar push. The push drives a
    /// resize of the video's own window, so it is throttled to the rate the video
    /// can be redrawn at: 12 ms was chosen when 144 Hz fired two to three steps per
    /// video frame and mpv coalesced them.
    ///
    /// Measured 2026-11-27, twelve pushes each way: at 12 ms the push averaged
    /// 15.6 ms between steps on an open (64 Hz) and 14.9 on a close, because the
    /// throttle was adding dead time on top of ~12 ms of real per-step work. At
    /// 7 ms it averages 12.4 ms (81 Hz) and 12.6 ms with the same durations (221-243
    /// ms for a 220 ms open, 181-190 for a 180 ms close) and slightly fewer gaps
    /// over 20 ms - so the extra frames cost nothing and stop just short of the
    /// work itself, which is the floor. The refit in mpv's window is 0.3 ms of that
    /// 12; the rest is layout and render of the picture area and the panel.
    ///
    /// A slower machine pays nothing for the smaller number: the steps are driven by
    /// <see cref="CompositionTarget.Rendering"/>, so a 60 Hz display offers a tick
    /// every 16.7 ms and either value steps once per tick, and a UI thread that is
    /// running late delivers its ticks late, which thins the steps out by itself.
    /// The floor exists only to stop a 144 Hz display being resized more often than
    /// the picture can follow.
    /// </summary>
    private const int SidebarStepMs = 7;
    private double _sidebarTraceWriteTotal;
    private double _sidebarTraceWriteWorst;
    private readonly List<string> _photoFiles = new();
    private int _photoIndex = -1;
    private readonly DispatcherTimer _photoNavTimer;
    // An animated GIF is shown by swapping its composited frames on a timer;
    // each frame carries its own delay, so the interval is set per tick.
    private readonly DispatcherTimer _photoAnimationTimer;
    private AnimatedGif? _photoAnimation;
    private int _photoAnimationFrame;
    private bool _photoNavVisible;
    private double _sourceFps;
    private double _duration;
    private double _lastTimePos;
    private double _seekMaximum;
    private DateTime _lastTimeUiUpdate = DateTime.MinValue;
    private IntPtr _mainHwnd;
    private HwndSource? _hwndSource;
    private NativeMethods.RECT _savedWindowRect;
    private bool _savedTopmost;
    private bool _isFullscreen;
    private DateTime _fullscreenTransitionUntil = DateTime.MinValue;
    private bool _resumeAfterFullscreenTransition;
    private bool _ignorePauseEvents;
    private bool _fullscreenTransitionActive;
    private const double FullscreenTopBarHeight = 36;

    /// <summary>How long each fullscreen bar takes to arrive and to leave. The
    /// sidebar push runs 220/180 ms over layout; a bar carries no layout, so it
    /// can be a touch quicker and still read as the same motion (0.60.48).</summary>
    private const int FullscreenBarRevealMs = 180;
    private const int FullscreenBarHideMs = 150;

    /// <summary>
    /// How often the fullscreen chrome looks at the pointer. The picture is mpv's
    /// own child window, so a move over the video never reaches WPF - polling is
    /// the only way to notice the pointer arriving at an edge - and it runs at a
    /// frame interval so the reveal starts on that arrival instead of up to a
    /// poll later. 0.60.51: at 120 ms the bar could take a fifth of a second to
    /// begin, and a click aimed at a button in that gap landed on nothing.
    /// </summary>
    private const int FullscreenChromePollMs = 16;

    /// <summary>
    /// How long the pointer has to stay away from an edge before that bar leaves.
    /// This is the hysteresis the 120 ms poll used to provide for free: now that
    /// the poll is fast, a pointer crossing the reveal zone would otherwise start
    /// a hide on the next frame and flicker the bar.
    /// </summary>
    private static readonly TimeSpan FullscreenChromeHideDelay = TimeSpan.FromMilliseconds(120);

    private readonly FullscreenBar _fullscreenTopBar;
    private readonly FullscreenBar _fullscreenBottomBar;

    /// <summary>When the pointer last left each bar's reveal zone, or
    /// <see cref="DateTime.MinValue"/> while it is inside it. Only the hide path
    /// reads this (see <see cref="FullscreenChromeHideDelay"/>).</summary>
    private DateTime _topBarAwaySince = DateTime.MinValue;
    private DateTime _bottomBarAwaySince = DateTime.MinValue;
    private bool _audioSyncWatchRunning;
    private int _lastDropCount = -1;
    private bool _dropWarningShown;

    /// <summary>
    /// True while the tour is holding mpv's child window hidden.
    ///
    /// The picture is an HwndHost and WPF cannot paint over it, so a tour that
    /// runs with a film open - a fresh install launched by double-clicking the
    /// film, or the sidebar's replay item - had its scrim, rings and captions
    /// behind mpv's window: only the black surface was on screen (2026-11-26).
    /// The tour pauses the film anyway, so the stage it talks over costs nothing.
    /// </summary>
    /// <summary>
    /// Sizes the tour layer to the window it covers, and the window that carries it
    /// to this window's client area.
    ///
    /// The layer cannot inherit the root grid's size - it is the content of another
    /// window - so it is given it, and both are re-sized on every window size change
    /// while the tour is open, the way the held frame is.
    /// </summary>
    private void SizeTourLayer(TourOverlay tour)
    {
        tour.Width = Math.Max(0, RootGrid.ActualWidth);
        tour.Height = Math.Max(0, RootGrid.ActualHeight);
        tour.Reposition();
        FitTourWindow();
    }

    /// <summary>
    /// Puts the tour's window exactly on this window's client area, in device pixels.
    ///
    /// <see cref="NativeMethods.SetWindowPos"/> takes device pixels directly, the same
    /// call the video loading card is placed with, so the rectangle cannot be scaled
    /// twice on a high-DPI desktop (2026-11-28).
    /// </summary>
    private void FitTourWindow()
    {
        if (_tourWindow is null)
            return;

        var main = new WindowInteropHelper(this).Handle;
        var layer = new WindowInteropHelper(_tourWindow).Handle;
        if (main == IntPtr.Zero || layer == IntPtr.Zero)
            return;

        var origin = new NativeMethods.POINT();
        if (!NativeMethods.GetClientRect(main, out var client) ||
            !NativeMethods.ClientToScreen(main, ref origin))
            return;

        NativeMethods.SetWindowPos(layer, IntPtr.Zero, origin.X, origin.Y,
            Math.Max(1, client.Right - client.Left), Math.Max(1, client.Bottom - client.Top),
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private async Task BeginFullscreenTransitionAsync()
    {
        _fullscreenTransitionUntil = DateTime.UtcNow.AddSeconds(5);
        _resumeAfterFullscreenTransition = !_isPaused;
        VideoHost.BeginResizeHold();
        VideoHost.SetChildVisible(false);

        if (!_resumeAfterFullscreenTransition)
            return;

        // Freeze playback while the window is re-laid-out: a renderer that is
        // interrupted mid-resize counts the skipped video as dropped frames.
        _ignorePauseEvents = true;
        try { await _mpv.SetPropertyAsync("pause", true); } catch { }
    }

    private async void FinishFullscreenTransition()
    {
        if (!_fullscreenTransitionActive)
            return;

        UpdateLayout();
        VideoHost.EndResizeHold();
        // Bounded: a child that cannot be resized must not hold the transition,
        // and the picture is better shown late than over a stale size (0.60.80).
        try { await VideoHost.WhenResizedAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }

        if (_resumeAfterFullscreenTransition)
        {
            _resumeAfterFullscreenTransition = false;
            _ = ResumeAfterFullscreenTransitionAsync();
        }

        // Showing the child immediately after the resize exposes mpv's old
        // swapchain for one or two frames, scaled to the new size. Let the
        // renderer produce a frame at the new size while the child is hidden.
        await Task.Delay(50);
        if (!_fullscreenTransitionActive)
            return;

        VideoHost.SetChildVisible(true);
        _ignorePauseEvents = false;
        _fullscreenTransitionActive = false;
    }

    private async Task ResumeAfterFullscreenTransitionAsync()
    {
        try { await _mpv.SetPropertyAsync("pause", false); } catch { }
    }
    private bool _isPaused = true;
    private bool _atEnd;
    /// <summary>Videos beside the playing file, natural-ordered, and what the
    /// Previous/Next buttons and Autoplay step through. Rescanned on every open
    /// rather than on a timer: the folder's contents at load time are the list,
    /// so a file dropped in mid-film appears with the next open.</summary>
    private IReadOnlyList<string> _folderVideos = Array.Empty<string>();
    private bool _isBusy;
    private bool _ready;
    private bool _suppressUiEvents;
    private bool _updatingSeekSlider;
    private bool _updatingVolumeSlider;
    private bool _userSeeking;
    // Hidden until asked for. The remembered answer is pushed through the launch
    // (`MpvOptions.SubtitlesVisible`) and mirrored here until
    // RefreshSubtitleTracksAsync reads back what mpv actually did (0.60.45,
    // 0.60.46).
    private bool _subtitlesVisible;

    /// <summary>mpv's cache-buffering-state for this session, 0-100, or -1
    /// before it has been read. Only a Share can fall below full: a local file
    /// has no network in front of it, so the drop box only reads it there.</summary>
    private double _cacheBufferingPercent = -1;
    private bool _updatingSubtitleUi;
    private int _subtitleSid;
    private double _subtitleDelay;
    private bool _mpvReady;
    private bool _cursorHidden;
    private bool _haveCursorSample;
    private NativeMethods.POINT _lastCursorPoint;
    private DateTime _cursorStillSince = DateTime.UtcNow;
    private bool _expectingFileLoad;
    private bool _externalOpenScheduled;
    private bool _allowClose;
    private bool _shuttingDown;
    private int _openVersion;
    private int _playbackGeneration;
    private double _appliedAudioDelay;
    // While a rebuilt filter is filling its queues, avsync reads a large offset
    // that is warm-up rather than lip-sync error. The watchdog ignores samples
    // until this moment, so a live switch cannot bake the transient into the
    // rest of the film (0.60.71).
    private DateTime _audioSyncSettleUntil = DateTime.MinValue;
    private DateTime _lastOffDiagnosticAt = DateTime.MinValue;
    private int _calibrating;
    private double? _lastAvSync;
    private TaskCompletionSource<bool>? _fileLoadedTcs;
    private Window? _videoLoadingWindow;
    private TextBlock? _videoLoadingTitle;
    private int _droppedFrameCount;
    private int _processedFrameCount;
    private bool _frameStatsUpdating;
    private bool _trimMode;
    private bool _trimOutReached;
    private double? _trimIn;
    private double? _trimOut;

    // Network sharing: one PC serves the file that is playing, viewers play it
    // over HTTP and follow the host's clock. See Services/Share.
    private ShareServer? _shareServer;
    private ShareClient? _shareClient;
    private ShareWindow? _shareWindow;
    private AppearanceWindow? _appearanceWindow;
    private ReportDialog? _reportDialog;

    /// <summary>The player as it looked when it was last activated with a card
    /// standing, kept for a report that opens on the same click. The activation is
    /// what dismisses that card, so this is the only moment the picture still has
    /// it; it is dropped once a report has taken it, or after a few seconds.
    /// </summary>
    private byte[]? _standingCapture;
    private DateTime _standingCaptureAt;
    private int _standingCaptureCards;
    private const int StandingCaptureSeconds = 5;
    private PreferencesWindow? _preferencesWindow;
    private Window? _openUrlWindow;
    private UnlockDialog? _unlockWindow;
    private DispatcherTimer? _shareSampleTimer;
    private CancellationTokenSource? _shareSyncCts;
    private CancellationTokenSource? _shareWatch;
    private double _shareAudioDelay;
    private double _shareDelay;
    private double _shareRoundTrip;
    private double _shareAppliedSpeed = 1.0;

    /// <summary>
    /// How long a resync seek takes to land, averaged over the seeks this share
    /// has already made. The destination is offset by it: a seek fired at the
    /// host clock as it stands arrives that far late, and the next poll then
    /// reads the same lag again.
    /// </summary>
    private double _shareSeekLead;

    /// <summary>True while a resync seek is in flight, when `time-pos` still
    /// describes the position being left.</summary>
    private bool _shareResyncing;

    /// <summary>True while the host's pause or play is being written to mpv.</summary>
    private bool _sharePauseApplying;
    // The host's last published pause state. The button flips this, not the
    // local flag: during a resync the two disagree (the seek holds the picture),
    // and a press then asked the host for the state it was already in - the
    // 0.60.26 two-instance test caught a press during a resync sending "play" to
    // a room that was playing.
    private bool _shareHostPaused;

    private int _restartPosterToken;

    /// <summary>The last held frame, kept so a grab that cannot be taken still
    /// has something to show (see <see cref="HoldPreviousPoster"/>), with the film
    /// it came from.</summary>
    private BitmapSource? _lastPoster;
    private string? _lastPosterFile;

    private int _shareResyncCount;
    private DateTime _shareResyncSince = DateTime.MinValue;
    private DateTime _shareResyncLast = DateTime.MinValue;
    private DateTime _shareStarvedWarningAt = DateTime.MinValue;
    private DateTime _sharePauseRequestUntil = DateTime.MinValue;
    private DateTime _lightPictureWarnedAt = DateTime.MinValue;
    private bool _shareClientMode;
    private string? _shareClientName;
    private readonly string _shareClientId = Guid.NewGuid().ToString("N");
    private FrameGenerationMode? _trimSavedSmoothMotion; // frame-gen mode before Trim Mode took over
    private double _trimFrameSeconds;
    private double[]? _trimPeaks;
    private int _dragTrimHandle; // 0 = none, 1 = start border, 2 = end border
    private double _trimDragLastSeek = -1; // last mark position a live drag already sought to
    // Magnified trim readout: while a border is dragged, a thumbnail above the
    // timeline shows the waveform around that mark at a detail the whole-film
    // graph cannot. The timeline itself never zooms, so the border stays under
    // the pointer.
    private double _zoomViewStart;
    private double _zoomViewSpan;
    private double _zoomMark;
    private double[]? _zoomPeaks;
    private double _zoomPeaksStart;
    private double _zoomPeaksSpan;
    private string _zoomKey = string.Empty;
    private long _zoomRequestedAt = long.MinValue / 2;
    private CancellationTokenSource? _zoomCts;
    private readonly Stopwatch _zoomClock = Stopwatch.StartNew();
    private const double TrimZoomMaxSeconds = 12.0;
    private readonly object _trimLock = new();
    private ExportTrimDialog? _trimExportDialog;
    private CancellationTokenSource? _trimExportCts;

    // A photo handed in on the command line is decoded while the window's XAML
    // is still loading, so the first paint already has the picture in it.
    private readonly Task<BitmapImage?>? _photoPreloadTask;
    private readonly string? _photoPreloadPath;

    /// <summary>The tag beside the app name in the title bar: `ALPHA 0.31`.
    /// It is read from the assembly version, which the build stamps from
    /// `<Version>` in the project file, so bumping the release version moves
    /// the badge with it and the two can never disagree (it used to be a
    /// hard-coded `BETA` that no release ever changed).</summary>
    /// <summary>The sidebar's control tree, built the first time something needs
    /// it. The refresh paths that run while the window is coming up skip a
    /// sidebar that does not exist yet, and <see cref="CreateSidebar"/> replays
    /// them once it does, so the sidebar's 690 lines of XAML are parsed after
    /// the shell is on screen instead of inside InitializeComponent.</summary>
    private SidebarView Sidebar => _sidebar ??= CreateSidebar();

    private SidebarView? _sidebar;

    /// <summary>The first-launch tour while it is on screen. It is built in code
    /// only when the tour is due, and it owns its own voice, so nothing about it
    /// exists on a launch that has already seen it (0.60.49).</summary>
    private TourOverlay? _tour;

    /// <summary>The borderless window the tour layer is drawn in, over this one and
    /// over the picture's HwndHost. Null unless the tour is on screen.</summary>
    private Window? _tourWindow;

    /// <summary>True when the tour revealed the dropped-frame counter for its own
    /// stop, so it can put it back afterwards (0.60.54).</summary>
    private bool _tourShownDropBox;

    /// <summary>True while the tour is holding the film. The first open with a
    /// feature film played under the whole walkthrough, so playback stops when
    /// the tour appears - or when the film becomes ready underneath it - and is
    /// resumed once the tour closes (0.60.74).</summary>
    private bool _tourHoldsPlayback;

    /// <summary>The tour's walk through the counter's verdicts, and which one it
    /// is on (0.60.54).</summary>
    private DispatcherTimer? _tourDropBoxDemo;
    private int _tourDropBoxState;

    /// <summary>Builds the sidebar and hands it back; the smoke run uses it to
    /// check cards the window no longer names directly.</summary>
    internal SidebarView EnsureSidebar() => Sidebar;

    /// <summary>True once the built tree is the flyout's content.</summary>
    internal bool IsSidebarHosted => ReferenceEquals(SidebarPopup.Child, _sidebar);

    /// <summary>Builds the sidebar tree, places it in the flyout and wiring the
    /// interactions it raises to this window's handlers. Runs once.</summary>
    private SidebarView CreateSidebar()
    {
        var clock = Stopwatch.StartNew();
        var view = new SidebarView();
        view.OpenFileRequested += OpenFileButton_Click;
        view.TabSelected += SidebarTab_Click;
        view.CloseRequested += SidebarCloseButton_Click;
        view.HistoryToggled += HistoryToggle_Changed;
        view.UpscaleToggled += UpscaleToggle_Changed;
        view.SharpnessChanged += SharpnessSlider_ValueChanged;
        view.FrameGenModeRequested += FrameGenMode_Click;
        view.ComputePackRequested += ComputePackDownload_Click;

        view.FrameEngineRequested += FrameEngine_Click;
        view.SvpFlowPathRequested += SvpFlowPath_Click;
        view.TuningScaleChanged += TuningScaleSlider_ValueChanged;
        view.TuningScaleCommitted += TuningScaleSlider_DragCompleted;
        view.TuningRateRequested += TuningRate_Click;
        view.HdrModeChanged += HdrModeCombo_Changed;
        view.HdrDisplayChanged += HdrDisplayCombo_Changed;
        view.HdrCalibrateRequested += HdrCalibrateButton_Click;
        view.DebandToggled += DebandToggle_Changed;
        view.LowPowerToggled += LowPowerToggle_Changed;
        view.AudioDeviceChanged += AudioDeviceCombo_Changed;
        view.AudioOutputToggled += AudioOutputToggle_Changed;
        view.AudioProcessingToggled += AudioProcessingToggle_Changed;
        view.AudioTrackChanged += AudioTrackCombo_SelectionChanged;
        view.EqTargetChanged += EqTargetCombo_SelectionChanged;
        view.EqPresetChanged += EqPresetCombo_SelectionChanged;
        view.AudioDelayChanged += AudioDelaySlider_ValueChanged;
        view.AudioDelayResetRequested += AudioDelayReset_Click;
        view.EqResetRequested += EqReset_Click;

        SidebarPopup.Child = view;

        // The cards follow the interface language too. The sidebar is the content
        // of a popup, so it is not in this window's tree and the walk that runs at
        // startup - and on every language change - never reached it: a Chinese
        // session showed every card in English (2026-11-28). Its own tree is
        // complete here, so it is walked once, now, and again on a switch below.
        UiTranslator.Apply(view);
        var viewMs = clock.ElapsedMilliseconds;
        _ = PopulateAudioDevicesAsync(view);
        _sidebar = view;

        // Everything the window wrote into the cards while they did not exist.
        BuildEqUi();
        var eqMs = clock.ElapsedMilliseconds;
        ApplySettingsToUi();
        var settingsMs = clock.ElapsedMilliseconds;
        PopulateRecentFiles();
        UpdateMediaInfoUi();
        var totalMs = clock.ElapsedMilliseconds;
        // The split matters: the whole build used to sit on the first click, and
        // "sidebar built (591 ms)" does not say which card costs what (0.60.75).
        StartupTrace.Mark($"sidebar built ({totalMs} ms: view {viewMs}, eq {eqMs - viewMs}, "
            + $"settings {settingsMs - eqMs}, recents {totalMs - settingsMs})");
        return view;
    }

    /// <summary>
    /// Stops the film for the tour unless it is already stopped. The first open
    /// with a feature film began playing before the walkthrough appeared, so the
    /// viewer's first minute ran under the captions; the tour now holds the film
    /// for as long as it is on screen (0.60.74).
    /// </summary>
    private async Task<bool> HoldPlaybackForTourAsync()
    {
        if (!_mpvReady || _currentFile is null || _isPaused || _atEnd)
            return false;

        try
        {
            await _mpv.SetPropertyAsync("pause", true);
            _isPaused = true;
            UpdatePlaybackUi();
            AppLog.Write("tour: playback paused for the tour");
            return true;
        }
        catch
        {
            // The film keeps playing; the tour still works over it.
            return false;
        }
    }

    /// <summary>Gives back the film a tour held, once the tour has gone.</summary>
    private async Task ReleasePlaybackAfterTourAsync()
    {
        if (!_tourHoldsPlayback)
            return;

        _tourHoldsPlayback = false;
        if (_shuttingDown || _closingWindow || !_mpvReady || _atEnd)
            return;

        _isPaused = false;
        await EnsureRunningAsync(false, "Playback did not resume \u00b7 press Play to continue");
        UpdatePlaybackUi();
        AppLog.Write("tour: playback resumed after the tour");
    }

    /// <summary>
    /// Offers the tour once per install, and only while nothing else owns the
    /// window. It waits for the window's own fade-in first, so the first thing the
    /// user sees is the player and not a layer on top of a half-drawn window.
    ///
    /// The gate is <see cref="AppSettings.TourSeen"/> alone (0.60.50). 0.60.49
    /// also required that no settings file existed at load, which reads like "a new
    /// install" but is a state the player can never be in again: the reset in the
    /// right-click menu writes a fresh settings file immediately, so the next
    /// launch found one and stayed silent - and a fresh install's first run writes
    /// it on close, so a second run of that same new install stayed silent too.
    /// The flag is what actually records "this install has had its tour".
    /// </summary>
    /// <param name="replay">Started from the video menu rather than offered on a
    /// first launch: the once-per-install gate and the fade-in wait belong to the
    /// offer, and asking for the tour again is not an offer to be declined
    /// (0.60.74).</param>
    private async Task StartTourAsync(bool replay = false)
    {
        if ((_settings.TourSeen && !replay) || _photoMode || _shuttingDown)
            return;

        // The smoke run builds the real window; it must not speak.
        if (Environment.GetCommandLineArgs()
            .Any(argument => string.Equals(argument, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
            return;

        if (!replay)
            await Task.Delay(700);
        if (!IsLoaded || _shuttingDown || _tour is not null)
            return;

        // Each stop carries the work that showing it needs: the sidebar's cards
        // only exist to be measured once the flyout is open and scrolled, and the
        // greeting rings nothing at all (0.60.52).
        var stops = new List<TourStop>();
        foreach (var step in TourScript.Steps)
        {
            var stop = BuildTourStop(step);
            if (stop is not null)
                stops.Add(stop);
        }

        if (stops.Count < 3)
            return;

        // Remembered before it plays: the tour is offered exactly once per install,
        // even if it is skipped in the first second. A replay changes nothing.
        if (!_settings.TourSeen)
        {
            _settings.TourSeen = true;
            SaveSettings();
        }

        var tour = new TourOverlay(stops);

        // A window of its own, not a child of the root grid: the picture is an
        // HwndHost and paints over the WPF tree whatever the z-order, so a tour
        // that runs with a film open - a fresh install launched by double-clicking
        // the film, or the sidebar's replay item - had its scrim, rings and
        // captions behind the picture, and only the black surface showed
        // (2026-11-26). A Popup was that escape until it was measured here: on a
        // 150 % desktop its window came out 312 DIP shorter than the layer it was
        // told to carry, whatever size the child asked for, and SetWindowPos could
        // not make it taller - so the dim stopped at a hard seam partway down the
        // window and every card placed below it (the dropped frames counter, the
        // transport bar) was clipped away (2026-11-28). A borderless owned window
        // is placed by the same device-pixel call that lights up the video loading
        // card, and takes the size it is given.
        var layer = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Owner = this,
            Content = tour
        };

        // Esc has to end the tour whichever of the two windows has the keys: the
        // layer never activates by itself, but a click on its Skip button does make
        // it active.
        layer.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;

            tour.Skip();
            e.Handled = true;
        };

        tour.Closed += (_, _) =>
        {
            // A skip can land in the middle of the counter's walk; it must not
            // leave a faked verdict on screen.
            EndDropBoxTourDemo();
            if (ReferenceEquals(_tourWindow, layer))
                _tourWindow = null;
            layer.Close();
            if (ReferenceEquals(_tour, tour))
                _tour = null;
            tour.Dispose();
            _ = ReleasePlaybackAfterTourAsync();
        };

        _tour = tour;
        _tourWindow = layer;

        layer.Show();
        SizeTourLayer(tour);
        tour.Start();

        // A film already playing when the tour arrives stops for it; one that
        // becomes ready underneath the tour is held by StartPlaybackAsync, and
        // both are released by the close above (0.60.74).
        _tourHoldsPlayback = await HoldPlaybackForTourAsync();

        AppLog.Write(
            $"tour: started ({stops.Count} stops, clips {TourScript.NarrationSet(LocalizationService.CurrentId) ?? "none"}, " +
            $"language {LocalizationService.CurrentId})");
    }

    /// <summary>
    /// One tour stop, with the work showing it needs.
    ///
    /// The sidebar's stops open the flyout, pick the tab and scroll the card into
    /// view before the caption is placed, and the last of them shuts it again - so
    /// the ring is always on something the viewer can actually see (0.60.52).
    /// </summary>
    private TourStop? BuildTourStop(TourStep step)
    {
        switch (step.Key)
        {
            case "welcome":
                return new TourStop(step, Ring: false, Card: TourCardSide.Centre);

            case "outro":
                // The sign-off draws the same centred card the greeting opened
                // with, so the tour ends where it began (0.60.52).
                return new TourStop(step, Ring: false, Card: TourCardSide.Centre);

            case "sidebar":
                return new TourStop(step,
                    Anchor: tour => SidebarArea(tour),
                    Prepare: OpenSidebarForTourAsync,
                    Ring: false,
                    Card: TourCardSide.Right);

            case "enhancement":
            case "frame-generation":
            case "hdr":
            case "deband":
            case "low-power":
            case "audio-sync":
            case "night-mode":
            case "dialogue":
            case "level":
            case "output":
            case "spatializer":
            case "processing":
                return SidebarTourStop(step,
                    step.Key is "audio-sync" or "processing" or "night-mode" or "dialogue"
                        or "level" or "output" or "spatializer");

            case "picture":
                return new TourStop(step,
                    Target: () => VideoAreaGrid,
                    Prepare: CloseSidebarForTourAsync);

            case "community":
                // The title bar's three service buttons stand side by side and the
                // line names all three, so the ring takes the row rather than one of
                // them: a tip, the community server and the report card
                // (2026-11-30).
                return new TourStop(step,
                    Anchor: tour => TitleButtonsArea(tour),
                    Prepare: CloseSidebarForTourAsync);

            case "dropped-frames":
                // The counter is hidden while nothing is playing, so this stop
                // shows it with the line it carries when nothing is dropping - the
                // box a viewer meets the first time a film plays smoothly.
                return new TourStop(step,
                    Target: () => DropDiagnosisBox,
                    Prepare: ShowDropBoxForTourAsync,
                    Restore: HideDropBoxAfterTourAsync);
        }

        FrameworkElement? target = step.Key switch
        {
            "transport" => ControlsBar,
            "trim" => TrimButton,
            "subtitles" => SubtitleButton,
            "share" => ShareButton,
            _ => null
        };

        // A control that is not on screen (a photo hides the transport) is not
        // worth an arrow: the stop is dropped rather than pointing at nothing.
        if (target is null || !target.IsVisible || target.ActualWidth < 1)
            return null;

        // The transport bar fills the window, so there is no room outside it for a
        // ring: this stop draws its ring inside the bar, where the stroke sits on the
        // bar's own face rather than on the window's edge (0.60.65).
        // The bar's own 10 DIP inset put the ring's bottom stroke through the
        // play/pause button, so the bottom edge drops to the bar's last two pixels:
        // the bar reads as bracketed from the top and sides, and the button is whole
        // (0.60.68).
        return new TourStop(step, Target: () => target,
            RingInset: step.Key == "transport" ? 10 : 0,
            RingInsetBottom: step.Key == "transport" ? 2 : null);
    }

    private TourStop? SidebarTourStop(TourStep step, bool audio)
    {
        var card = Sidebar.TourTarget(step.Key);
        if (card is null)
            return null;

        return new TourStop(step,
            Anchor: tour => SidebarCardArea(tour, card),
            Prepare: () => PrepareSidebarCardAsync(audio, card),
            Restore: ClearSidebarTourAsync,
            Ring: false,
            Card: TourCardSide.Right);
    }

    /// <summary>
    /// Waits for the dispatcher to finish the layout a stop depends on, instead
    /// of guessing at a delay.
    ///
    /// <paramref name="ready"/> is asked again after every pass and has to hold
    /// twice in a row, so a value that is about to change again - a card measured
    /// half-way through its scroll, the column caught mid-push - is not taken as
    /// settled. Awaiting a Loaded-priority callback is what lets the frame the
    /// check asked for happen: Render runs above Loaded, so the next pass sees the
    /// result instead of the request - and the pause after it keeps the wait from
    /// running through the frames it is waiting for (0.60.54, yielding in 0.60.55).
    /// The timeout keeps a stop from stalling the tour when something never settles
    /// at all.
    /// </summary>
    private async Task WaitForLayoutAsync(Func<bool> ready, int timeoutMs = 2000)
    {
        var clock = Stopwatch.StartNew();
        var settled = 0;
        while (settled < 2)
        {
            if (clock.ElapsedMilliseconds > timeoutMs)
            {
                AppLog.Write($"tour: layout wait gave up after {clock.ElapsedMilliseconds} ms");
                return;
            }

            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

            // A pass at Loaded priority does not give the render pass a turn: the
            // dispatcher drains that level before it draws, so a loop that only
            // awaits it spins through the whole wait without a frame - the sidebar
            // push it is waiting on lost frames mid-slide (seen on the second run,
            // 2026-11-26). The short sleep hands the pump back, so the animation it
            // waits for actually advances.
            await Task.Delay(8);
            settled = ready() ? settled + 1 : 0;
        }
    }

    /// <summary>Opens the flyout if it is shut and waits until it is really on
    /// screen: open, laid out, and with the column push that decides how much of
    /// it is visible finished - the cards cannot be measured before that
    /// (0.60.52, waited on instead of timed in 0.60.54).</summary>
    private async Task OpenSidebarForTourAsync()
    {
        if (!SidebarPopup.IsOpen)
            ToggleSidebar();

        await WaitForLayoutAsync(() =>
            SidebarPopup.IsOpen
            && Sidebar.Root.IsVisible
            && Sidebar.Root.ActualWidth > 1
            && (_isFullscreen || _sidebarColumn >= SidebarView.ColumnWidth - 0.5));
    }

    private async Task PrepareSidebarCardAsync(bool audio, FrameworkElement card)
    {
        await OpenSidebarForTourAsync();
        Sidebar.SelectTab(audio);

        // A tab swap is a visibility swap, so the list being shown needs a pass
        // before a scroll has anywhere to go.
        await WaitForLayoutAsync(() => Sidebar.IsTabListed(audio));
        card.BringIntoView();
        await WaitForLayoutAsync(() => Sidebar.IsTourCardInViewport(card));
        Sidebar.ShowTourRing(card);
    }

    private Task ClearSidebarTourAsync()
    {
        Sidebar.ClearTourRing();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Shows the dropped-frame counter for its own stop.
    ///
    /// With nothing playing it is collapsed and the stop would be skipped, so the
    /// tour shows it and walks it through the three verdicts a viewer will meet: a
    /// picture that is not losing frames, the amber warning that names the feature
    /// to turn down, and the red one for playback that has visibly stopped - the
    /// same colours, glow and wording the live box uses, because they come from
    /// <see cref="ApplyDiagnosisLook"/> and <see cref="DropDiagnosis"/>. With a film
    /// already open the box is reporting for real, so the stop only rings it
    /// (0.60.54).
    /// </summary>
    private async Task ShowDropBoxForTourAsync()
    {
        if (_media is not null && !_photoMode)
        {
            await WaitForLayoutAsync(() => DropDiagnosisBox.IsVisible && DropDiagnosisBox.ActualWidth > 1);
            return;
        }

        _tourShownDropBox = DropDiagnosisBox.Visibility != Visibility.Visible;
        DropDiagnosisBox.Visibility = Visibility.Visible;
        _tourDropBoxState = 0;
        ShowTourDropState(0);
        await WaitForLayoutAsync(() => DropDiagnosisBox.IsVisible && DropDiagnosisBox.ActualWidth > 1);

        _tourDropBoxDemo?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        timer.Tick += (_, _) =>
        {
            if (_tourDropBoxState >= 2)
                return;

            _tourDropBoxState++;
            ShowTourDropState(_tourDropBoxState);
            // The verdict sets the box's width, and a fresh verdict has not been laid
            // out yet when this tick returns: repositioning straight away cut the
            // warning's ring to the width the smooth verdict left, so the amber advice
            // ran outside the ring and under the dim layer. The layout is forced here
            // so the ring is cut to the box it is drawn around (0.60.63).
            DropDiagnosisBox.UpdateLayout();
            _tour?.Reposition();
        };
        _tourDropBoxDemo = timer;
        timer.Start();
    }

    /// <summary>The three verdicts, word for word what the live box says, with the
    /// look it gives them: success, the warning that names a feature, and the
    /// critical one for a stalled picture.</summary>
    private void ShowTourDropState(int state)
    {
        AppLog.Write($"tour: drop box {(state == 0 ? "smooth" : state == 1 ? "warning" : "critical")}");
        switch (state)
        {
            case 1:
                DropHeadlineText.Text = "Dropped frames 6.4%";
                DropAdviceText.Text = "Lower the Frame Generation resolution";
                DropDiagnosisBox.ToolTip =
                    "The generator cannot keep up at this rate and resolution, so it is the feature to turn down.";
                ApplyDiagnosisLook(DropSeverity.Warning);
                break;

            case 2:
                DropHeadlineText.Text = "Playback is stalled";
                DropAdviceText.Text = "Lower Frame Generation, or switch it off";
                DropDiagnosisBox.ToolTip =
                    "Playback is running but no frame has been presented for several seconds.";
                ApplyDiagnosisLook(DropSeverity.Critical);
                break;

            default:
                DropHeadlineText.Text = "No dropped frames";
                DropAdviceText.Text = "Playback is smooth";
                DropDiagnosisBox.ToolTip = "Every frame the player presented arrived on time.";
                ApplyDiagnosisLook(DropSeverity.Smooth);
                break;
        }
    }

    private Task HideDropBoxAfterTourAsync()
    {
        EndDropBoxTourDemo();
        return Task.CompletedTask;
    }

    /// <summary>Stops the demonstration and puts the box back the way it was: it
    /// only collapses and repaints when the tour was the one showing it.</summary>
    private void EndDropBoxTourDemo()
    {
        _tourDropBoxDemo?.Stop();
        _tourDropBoxDemo = null;
        _tourDropBoxState = 0;

        if (!_tourShownDropBox)
            return;

        _tourShownDropBox = false;
        if (_media is not null && !_photoMode)
            return;

        DropDiagnosisBox.Visibility = Visibility.Collapsed;
        ApplyDiagnosisLook(DropSeverity.Smooth);
    }

    /// <summary>Shuts the flyout before the tour returns to the window's own
    /// controls, with the ramp finished rather than mid-flight (0.60.52).</summary>
    private async Task CloseSidebarForTourAsync()
    {
        Sidebar.ClearTourRing();
        if (!SidebarPopup.IsOpen)
            return;

        CloseSidebarAnimated();
        await WaitForLayoutAsync(() => !SidebarPopup.IsOpen || _sidebarColumn <= 0.5);
    }

    /// <summary>The flyout's own area, for the stop that introduces it.</summary>
    private Rect? SidebarArea(TourOverlay tour)
        => SidebarPopup.IsOpen ? ScreenRect(tour, Sidebar.Root) : null;

    /// <summary>
    /// The title bar's three service buttons as one area: the tip, the community
    /// server and the bug report stand beside each other in that row, and the
    /// stop's line talks about all three, so the ring brackets the row instead of
    /// singling out one button (2026-11-30).
    /// </summary>
    private Rect? TitleButtonsArea(TourOverlay tour)
    {
        if (ScreenRect(tour, DiscordButton) is not { } community
            || ScreenRect(tour, BugReportButton) is not { } report)
            return null;

        var left = community.Left;
        var right = report.Right;
        if (ScreenRect(tour, DonateButton) is { } tip)
        {
            left = Math.Min(left, tip.Left);
            right = Math.Max(right, tip.Right);
        }

        return new Rect(left, community.Top, right - left, community.Height);
    }

    /// <summary>A sidebar card's area. The flyout is a separate window, so the
    /// corners go through screen coordinates to reach the tour layer.
    ///
    /// The rect reaches to the panel's own right edge rather than stopping at the
    /// card's: the caption and its arrow are placed off this rect's right side,
    /// and the panel is a window of its own drawn over the tour layer, so an arrow
    /// only 8 DIP past the card was still inside the panel and the panel covered
    /// it (2026-11-26).</summary>
    private Rect? SidebarCardArea(TourOverlay tour, FrameworkElement card)
    {
        if (!card.IsVisible || ScreenRect(tour, card) is not { } rect)
            return null;

        if (SidebarPopup.IsOpen && ScreenRect(tour, Sidebar.Root) is { } panel)
            rect = new Rect(rect.Left, rect.Top,
                Math.Max(rect.Width, panel.Right - rect.Left), rect.Height);

        return rect;
    }

    private static Rect? ScreenRect(TourOverlay tour, FrameworkElement element)
    {
        if (element.ActualWidth < 1 || element.ActualHeight < 1)
            return null;

        try
        {
            var origin = element.PointToScreen(new Point(0, 0));
            var corner = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            return tour.FromScreen(origin, corner);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The tree's own test build lives in a folder called `dev`, and the badge
    /// says what the copy in front of you is: `DEV 0.60.83` for the private build made to
    /// test a change, `BETA 0.60.83` for the build that is published (2026-11-30). The
    /// numbering is one sequence - a beta carries the version its dev build carried - so
    /// the stage word, not the number, is what tells the two apart.</summary>
    internal static bool IsDevBuild { get; } = string.Equals(
        new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name,
        "dev",
        StringComparison.OrdinalIgnoreCase);

    private void SetVersionBadge()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;

        // 0.60.83 reads as "DEV 0.60.83" from `dev\` and "BETA 0.60.83" from `dist`;
        // a patch release keeps its third part. The stage word is the line: what used to
        // be called Alpha is this string, and what used to be DEV in both is now split.
        var stage = IsDevBuild ? "DEV" : "BETA";
        var badge = version is null
            ? stage
            : version.Build > 0
                ? $"{stage} {version.Major}.{version.Minor}.{version.Build}"
                : $"{stage} {version.Major}.{version.Minor}";

        VersionBadgeText.Text = badge;
        AppLog.Write($"build: {badge}{(IsDevBuild ? " · dev" : "")} from {AppContext.BaseDirectory}");
    }

    /// <summary>
    /// The update check's two states on the title bar's left button: idle, and a
    /// green mark with a glow once a check has found a newer build. No update source
    /// is wired yet, so only the idle state is ever reached today; the lit one is
    /// here so a check has somewhere to report when it arrives.
    /// </summary>
    public void SetUpdateAvailable(bool available)
    {
        if (!available)
        {
            UpdateButton.ClearValue(Control.ForegroundProperty);
            UpdateButton.ClearValue(UIElement.EffectProperty);
            UpdateButton.ToolTip = LocalizationService.T("Check for updates");
            return;
        }

        var green = new SolidColorBrush(Color.FromRgb(0x3B, 0xD1, 0x6F));
        green.Freeze();
        UpdateButton.Foreground = green;
        UpdateButton.Effect = new DropShadowEffect
        {
            Color = green.Color,
            ShadowDepth = 0,
            BlurRadius = 18,
            Opacity = 0.95
        };
        UpdateButton.ToolTip = LocalizationService.T("Update available");
        AppLog.Write("update: a newer build is available");
    }

    /// <summary>The update check, once there is one: a daily check on startup, an
    /// on-demand check from the title bar's button, and the badge's green state
    /// when either finds a newer build. Today the button says so in the log.</summary>
    private void UpdateButton_Click(object sender, RoutedEventArgs e)
        => AppLog.Write("update: check requested - no update source is wired yet");

    private void DiscordButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CommunityLinks.ServerAvailable)
        {
            AppLog.Write("link: no community server is wired yet");
            return;
        }

        AppLog.Write("link: community server " + CommunityLinks.ServerUrl);
        CommunityLinks.Open(CommunityLinks.ServerUrl);
    }

    /// <summary>The tip button is a link, not a card: a press hands the browser
    /// <see cref="CommunityLinks.TipUrl"/> and that is the whole feature. A card
    /// stood here until 2026-11-30 and only asked the reader to press again, so
    /// the heart now opens the page directly. It is hidden outright while that
    /// address is empty, so a build with no tip page offers no button rather than
    /// a dead one.</summary>
    private void DonateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CommunityLinks.TipAvailable)
        {
            AppLog.Write("tip: no tip address is wired yet");
            return;
        }

        AppLog.Write("tip: opened " + CommunityLinks.TipUrl);
        CommunityLinks.Open(CommunityLinks.TipUrl);
    }

    /// <summary>The report button: the block the player can write about itself goes
    /// on the clipboard, then the support channel opens. A report pasted into a
    /// chat without a version and a log cannot be acted on, and asking a user to
    /// find three paths by hand loses most of them, so both are one click.
    /// The clipboard write happens first and is not undone by a browser that will
    /// not open - the text is still the useful half.</summary>
    private void BugReportButton_Click(object sender, RoutedEventArgs e)
    {
        // One screen, not a clipboard and a browser: the card asks what happened,
        // shows what will be sent, and posts it. A failed post leaves the details
        // on the clipboard for the community server, which is the only fallback
        // that needs no inbox.
        if (!ReportSink.Available)
        {
            AppLog.Write("report: no inbox is configured in this build");
            return;
        }

        if (_reportDialog is { IsVisible: true })
        {
            _reportDialog.Activate();
            return;
        }

        // The picture comes from the moment the player was activated, not from this
        // click: a card standing over the player is usually half of what the report
        // is about, and the activation that this button press caused is also what
        // dismisses it (MainWindow_Activated). A grab taken here would show the
        // player with that evidence already gone; one taken there, before the close
        // is scheduled, still has it (2026-11-30).
        var captured = StandingCapture(out var standingCards, out var fromActivation);
        if (captured is not null)
        {
            var when = fromActivation ? "when the player was activated" : "at the click";
            AppLog.Write($"report: screenshot {captured.Length / 1024} KB taken {when} ({standingCards} card(s) standing)");
        }

        // Modeless, like the appearance and calibration cards: a modal dialog
        // disables its owner, so a click on the player could not reach it and the
        // card would not close the way every other card does (0.60.83).
        var dialog = new ReportDialog(_settings, captured) { Owner = this };
        _reportDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_reportDialog, dialog))
                _reportDialog = null;
        };
        dialog.Show();
    }

    public MainWindow(string? preloadImage = null)
    {
        if (preloadImage is not null && MediaFormats.IsImage(preloadImage) && !AnimatedGif.IsGif(preloadImage))
        {
            _photoPreloadPath = Path.GetFullPath(preloadImage);
            var path = _photoPreloadPath;
            _photoPreloadTask = Task.Run(() => PhotoImage.Load(path));
        }

        InitializeComponent();

        // mpv's child window belongs to another process. Moving it while mpv is
        // not answering holds the window manager's lock, and this window stops
        // drawing behind it, so the host asks first and skips the send until the
        // player answers again (0.60.80).
        VideoHost.CanResizeChild = () => _mpv.IsResponsive;

        // The speech card lives on the subtitle button, not in the sidebar, so
        // its interactions are wired once here rather than by the sidebar view.
        SubtitlesCard.AsrRequested += Asr_Click;
        SubtitlesCard.AsrLanguageChanged += AsrLanguageCombo_Changed;
        StartupTrace.Mark("xaml loaded");
        // Fades the window in over its first frames, which are the slow ones.
        UiFx.FadeInWindow(this);
        SetVersionBadge();
        // The look is already installed by App.OnStartup, so the chrome can wear
        // it before the first frame is drawn (0.60.79).
        ApplyLookChrome();
        LoadDiagnosisBrushes();
        _upscale = new UpscaleShaderService();
        _hdr = new HdrCorrectionService();
        StartupTrace.Mark("shader services ready");
        _settings = _settingsService.Load();
        // What the key in the settings file unlocks. No network, no account: the
        // check is a signature over the key's own bytes (see Entitlement).
        Entitlement.Load(_settings.ExportKey);
        AudioLanguageBox.Text = _settings.AudioLanguages;
        SubtitleLanguageBox.Text = _settings.SubtitleLanguages;
        StartupTrace.Mark("settings loaded");
        // A snapshot costs a few file reads and means any later report arrives
        // with the machine, display, settings and log tail already attached.
        DiagnosticsService.WriteStartup(_settings, AppLog.FilePath);
        // A 0xC0000005 inside mpv leaves nothing behind without a dump, so the
        // per-user WER entry for mpv.exe is ensured before playback can start.
        CrashDumpService.EnsureLocalDumps();
        RifeTuningService.EnsureHighPerformancePreference();
        StartupTrace.Mark("gpu preference applied");
        BuildShortcutMap();

        // File history is opt-in. Turning it off must also erase anything
        // persisted by an older build or by a previous enabled session.
        if (!_settings.FileHistoryEnabled && _settings.RecentFiles.Count > 0)
        {
            _settings.RecentFiles.Clear();
            _settingsService.Save(_settings);
        }

        _sharpnessDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _sharpnessDebounce.Tick += SharpnessDebounce_Tick;
        _framegenDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _framegenDebounce.Tick += FramegenDebounce_Tick;
        _audioDspDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _audioDspDebounce.Tick += AudioDspDebounce_Tick;
        _fullscreenChromeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FullscreenChromePollMs) };
        _fullscreenChromeTimer.Tick += FullscreenChromeTimer_Tick;
        // Both fullscreen bars enter and leave on the sidebar's ramp, each one
        // starting a bar-height outside its own edge (0.60.48).
        _fullscreenTopBar = new FullscreenBar(FullscreenTopBarPopup, FullscreenTopBar, FullscreenTopBarSlide, fromTop: true);
        _fullscreenBottomBar = new FullscreenBar(FullscreenBottomBarPopup, FullscreenBottomBarChrome, FullscreenBottomBarSlide, fromTop: false);
        // Not started here: the pointer only has something to hide over a film, so
        // UpdateCursorPoll starts and stops it with playback (0.60.11).
        _cursorIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _cursorIdleTimer.Tick += CursorIdleTimer_Tick;
        _statusToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusToastTimer.Tick += StatusToastTimer_Tick;
        _volumeNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _volumeNoticeTimer.Tick += VolumeNoticeTimer_Tick;
        _performanceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _performanceTimer.Tick += PerformanceTimer_Tick;
        _glassTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(GlassRefreshMs) };
        _glassTimer.Tick += GlassTimer_Tick;
        // The look is installed before the window exists, so the glass timer
        // starts when there is something to capture.
        Loaded += (_, _) => UpdateGlassTimer();
        StateChanged += (_, _) => UpdateGlassTimer();
        _shaderCompileTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _shaderCompileTimer.Tick += ShaderCompileTimer_Tick;
        _photoNavTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _photoNavTimer.Tick += PhotoNavTimer_Tick;
        BuildEqUi();
        _photoAnimationTimer = new DispatcherTimer();
        _photoAnimationTimer.Tick += PhotoAnimationTimer_Tick;
        UiWatchdog.Start();

        _mpv.PropertyChanged += Mpv_PropertyChanged;
        _mpv.EventReceived += Mpv_EventReceived;
        _mpv.ProcessExited += Mpv_ProcessExited;
        _mpv.VapourSynthFilterCreationFailed += Mpv_VapourSynthFilterCreationFailed;
        _mpv.DeviceMemoryExhausted += Mpv_DeviceMemoryExhausted;

        VideoHost.LeftClick += VideoHost_LeftClick;
        VideoHost.DoubleClick += VideoHost_DoubleClick;
        VideoHost.RightClick += (_, _) => ShowVideoMenu();
        VideoHost.VideoMouseWheel += VideoHost_MouseWheel;
        VideoHost.FilesDropped += VideoHost_FilesDropped;
        SeekSlider.LostMouseCapture += SeekSlider_LostMouseCapture;
        SeekSlider.SizeChanged += (_, _) => UpdatePlayhead();
        ChapterMarksCanvas.SizeChanged += (_, _) => DrawChapterMarks();
        VolumeSlider.SizeChanged += (_, _) => UpdateVolumeReadout();
        VideoFrame.SizeChanged += (_, _) =>
        {
            if (VolumeNoticePopup.IsOpen)
                PlaceVolumeNotice();
        };
        Deactivated += MainWindow_Deactivated;
        Activated += MainWindow_Activated;
        TrimWaveformCanvas.SizeChanged += TrimWaveformCanvas_SizeChanged;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreDisplayModeSafely();
        if (Application.Current is { } app)
            app.SessionEnding += (_, _) => RestoreDisplayModeSafely();

        ApplySettingsToUi();
        RestoreWindowBounds();
        PopulateRecentFiles();
        LocationChanged += (_, _) =>
        {
            PositionVideoLoadingWindow();
            FitTourWindow();
        };
        _ready = true;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        StartupTrace.Mark("window loaded");
        _mainHwnd = new WindowInteropHelper(this).Handle;
        ShowVideoSurface(false);
        UpdateWindowChromeState();
        // The tip button exists only when there is a tip page to open, so a build
        // published before that address is filled shows one button fewer rather
        // than one that goes nowhere.
        DonateButton.Visibility = CommunityLinks.TipAvailable ? Visibility.Visible : Visibility.Collapsed;
        DiscordButton.Visibility = CommunityLinks.ServerAvailable ? Visibility.Visible : Visibility.Collapsed;
        BugReportButton.Visibility = CommunityLinks.SupportAvailable ? Visibility.Visible : Visibility.Collapsed;
        UpdateUpscaleStatus();
        UpdateFramegenUi();
        UpdatePlaybackUi();
        UpdateMediaInfoUi();
        UpdatePerformanceText();
        _performanceTimer.Start();

        // The interface language: the first walk translates every literal the pack
        // carries, and a language picked in Preferences re-walks the window.
        UiTranslator.Apply(this);
        LocalizationService.Changed += OnLanguageChanged;
        UpdateLanguageNotice();

        _ = StartTourAsync();

        // One rule for both paths: a path on this disk, or a stream address.
        var startupFile = App.FindMediaArgument(Environment.GetCommandLineArgs().Skip(1))
            ?? (Application.Current as App)?.TakePendingFile();
        if (startupFile is not null)
            _ = OpenMediaAsync(startupFile);
        else
            _ = WarmSidebarAsync();
    }

    /// <summary>
    /// Builds the flyout once the window is idle, so the first click on the
    /// toggle only shows it. The tree is lazy on purpose - nothing is built on a
    /// launch that never opens the panel - but building it inside the click means
    /// the panel took 629 ms to appear where a warm toggle takes 31 ms, which is
    /// what the lazy load was never meant to cost (0.60.75).
    /// </summary>
    private async Task WarmSidebarAsync()
    {
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (_sidebar is not null || _tour is not null || _photoMode || _shuttingDown)
                return;

            var clock = Stopwatch.StartNew();
            _ = Sidebar;
            AppLog.Write($"sidebar warm: built before the first click ({clock.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            // A warm beat that fails must not affect the launch; the first click
            // still builds the tree exactly as before.
            AppLog.Write($"sidebar warm failed: {ex.GetType().Name}");
        }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _mainHwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_mainHwnd);
        _hwndSource?.AddHook(WindowProcHook);
        ApplyDwmAttributes();
        // The theme was installed before the window existed; the glass backdrop
        // needs the window shown, so it follows activation (0.60.79).
        Activated += (_, _) => RefreshGlassBackdrop();
        // The snapshot follows the window while it is being moved and stops
        // shortly after the last event: a still window has a still desktop
        // behind it, so a timer that ran anyway was paying for nothing
        // (2026-11-29).
        LocationChanged += (_, _) => GlassMoved();
        SizeChanged += (_, _) => GlassMoved();

        // Maximize only after the chrome hook is in place so the window uses
        // the monitor work area instead of covering the taskbar.
        if (_settings.WindowMaximized && WindowState != WindowState.Maximized)
            WindowState = WindowState.Maximized;
    }

    private IntPtr WindowProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // The OS sizing loop for a border drag. mpv's child is another process's
        // window: resizing it once per intermediate size blocks this window's own
        // loop, which is what made a drag follow the pointer in jumps (0.60.81).
        if (msg == NativeMethods.WM_ENTERSIZEMOVE)
            VideoHost.BeginWindowGesture();
        else if (msg == NativeMethods.WM_EXITSIZEMOVE)
        {
            VideoHost.EndWindowGesture();
            // The drag's last size may still be on its way to the host, so the
            // settled layout gets one more look once WPF has arranged it.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                new Action(VideoHost.ResizeMpvChild));
        }

        if (msg == NativeMethods.WM_GETMINMAXINFO)
        {
            var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var info = new NativeMethods.MONITORINFO
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
                };

                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                {
                    var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
                    mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
                    mmi.ptMaxSize.X = info.rcWork.Width;
                    mmi.ptMaxSize.Y = info.rcWork.Height;
                    mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, info.rcMonitor.Width);
                    mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, info.rcMonitor.Height);

                    // WPF turns MinWidth/MinHeight into the minimum *track* size in
                    // its own WM_GETMINMAXINFO handling, which this hook suppresses
                    // (handled = true). Without them here the window could be dragged
                    // below the minimum while WPF still arranged its content at
                    // 1000x640, so a photo (or the video surface) was clipped by the
                    // smaller window instead of being scaled down with it.
                    var dpi = VisualTreeHelper.GetDpi(this);
                    var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                    var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                    if (!double.IsNaN(MinWidth) && MinWidth > 0)
                        mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * scaleX);
                    if (!double.IsNaN(MinHeight) && MinHeight > 0)
                        mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * scaleY);

                    Marshal.StructureToPtr(mmi, lParam, false);
                    handled = true;
                }
            }
        }

        if (msg == NativeMethods.WM_WINDOWPOSCHANGED && _isFullscreen)
        {
            // Queued, not handled here: leaving fullscreen rebuilds the chrome
            // and asks the window manager for a new size, which must not happen
            // inside the message that is still placing the window.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(LeaveFullscreenIfWindowWasResized));
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// A window that no longer fills its monitor is not fullscreen any more.
    ///
    /// Windows can resize a borderless window from outside the app - a window
    /// manager, Win+arrow, an automation run driving SetWindowPos - and nothing
    /// here noticed, so the window stayed chromeless at the new size: no title
    /// bar, no transport, and the only way back was Escape, which itself only
    /// leaves fullscreen when no flyout is open (0.60.37).
    /// </summary>
    private void LeaveFullscreenIfWindowWasResized()
    {
        if (!_isFullscreen || _fullscreenTransitionActive || _shuttingDown)
            return;
        if (WindowState != WindowState.Normal)
            return;
        if (WindowCoversItsMonitor())
            return;

        AppLog.Write("chrome: window no longer fills the monitor - leaving fullscreen");
        TearDownFullscreenChrome();
        UpdateWindowChromeState();
    }

    /// <summary>
    /// True when the window occupies its whole monitor, in pixels.
    ///
    /// Fullscreen is placed through WPF's geometry from the monitor rect, so the
    /// two match exactly; the slack only absorbs a rounding pixel.
    /// </summary>
    private bool WindowCoversItsMonitor()
    {
        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return true;
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
            return true;

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return true;

        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return true;

        const int slack = 8;
        return Math.Abs(rect.Left - info.rcMonitor.Left) <= slack &&
               Math.Abs(rect.Top - info.rcMonitor.Top) <= slack &&
               Math.Abs(rect.Right - info.rcMonitor.Right) <= slack &&
               Math.Abs(rect.Bottom - info.rcMonitor.Bottom) <= slack;
    }

    /// <summary>Set the moment a close begins, before the tour is torn down: the
    /// tour's own close must not write a pause into an mpv that is on its way out,
    /// which is what "unpause not confirmed, pause=unreadable" plus a "resumed
    /// after the tour" line after mpv exited meant (0.60.74).</summary>
    private bool _closingWindow;

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        _closingWindow = true;
        RememberPosition(persist: true);
        // Ends the tour's voice before the window goes: it is a separate thread
        // with its own engine, not something the shutdown path knows about.
        _tour?.Skip();
        // Cancel any in-flight export so ffmpeg is killed instead of orphaned.
        try { _trimExportCts?.Cancel(); } catch { /* best effort */ }
        try { _shareSyncCts?.Cancel(); } catch { /* best effort */ }
        // The speech engine is a separate process too: cancelling the pass is
        // what reaches the stop that kills it. The translator is shut down in the
        // shutdown block below.
        try { _asrCts?.Cancel(); } catch { /* best effort */ }
        StopShareHost();
        try { _shareClient?.Dispose(); } catch { /* best effort */ }
        _shareClient = null;

        if (_allowClose)
            return;

        // Fade the contents out while the shutdown work below runs. The video
        // is a child HWND and cannot be faded with the chrome, so it is hidden
        // first: the close reads as a fade to the app background, and the window
        // is held until the ramp finishes instead of vanishing mid-animation.
        var fade = Task.CompletedTask;
        if (!_shuttingDown)
        {
            // Empty the stage first: the video HWND cannot fade with the chrome,
            // and the idle screen popping back in as it hides would read as a
            // glitch, so the close fades the chrome out over the bare window.
            ShowVideoSurface(false);
            IdleOverlay.Visibility = Visibility.Collapsed;
            fade = UiFx.FadeOutWindow(this);
        }

        e.Cancel = true;
        if (_shuttingDown)
            return;

        _shuttingDown = true;
        SetCursorHidden(hide: false);
        AppLog.Write("window closing");
        StartupTrace.Mark("window closing");
        Interlocked.Increment(ref _openVersion);
        var locked = false;
        try
        {
            // A click on Close must not be ignored while an open is still
            // running. One open can sit in a probe, a shader compile or a file
            // load for several seconds, and the old eight-second wait made the
            // window look hung for exactly that long. A short wait covers the
            // common case; after it, mpv is killed - the one thing an open can
            // be blocked on - so the open unwinds at once and releases the lock.
            UiWatchdog.Phase("close: waiting for an open to finish");
            locked = await _lifecycleLock.WaitAsync(TimeSpan.FromSeconds(1.5));
            if (!locked)
            {
                AppLog.Write("window closing: an open is still running, taking mpv down");
                _mpv.ShutdownProcessTree();
                locked = await _lifecycleLock.WaitAsync(TimeSpan.FromSeconds(2));
            }

            UiWatchdog.Phase("close: stopping mpv");
            if (_isFullscreen)
                ExitFullscreen();
            SaveSettings();

            // The translator is a Python process that has to be shut down rather
            // than forgotten: stdin close, a short wait, then a kill. Off the UI
            // thread, because the close fade is animating on it.
            var translator = _translator;
            _translator = null;
            if (translator is not null)
                await translator.DisposeAsync();

            await StopMpvAsync();
            await _mpv.DisposeAsync();
            _displayModes.RestoreAll();
        }
        catch
        {
            // Shutdown is best effort.
        }
        finally
        {
            if (locked)
                _lifecycleLock.Release();
            _performanceTimer.Stop();
            _performanceMonitor.Dispose();
            _hwndSource?.RemoveHook(WindowProcHook);
            // Let the close fade be seen: the shutdown work above usually takes
            // most of it, and this waits out the remainder (bounded, so a stuck
            // animation can never hold the exit).
            await Task.WhenAny(fade, Task.Delay(300));

            // mpv hides the pointer as its window is destroyed, which lands after
            // the restore at the top of the close. Put it back once nothing is left
            // that could take it away, so the process cannot end with it hidden.
            RestoreCursorIfHidden();

            _allowClose = true;

            // Closing again from inside the canceled Closing handler can make
            // WPF defer the actual teardown. Let the event return first.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (_isFullscreen)
        {
            if (WindowState == WindowState.Minimized)
            {
                _fullscreenChromeTimer.Stop();
                ResetFullscreenBars();
            }
            else
            {
                // Restoring from the taskbar must return to the same
                // borderless monitor-filling geometry.
                ApplyFullscreenBounds();
                UpdateFullscreenChromeLayout();
                _fullscreenChromeTimer.Start();
            }
            return;
        }

        UpdateWindowChromeState();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFlyoutSizes();
        // A monitor with a different DPI changes how many pixels the resize
        // border spans, so the strip left for it is re-measured here too.
        UpdateVideoEdgeInset();
        // The glass snapshot is the window's own rectangle, so a resize needs a
        // new one; the throttle inside keeps a drag from capturing per pixel.
        RefreshGlassBackdrop();
    }

    private void UpdateFlyoutSizes()
    {
        if (SidebarPopup.IsOpen)
            SetSidebarHeight();

        // The held frame is a popup sized to the video area, so it follows the
        // window instead of the WPF grid it used to sit in.
        if (RestartPosterPopup.IsOpen)
            SizeRestartPoster();

        if (_tour is not null)
            SizeTourLayer(_tour);

        PositionVideoLoadingWindow();

        if (_isFullscreen)
        {
            UpdateFullscreenChromeLayout();
            FullscreenBottomBarChrome.Width = Math.Max(0, VideoAreaGrid.ActualWidth);
        }
    }

    /// <param name="duration">
    /// How long the toast stays up. <see cref="TimeSpan.MaxValue"/> keeps it open
    /// until something else closes it, which is what the shader-compile notice
    /// needs because the compile has no known length.
    /// </param>
    private void ShowStatus(string message, bool isError = false, TimeSpan? duration = null)
    {
        if (_shuttingDown)
            return;

        StatusToastText.Text = message;
        StatusToastText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "TextBrush");
        StatusToastPopup.PlacementTarget = RootBorder;
        StatusToastPopup.Placement = PlacementMode.Relative;
        StatusToastPopup.HorizontalOffset = Math.Max(16, (RootBorder.ActualWidth - 520) / 2);
        StatusToastPopup.VerticalOffset = Math.Max(16, RootBorder.ActualHeight - 156);
        StatusToastPopup.IsOpen = true;
        _statusToastTimer.Stop();

        var hold = duration ?? TimeSpan.FromSeconds(4);
        if (hold != TimeSpan.MaxValue)
        {
            _statusToastTimer.Interval = hold;
            _statusToastTimer.Start();
        }
    }

    private void StatusToastTimer_Tick(object? sender, EventArgs e)
    {
        _statusToastTimer.Stop();
        StatusToastPopup.IsOpen = false;
    }

    /// <summary>Where a drag from the volume pill started, and the level it started
    /// at, so the pill moves the level from where it already was instead of jumping
    /// it to the pointer. The pill sits exactly where the thumb would be, so a press
    /// inside it has to grip the level rather than reach the track under it.</summary>
    private double _volumeGripValue;
    private double _volumeGripX;

    private void VolumeValuePill_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (VolumeValuePill is null || VolumeSlider is null)
            return;

        // Nothing changes on the press itself: a click on the readout is not a
        // request to move the volume, only a grab that may become a drag.
        _volumeGripValue = VolumeSlider.Value;
        _volumeGripX = e.GetPosition(VolumeSlider).X;
        VolumeValuePill.CaptureMouse();
        e.Handled = true;
    }

    private void VolumeValuePill_MouseMove(object sender, MouseEventArgs e)
    {
        if (VolumeValuePill is null || VolumeSlider is null || !VolumeValuePill.IsMouseCaptured)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            VolumeValuePill.ReleaseMouseCapture();
            return;
        }

        // Measured against the bar, not the pill: the pill moves with the value, so
        // the pointer's own travel is the only stable reference.
        var width = VolumeSlider.ActualWidth;
        if (width <= 1)
            return;

        var span = Math.Max(1.0, VolumeSlider.Maximum - VolumeSlider.Minimum);
        var travel = e.GetPosition(VolumeSlider).X - _volumeGripX;
        VolumeSlider.Value = Math.Clamp(_volumeGripValue + travel / width * span,
            VolumeSlider.Minimum, VolumeSlider.Maximum);
        e.Handled = true;
    }

    private void VolumeValuePill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (VolumeValuePill is null)
            return;

        VolumeValuePill.ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>The permanent volume readout: a pill over the slider's thumb
    /// position, replacing the plain dot, that shows the level at all times and
    /// follows it while the bar is dragged. The bar's fill is set here too.
    /// The pill's width is fixed in XAML: measuring the pill returned its desired
    /// size *including the margin just set on it*, so every update fed its own
    /// offset back into the measurement and the pill drifted away from the level
    /// (worst near 150%, where it floated mid-bar and the bar looked broken).</summary>
    private void UpdateVolumeReadout()
    {
        if (VolumeValueText is null || VolumeValuePill is null || VolumeSlider is null
            || VolumeFill is null)
            return;

        var level = (int)Math.Round(VolumeSlider.Value);
        var text = level.ToString(CultureInfo.InvariantCulture) + "%";
        if (!string.Equals(VolumeValueText.Text, text, StringComparison.Ordinal))
            VolumeValueText.Text = text;

        var width = VolumeSlider.ActualWidth;
        if (width <= 1)
            return;

        var span = Math.Max(1.0, VolumeSlider.Maximum - VolumeSlider.Minimum);
        var fraction = Math.Clamp((VolumeSlider.Value - VolumeSlider.Minimum) / span, 0, 1);
        VolumeFill.Width = Math.Max(0, fraction * width);

        // The pill is wider than the thumb it stands in for, so it is clamped
        // inside the bar rather than centred off either end.
        const double pillWidth = 38;
        var left = Math.Clamp(fraction * width - pillWidth / 2.0, 0, Math.Max(0, width - pillWidth));
        VolumeValuePill.Margin = new Thickness(left, 0, 0, 0);
    }

    /// <summary>The playhead marker: a thin caret on the timeline where the
    /// playhead sits, so the bar reads its position instead of showing a dot
    /// while the bar either side of it stays free to press. Trim Mode drops the
    /// caret as soon as a mark exists: the marked range is what the bar is being
    /// read for then, and a marker on top of it only covers the waveform. The
    /// slider's own thumb is invisible (TimelineSliderStyle); only the margin is
    /// computed.</summary>
    private void UpdatePlayhead()
    {
        if (PlayheadHost is null || SeekSlider is null)
            return;

        var hasMedia = _currentFile is not null && _duration > 0.05;
        // Trim Mode lets the marked zone and its two handles speak for the
        // position: the playhead pill steps aside while a mark owns the bar and
        // comes back the moment the marks are cleared on exit. Seeks inside the
        // zone move with the handles, which is the pill's job now.
        PlayheadHost.Visibility = hasMedia && !_trimMode ? Visibility.Visible : Visibility.Collapsed;
        if (!hasMedia)
            return;

        var width = SeekSlider.ActualWidth;
        if (width <= 1)
            return;

        // The host has a fixed width, but until it has been arranged once its
        // ActualWidth is zero; a nominal width keeps it at the left on that pass.
        var caretWidth = PlayheadHost.ActualWidth > 0.5 ? PlayheadHost.ActualWidth : 9;
        const double sliderInset = 8; // SeekSlider.Margin, which the caret shares
        // Drawn through the same time -> x mapping that TimelineValueAt inverts
        // for a click, and that the hover badge and trim marks use. The timeline
        // thumb has zero width, so this span is the full track and the accent
        // fill ends exactly under the caret's centre instead of half a thumb
        // short of it. The host is not clamped, so the caret also stays centred
        // on 0 s and the duration rather than stopping half a caret inside.
        var caret = TimelineXFor(SeekSlider.Value);
        var left = caret - caretWidth / 2.0;
        PlayheadHost.Margin = new Thickness(left + sliderInset, 0, 0, 0);
    }

    /// <summary>
    /// The caret is the timeline's grab handle: a press on it starts a drag and
    /// nothing else. It deliberately does not jump to the pointer - dragging
    /// shifts the time by the pointer's own travel instead (grab semantics), and
    /// the seek is committed once, on release, exactly like a thumb drag. A press
    /// that never moves changes nothing at all.
    /// </summary>
    private bool _playheadDragging;
    private double _playheadDragStartX;
    private double _playheadDragStartValue;
    private bool _playheadDragMoved;

    /// <summary>
    /// True when the drag came from a press on the bar rather than on the caret:
    /// its value is the point under the pointer, not the caret's travel from the
    /// grab. The bar holds the capture for it, because the caret is hidden in
    /// Trim Mode and a hidden element cannot take the mouse.
    /// </summary>
    private bool _playheadDragAbsolute;

    private void BeginPlayheadDrag(double x)
    {
        if (!SeekSlider.IsEnabled || SeekSlider.Maximum <= SeekSlider.Minimum)
            return;

        _playheadDragging = true;
        _playheadDragMoved = false;
        _playheadDragStartX = x;
        _playheadDragStartValue = SeekSlider.Value;
        // Freezes the clock's own writes to the slider for the duration, so the
        // drag owns the value until it is committed.
        _userSeeking = true;
        PlayheadHost.CaptureMouse();
    }

    /// <summary>
    /// Starts an absolute scrub from the point that was pressed: the pill jumps
    /// there and follows the pointer afterwards, and the seek waits for the
    /// release so a sweep costs one seek instead of one per pixel.
    /// </summary>
    private void BeginTimelineDrag(double x)
    {
        if (!SeekSlider.IsEnabled || SeekSlider.Maximum <= SeekSlider.Minimum)
            return;

        _playheadDragging = true;
        _playheadDragAbsolute = true;
        _playheadDragMoved = false;
        _playheadDragStartX = x;
        _playheadDragStartValue = ClampToTrimRange(TimelineValueAt(x));
        _userSeeking = true;
        // The frame badge would sit over the bar the pointer is scrubbing.
        HideTimelineHover();
        SeekSlider.Value = _playheadDragStartValue;
        CurrentTimeText.Text = FormatTime(_playheadDragStartValue);
        TimelineBar.CaptureMouse();
    }

    /// <summary>A move during an absolute scrub: the value under the pointer,
    /// clamped to the marked zone when Trim Mode owns the timeline.</summary>
    private void PreviewTimelineDrag(double x)
    {
        if (!TryGetTimelineSpan(out _, out _))
            return;

        var value = ClampToTrimRange(Math.Clamp(
            TimelineValueAt(x), SeekSlider.Minimum, SeekSlider.Maximum));
        SeekSlider.Value = value;
        CurrentTimeText.Text = FormatTime(value);
    }

    private void Playhead_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_playheadDragging)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndPlayheadDrag();
            return;
        }

        var x = e.GetPosition(SeekSlider).X;
        if (!_playheadDragMoved && Math.Abs(x - _playheadDragStartX) < 1)
            return;

        _playheadDragMoved = true;
        PreviewPlayheadDrag(x);
    }

    /// <summary>Moves the slider and its clocks by the pointer's travel since
    /// the press, without seeking yet. SeekToTimelineOffset is the version that
    /// jumps straight to an offset.</summary>
    private void PreviewPlayheadDrag(double x)
    {
        if (!TryGetTimelineSpan(out var left, out var right))
            return;

        var span = SeekSlider.Maximum - SeekSlider.Minimum;
        if (span <= 0)
            return;

        var value = ClampToTrimRange(Math.Clamp(
            _playheadDragStartValue + (x - _playheadDragStartX) * span / (right - left),
            SeekSlider.Minimum,
            SeekSlider.Maximum));
        SeekSlider.Value = value;
        CurrentTimeText.Text = FormatTime(value);
    }

    private void Playhead_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => EndPlayheadDrag();

    private void Playhead_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Capture can be lost without a mouse-up (a window switch, another
        // capture); the drag still has to end with one seek, not none.
        if (_playheadDragging)
            EndPlayheadDrag();
    }

    private void EndPlayheadDrag()
    {
        if (!_playheadDragging)
            return;

        _playheadDragging = false;
        if (PlayheadHost.IsMouseCaptured)
            PlayheadHost.ReleaseMouseCapture();
        if (TimelineBar.IsMouseCaptured)
            TimelineBar.ReleaseMouseCapture();

        // An absolute scrub was already placed on the press, so its release is
        // always a seek; the caret's grab-drag only seeks when it travelled.
        if (_playheadDragMoved || _playheadDragAbsolute)
        {
            _playheadDragAbsolute = false;
            CommitSeek();
        }
        else
        {
            // A press without travel must not rebuild the filter chain for a
            // seek to the position playback is already at.
            _playheadDragAbsolute = false;
            _userSeeking = false;
        }
    }

    /// <summary>A transient readout over the video, where the level is being
    /// changed and the bar itself is easy to miss. Semi-transparent and themed
    /// like the rest of the chrome, and it fades out on its own.</summary>
    private void ShowVolumeNotice()
    {
        if (VolumeNoticeText is null || VolumeNotice is null || VolumeNoticePopup is null
            || VolumeSlider is null)
            return;

        var level = (int)Math.Round(VolumeSlider.Value);
        VolumeNoticeText.Text = "Volume " + level.ToString(CultureInfo.InvariantCulture) + "%";

        _volumeNoticeTimer.Stop();
        VolumeNotice.BeginAnimation(OpacityProperty, null);
        VolumeNotice.Opacity = 1;
        PlaceVolumeNotice();
        if (!VolumeNoticePopup.IsOpen)
            VolumeNoticePopup.IsOpen = true;
        // Once open the pill has been measured, so the centring is exact.
        PlaceVolumeNotice();

        _volumeNoticeTimer.Start();
    }

    /// <summary>Bottom centre of the video, clear of the controls bar.</summary>
    private void PlaceVolumeNotice()
    {
        if (VolumeNotice is null || VolumeNoticePopup is null || VideoFrame is null)
            return;

        var areaWidth = VideoFrame.ActualWidth;
        var areaHeight = VideoFrame.ActualHeight;
        if (areaWidth <= 1 || areaHeight <= 1)
            return;

        VolumeNotice.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var notice = VolumeNotice.DesiredSize;
        VolumeNoticePopup.HorizontalOffset = Math.Max(16, (areaWidth - notice.Width) / 2.0);
        VolumeNoticePopup.VerticalOffset = Math.Max(16, areaHeight - notice.Height - 48);
    }

    /// <summary>The sidebar is an in-app flyout, but a WPF popup is its own
    /// window and floats above other applications; switching away closes it
    /// instead of leaving it on top of whatever was switched to.</summary>
    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        // The pointer in that spot belongs to whatever was switched to now.
        SetCursorHidden(hide: false);
        if (SidebarPopup.IsOpen)
            SidebarPopup.IsOpen = false;

        LogWindowFocusAsync(active: false);

        // Deferred by one turn: a card of ours taking the focus raises this first
        // and only becomes active afterwards, so asking now would read "the user
        // left" when they had merely opened Preferences over the film.
        Dispatcher.BeginInvoke(() => UpdateFocusPause(unfocused: true),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // ------------------------------------------------------------------
    // Window focus
    // ------------------------------------------------------------------

    /// <summary>True while the picture is stopped because the window went behind
    /// another program, so only a pause this made is resumed.</summary>
    private bool _pausedByFocus;

    /// <summary>The settings, for the Preferences card: a switch there is applied
    /// and stored the moment it moves, as everywhere else in the player.</summary>
    internal AppSettings Settings => _settings;

    internal void PersistSettings() => _settingsService.Save(_settings);

    /// <summary>
    /// Declares the player's own handlers and opens Windows' list so the user can
    /// tick them; answers how many of that set open here afterwards.
    /// </summary>
    internal int MakeDefaultFileTypes(bool photos)
    {
        var count = FileTypesService.MakeDefault(photos);
        AppLog.Write($"file types: {count} of {FileTypesService.Extensions(photos).Count} " +
                     $"{(photos ? "photo" : "video")} types open in the player");
        return count;
    }

    /// <summary>
    /// Stops the picture when the player stops being the window in front and
    /// carries on when it is again (2026-12-01). Only a pause this setting made is
    /// resumed - a pause the user asked for stays - and a card of ours on top of
    /// the film is not somebody leaving it.
    /// </summary>
    private void UpdateFocusPause(bool unfocused)
    {
        if (!_settings.PauseWhenUnfocused || !_mpvReady || _media is null || _photoMode)
            return;

        if (unfocused)
        {
            if (Application.Current?.Windows.OfType<Window>()
                    .Any(window => window.IsVisible && window.IsActive) == true)
            {
                return;
            }

            if (_isPaused || _atEnd || _pausedByFocus)
                return;

            _pausedByFocus = true;
            AppLog.Write("focus pause: paused, the player is behind another window");
            _ = SetPauseFromFocusAsync(true);
            return;
        }

        if (!_pausedByFocus)
            return;

        _pausedByFocus = false;
        AppLog.Write("focus pause: resumed, the player is in front again");
        _ = SetPauseFromFocusAsync(false);
    }

    private async Task SetPauseFromFocusAsync(bool paused)
    {
        try
        {
            await _mpv.SetPropertyAsync("pause", paused);
        }
        catch (Exception ex)
        {
            AppLog.Write($"focus pause: mpv refused the write ({ex.Message})");
        }

        _isPaused = paused;
        UpdatePlaybackUi();
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        LogWindowFocusAsync(active: true);
        UpdateFocusPause(unfocused: false);
        // Which cards stood open at the moment of the activation, not which ones
        // are open when the turn runs: the click that activated the player can be
        // the click that opened a card, and that card belongs to the click.
        var open = new List<Window>();
        foreach (var window in new Window?[] { _appearanceWindow, _reportDialog, _calibration, _shareWindow, _trimExportDialog, _preferencesWindow,             _openUrlWindow, _unlockWindow })
        {
            if (window is { IsVisible: true })
                open.Add(window);
        }

        // Taken before that close is scheduled, while the cards are still on screen:
        // the click about to arrive may be the report button, and by the time its
        // handler runs the close has already emptied the evidence out of the picture
        // (activation and the click are separate messages, and a Background
        // operation runs between them).
        if (open.Count > 0 && _reportDialog is not { IsVisible: true })
            TakeStandingCapture(open.Count);

        Dispatcher.BeginInvoke(new Action(() => CloseToolWindows(open)), DispatcherPriority.Background);
    }

    /// <summary>One grab of the player with its cards standing, for a report that
    /// opens before the next activation. Best effort: a window that cannot be
    /// grabbed leaves nothing behind and the report takes its own picture.</summary>
    private void TakeStandingCapture(int cards)
    {
        _standingCapture = ScreenGrab.CaptureJpeg(new WindowInteropHelper(this).Handle);
        _standingCaptureAt = DateTime.UtcNow;
        _standingCaptureCards = cards;
    }

    /// <summary>
    /// The picture a report opens with. A capture taken when the player was
    /// activated within the last few seconds is preferred, because the cards it
    /// shows are gone by now; otherwise the window is grabbed on the spot.
    /// </summary>
    private byte[]? StandingCapture(out int cards, out bool fromActivation)
    {
        var picture = _standingCapture;
        _standingCapture = null;

        if (picture is not null && DateTime.UtcNow - _standingCaptureAt < TimeSpan.FromSeconds(StandingCaptureSeconds))
        {
            cards = _standingCaptureCards;
            fromActivation = true;
            return picture;
        }

        cards = new Window?[]
        {
            _appearanceWindow, _calibration, _shareWindow, _trimExportDialog,
            _preferencesWindow, _openUrlWindow, _unlockWindow,
        }.Count(window => window is { IsVisible: true });
        fromActivation = false;
        return ScreenGrab.CaptureJpeg(new WindowInteropHelper(this).Handle);
    }

    /// <summary>
    /// Dismisses the player's own tool windows - the appearance card, the
    /// calibration card and the watch party - when the player itself is clicked.
    /// A card standing over a film is what a click on the picture is meant to
    /// clear, and doing it in one place is what makes all three behave the same
    /// way (0.60.81).
    ///
    /// Deferred by one dispatcher turn on purpose: opening a tool window activates
    /// that window, not the player, so a window that has just been opened never
    /// closes itself. Only an activation the player still owns when the turn runs
    /// counts as a click on the player, and only the cards that were already open
    /// when it was activated are dismissed - a card the same click opened is not
    /// one of them. (A 500 ms stamp used to guard this for automation that invokes
    /// a button without activating anything; it also swallowed a real click made
    /// right after opening a card, so it is gone.)
    /// </summary>
    private void CloseToolWindows(List<Window> open)
    {
        if (!IsActive || !IsVisible)
            return;

        foreach (var window in open)
            CloseToolWindow(window);
    }

    /// <summary>Re-walks this window after a language change, keeps the download
    /// line in step, and refreshes the card that made the choice.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        UiTranslator.Apply(this);
        // The sidebar lives in a popup, which no window walk reaches.
        if (_sidebar is not null)
            UiTranslator.Apply(_sidebar);
        UpdateLanguageNotice();
        _preferencesWindow?.RefreshLanguages();
    }

    /// <summary>The one line the empty screen shows while a language pack is being
    /// fetched; collapsed otherwise, so the idle card never shifts.</summary>
    private void UpdateLanguageNotice()
    {
        if (LanguageNoticeText is null)
            return;

        var notice = LocalizationService.Notice;
        LanguageNoticeText.Text = notice ?? string.Empty;
        LanguageNoticeText.Visibility = string.IsNullOrEmpty(notice) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Preferences: the interface language, the way to fetch a pack
    /// this build does not carry, and the keyboard shortcuts.</summary>
    private void ShowPreferencesWindow()
    {
        if (_preferencesWindow is { IsLoaded: true })
        {
            _preferencesWindow.Activate();
            return;
        }

        _preferencesWindow = new PreferencesWindow(this, _settings.Shortcuts);
        _preferencesWindow.Closed += (_, _) => _preferencesWindow = null;
        _preferencesWindow.Show();
    }

    /// <summary>
    /// Stores the shortcut table the preferences card captured and puts it on both
    /// the window and the running mpv instance. The card applies on each capture,
    /// so this is the only path a rebind takes; keys that used to belong to an
    /// action are neutralised by <see cref="InstallKeyBindingsAsync"/> so mpv's own
    /// binding cannot reappear.
    /// </summary>
    internal async Task ApplyShortcutsAsync(IReadOnlyDictionary<string, string> shortcuts)
    {
        _settings.Shortcuts = new Dictionary<string, string>(shortcuts, StringComparer.OrdinalIgnoreCase);
        _settingsService.Save(_settings);
        BuildShortcutMap();
        UpdatePlaybackUi();

        try
        {
            await InstallKeyBindingsAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("keybind install failed: " + ex);
            ShowStatus("Keybinds saved, but playback did not take them", isError: true);
            return;
        }

        ShowStatus("Keybinds updated");
    }

    private static void CloseToolWindow(Window? window)
    {
        // An export in flight keeps its window: the progress and the only Cancel
        // live there, and a click on the picture is not a reason to throw away a
        // clip that is already being written (2026-11-28).
        if (window is ExportTrimDialog { IsBusy: true })
            return;

        // A report already on its way keeps its card: the status line saying
        // whether it arrived is the last thing it shows (0.60.83).
        if (window is ReportDialog { IsSending: true })
            return;

        if (window is { IsVisible: true })
            window.Close();
    }

    /// <summary>
    /// Records every focus change beside what mpv was doing at the time.
    ///
    /// A tester reported drops whenever the window lost focus (2026-11-27) on
    /// the NVIDIA 165 Hz machine, and the app.log of that run had no focus event
    /// in it at all, so nothing in the capture could confirm or time it. Two
    /// property reads per change cost nothing and make the next log answer the
    /// question: mpv's own drop counters and the position they stood at.
    /// </summary>
    private async void LogWindowFocusAsync(bool active)
    {
        if (!_mpvReady || _media is null)
            return;

        try
        {
            var drops = await GetDoubleSafeAsync("frame-drop-count");
            var decoderDrops = await GetDoubleSafeAsync("decoder-frame-drop-count");
            var time = await GetDoubleSafeAsync("time-pos");
            AppLog.Write("window focus: " + (active ? "gained" : "lost") +
                         $" at {(time is null ? "n/a" : time.Value.ToString("0.###", CultureInfo.InvariantCulture) + "s")}" +
                         $" drops={(drops is null ? "n/a" : drops.Value.ToString("0", CultureInfo.InvariantCulture))}" +
                         $" decoder-drops={(decoderDrops is null ? "n/a" : decoderDrops.Value.ToString("0", CultureInfo.InvariantCulture))}");
        }
        catch
        {
            // A focus change during a stop or a restart has nothing to report.
        }
    }

    /// <summary>
    /// Hides the pointer after two seconds of stillness over the picture, in
    /// windowed and fullscreen alike (0.60.10). Polling the cursor is what sees
    /// every kind of pointer here: the picture is an mpv child window owned by
    /// another process, so WPF's own mouse events never reach this window for it.
    /// It runs only while a film is open (0.60.11); an empty player has nothing to
    /// hide, so the tick retires the timer rather than polling at 200 ms forever.
    /// </summary>
    private void CursorIdleTimer_Tick(object? sender, EventArgs e)
    {
        if (_shuttingDown || _media is null)
        {
            // A close path that forgot to refresh the transport still stops the
            // poll here, one tick later, and gets its pointer back.
            UpdateCursorPoll();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
            return;

        if (!_haveCursorSample ||
            cursor.X != _lastCursorPoint.X || cursor.Y != _lastCursorPoint.Y)
        {
            _haveCursorSample = true;
            _lastCursorPoint = cursor;
            _cursorStillSince = DateTime.UtcNow;
            SetCursorHidden(hide: false);
            return;
        }

        SetCursorHidden(CursorAutoHide.ShouldHide(
            DateTime.UtcNow - _cursorStillSince,
            IsPointOverPicture(cursor),
            hasMedia: _media is not null,
            windowActive: IsActive));
    }

    /// <summary>
    /// Whether the pointer is over the picture itself rather than any chrome. The
    /// video's rectangle alone is not enough in fullscreen, where the bars are
    /// popups laid over it, so the window under the pointer decides: a popup is
    /// its own top-level window and does not trace back to this window's root.
    /// </summary>
    private bool IsPointOverPicture(NativeMethods.POINT point)
    {
        if (!VideoHost.IsVisible || VideoHost.ActualWidth <= 0 || VideoHost.ActualHeight <= 0)
            return false;

        var topLeft = VideoHost.PointToScreen(new Point(0, 0));
        var bottomRight = VideoHost.PointToScreen(new Point(VideoHost.ActualWidth, VideoHost.ActualHeight));
        if (point.X < topLeft.X || point.X >= bottomRight.X ||
            point.Y < topLeft.Y || point.Y >= bottomRight.Y)
            return false;

        var under = NativeMethods.WindowFromPoint(point);
        if (under == IntPtr.Zero)
            return false;

        var root = NativeMethods.GetAncestor(under, NativeMethods.GA_ROOT);
        var ours = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        return root == ours;
    }

    /// <summary>
    /// Shows or hides the pointer. Three layers, because the pointer can be over
    /// WPF chrome, over the HwndHost, or over mpv's child window inside it: the
    /// element cursor covers the first two and <c>ShowCursor</c> is the only call
    /// that reaches the third, which belongs to another process.
    ///
    /// <c>ShowCursor</c> is a counter, not a switch: the pointer is visible while
    /// the count is zero or above, and mpv's VO or a shutdown path can move the same
    /// count. One call each way therefore cannot promise what <c>_cursorHidden</c>
    /// says, so the count is walked to the side being applied. The walk is bounded
    /// because a caller that keeps showing the pointer must not spin the UI thread.
    /// </summary>
    private void SetCursorHidden(bool hide)
    {
        if (hide == _cursorHidden)
            return;

        _cursorHidden = hide;
        VideoHost.Cursor = hide ? Cursors.None : Cursors.Arrow;
        Mouse.OverrideCursor = hide ? Cursors.None : null;

        for (var i = 0; i < CursorAutoHide.MaxCounterCalls; i++)
        {
            if (CursorAutoHide.CounterAgrees(hide, NativeMethods.ShowCursor(!hide)))
                break;
        }
    }

    /// <summary>
    /// Runs the pointer poll only while a film is open (0.60.11). A 200 ms timer
    /// over an empty player is a wakeup every 200 ms for nothing, and stopping it
    /// here also restores the pointer, so a film that closes while the arrow is
    /// hidden cannot leave it hidden.
    /// </summary>
    private void UpdateCursorPoll()
    {
        if (!_shuttingDown && _media is not null)
        {
            if (!_cursorIdleTimer.IsEnabled)
            {
                // A fresh start counts from now: the pointer may have moved while
                // nothing was open.
                _haveCursorSample = false;
                _cursorStillSince = DateTime.UtcNow;
                _cursorIdleTimer.Start();
            }

            return;
        }

        if (_cursorIdleTimer.IsEnabled)
            _cursorIdleTimer.Stop();

        SetCursorHidden(hide: false);
    }

    /// <summary>
    /// Shows the pointer if the system reports it hidden, whatever the flag says.
    /// The close needs this: mpv's own VO can hide the pointer while its window is
    /// destroyed, after the close's first restore, and a process that ends with the
    /// count below zero leaves the arrow hidden for every window until something
    /// else claims it. Reading <c>GetCursorInfo</c> instead of calling blindly is
    /// what keeps a visible pointer from collecting extra positive counts.
    /// </summary>
    private void RestoreCursorIfHidden()
    {
        _cursorHidden = false;
        VideoHost.Cursor = Cursors.Arrow;
        Mouse.OverrideCursor = null;

        for (var i = 0; i < CursorAutoHide.MaxCounterCalls; i++)
        {
            var info = new NativeMethods.CURSORINFO
            {
                cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>(),
            };

            if (!NativeMethods.GetCursorInfo(ref info) ||
                (info.flags & NativeMethods.CURSOR_SHOWING) != 0)
                return;

            NativeMethods.ShowCursor(true);
        }
    }

    private void VolumeNoticeTimer_Tick(object? sender, EventArgs e)
    {
        _volumeNoticeTimer.Stop();
        if (VolumeNotice is null || VolumeNoticePopup is null)
            return;

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
        {
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) =>
        {
            VolumeNoticePopup.IsOpen = false;
            VolumeNotice.BeginAnimation(OpacityProperty, null);
            VolumeNotice.Opacity = 1;
        };
        VolumeNotice.BeginAnimation(OpacityProperty, fade);
    }

    private void PerformanceTimer_Tick(object? sender, EventArgs e)
    {
        UpdatePerformanceText();
        _ = UpdateFrameStatsAsync();

        // The size a switch or a resize asked for while mpv was not answering is
        // retried here, once a second: the host refuses to send a window call into
        // a hung player, and does nothing at all when the child already has the
        // size it should (0.60.80).
        VideoHost.ResizeMpvChild();
    }

    private PerformanceSample _lastPerfSample = new(-1, Array.Empty<GpuEngineUsage>());
    private DateTime _lastPerfSampleAt = DateTime.MinValue;

    private void UpdatePerformanceText()
    {
        // Exactly one sample per second. UpdateFrameStatsAsync used to call this
        // method again a few milliseconds after each timer tick, and PDH was
        // asked for a second counter value over nearly no interval at all. That
        // near-empty reading went into the five-sample window as a real sample,
        // so every GPU figure read about half its true load in Task Manager.
        // Callers that only need to repaint new numbers use ApplyPerformanceText.
        var now = DateTime.UtcNow;
        if (now - _lastPerfSampleAt < TimeSpan.FromMilliseconds(400))
        {
            ApplyPerformanceText(_lastPerfSample);
            return;
        }

        _lastPerfSampleAt = now;

        // Only the player's own GPU work is reported: this process plus the mpv
        // process it started. A machine-wide figure made another app's decoder
        // look like the player's usage.
        var mpvProcessId = _mpv.ProcessId;
        var processIds = mpvProcessId > 0
            ? new[] { Environment.ProcessId, mpvProcessId }
            : new[] { Environment.ProcessId };

        var sample = _performanceMonitor.Sample(processIds);
        _lastPerfSample = sample;
        ApplyPerformanceText(sample);
    }

    /// <summary>Paints the diagnosis from a sample already taken, without asking
    /// PDH for another one.
    ///
    /// The row of counters this used to paint is gone. CPU, the GPU engines and
    /// the codec engine are the evidence behind the verdict, so they describe
    /// themselves in the box's tooltip and in the 30-second log line instead of
    /// competing with it for the bar's height.
    /// </summary>
    private void ApplyPerformanceText(PerformanceSample sample)
    {
        UpdateDropDiagnosis(sample);

        // The same averaged readout goes to the log every 30 s: a report of "GPU
        // usage looks wrong" can then be checked against numbers, and engine
        // attribution is visible without the window being watched.
        if (DateTime.UtcNow - _lastPerfLog > TimeSpan.FromSeconds(30))
        {
            _lastPerfLog = DateTime.UtcNow;
            AppLog.Write(
                $"perf: CPU {PctOf(CpuOf(sample))} (player {PctOf(sample.CpuPercent)}) · " +
                $"memory {PctOf(sample.MemoryPercent)} · GPU {FormatGpuSummary(sample)}");
        }
    }

    /// <summary>The machine's CPU: what the diagnosis and its advice are about.
    /// The player's own share is reported beside it for comparison.</summary>
    private static double CpuOf(PerformanceSample sample)
        => sample.SystemCpuPercent >= 0 ? sample.SystemCpuPercent : sample.CpuPercent;

    private static string PctOf(double percent)
        => percent < 0
            ? "--"
            : ((int)Math.Round(percent)).ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>The engine figures, for the box's tooltip: the numbers the old
    /// counter row showed, without a row to show them in.</summary>
    private static string CountersText(PerformanceSample sample)
        => "CPU " + PctOf(CpuOf(sample)) +
           " (player " + PctOf(sample.CpuPercent) + ")" +
           " · GPU 3D " + PctOf(PercentOf(sample, "3D")) +
           " · Compute " + PctOf(PercentOf(sample, "Compute")) +
           " · Decode " + PctOf(PercentOf(sample, "Video Decode")) +
           " · Codec " + PctOf(CodecEnginePercent(sample)) +
           " · memory " + PctOf(sample.MemoryPercent);

    private Brush _perfDimBrush = null!;
    private Brush _perfWarningBrush = null!;
    private Brush _perfDangerBrush = null!;
    private Brush _perfSuccessBrush = null!;
    private Brush _perfBorderSoftBrush = null!;
    private Brush _perfMutedBrush = null!;

    /// <summary>
    /// Resolves the brushes the diagnosis box paints with. This replaced the
    /// per-counter builder: there is one box now, and a colour is looked up once
    /// instead of a TextBlock per number.
    /// </summary>
    private void LoadDiagnosisBrushes()
    {
        _perfDimBrush = (Brush)FindResource("TextDimBrush");
        _perfWarningBrush = (Brush)FindResource("WarningBrush");
        _perfDangerBrush = (Brush)FindResource("DangerBrush");
        _perfSuccessBrush = (Brush)FindResource("SuccessBrush");
        _perfBorderSoftBrush = (Brush)FindResource("BorderSoftBrush");
        _perfMutedBrush = (Brush)FindResource("TextMutedBrush");
    }

    private readonly Queue<(DateTime At, int Dropped, int Presented)> _dropHistory = new();
    private DropSeverity _dropSeverity = DropSeverity.Smooth;

    /// <summary>
    /// The drop rate over the last twelve seconds, or null before there is
    /// enough of a window to mean anything.
    ///
    /// mpv's counters are cumulative and a new file used to inherit the previous
    /// one's figures, so the window is cleared whenever the stats are reset. The
    /// percentage counts lost frames against everything that should have been
    /// shown (dropped + presented), which is the same denominator mpv uses for
    /// "dropped frames".
    /// </summary>
    private (double Percent, int Dropped, int Presented)? RecentDropStats()
    {
        var now = DateTime.UtcNow;
        while (_dropHistory.Count > 0 &&
               (now - _dropHistory.Peek().At).TotalSeconds > 12)
        {
            _dropHistory.Dequeue();
        }

        if (_dropHistory.Count < 2)
            return null;

        var first = _dropHistory.Peek();
        var last = _dropHistory.Last();
        if ((last.At - first.At).TotalSeconds < 3)
            return null;

        var dropped = Math.Max(0, last.Dropped - first.Dropped);
        var presented = Math.Max(0, last.Presented - first.Presented);
        if (dropped + presented < 30)
            return null;

        return (100.0 * dropped / Math.Max(1, dropped + presented), dropped, presented);
    }

    /// <summary>
    /// True when playback says it is running but no frame has been presented for
    /// a few seconds.
    ///
    /// This is the case the drop rate cannot see: a stalled pipeline loses no
    /// frames because it is not producing any, so `RecentDropStats` returns
    /// nothing and the box used to read "Playback is smooth" over a frozen
    /// picture. The rule itself is <see cref="DropWindow.IsStalled"/>.
    /// </summary>
    private bool StalledPlayback()
    {
        if (_isPaused || _atEnd || !_mpvReady || _media is null || _photoMode)
            return false;

        // An audio file presents no frames at all, so "nothing presented for a
        // few seconds" is its normal state and not a stalled picture. Opening a
        // 7.1 test file to work on the equalizer put a red "Playback is stalled"
        // over a file that was playing perfectly (2026-12-01).
        if (_media.Width <= 0 && _media.Height <= 0)
            return false;

        return DropWindow.IsStalled(_dropHistory, DateTime.UtcNow);
    }

    /// <summary>
    /// Paints the dropped-frame box: a headline, the single feature worth
    /// switching off, and a glow while frames are being lost. The reasoning
    /// itself lives in <see cref="DropDiagnosis"/> so it can be tested without
    /// mpv and without a GPU.
    /// </summary>
    private void UpdateDropDiagnosis(PerformanceSample sample)
    {
        // The tour owns the box for its own stop: this runs once a second, and with
        // no film open it would collapse the box the stop just revealed - the ring
        // stayed on an empty rectangle, and the three verdicts never got seen
        // (measured on the tour run, 2026-11-26).
        if (_tourShownDropBox)
            return;

        if (!_mpvReady || _media is null || _photoMode)
        {
            DropDiagnosisBox.Visibility = Visibility.Collapsed;
            return;
        }

        // A standing warning survives a pause, so it can be read after stopping -
        // but the end of a file is not a pause, and an old drop report in front
        // of it would hide the one thing worth saying (0.60.4).
        if (_isPaused && !_atEnd && _dropSeverity != DropSeverity.Smooth &&
            DropDiagnosisBox.Visibility == Visibility.Visible)
        {
            return;
        }

        // Nothing is moving, so "Playback is smooth" would be a lie even though
        // it is not a drop: a generator switch can leave the player paused at
        // 00:00, and the box used to keep the old verdict on screen (0.59.0).
        // A finished file is its own line - mpv pauses itself on the last frame
        // under --keep-open, and "Paused · Playback is stopped" read as if the
        // viewer had pressed the button (0.60.4).
        if (_isPaused)
        {
            var stopped = DropDiagnosis.Stopped(_atEnd);
            DropDiagnosisBox.Visibility = Visibility.Visible;
            DropHeadlineText.Text = stopped.Headline;
            DropAdviceText.Text = stopped.Advice;
            DropDiagnosisBox.ToolTip = stopped.Reason;
            _dropSeverity = stopped.Severity;
            ApplyDiagnosisLook(stopped.Severity);
            return;
        }

        // A share resync skips every frame between the two positions and mpv
        // counts none of them as dropped, so the box read "Playback is smooth"
        // over a picture that jumped once a second (0.60.19).
        // Four resyncs inside twenty seconds, one of them within the last few:
        // the line used to keep naming a resync for the rest of its twenty-second
        // window after the picture had settled (0.60.21).
        var sinceResync = (DateTime.UtcNow - _shareResyncLast).TotalSeconds;
        if (_shareClientMode &&
            _shareResyncCount >= 4 &&
            sinceResync <= 4 &&
            (DateTime.UtcNow - _shareResyncSince).TotalSeconds <= 20)
        {
            DropDiagnosisBox.Visibility = Visibility.Visible;
            DropHeadlineText.Text = "Re-syncing with the host";
            DropAdviceText.Text = "Frames are skipped to follow the host's clock";
            var resyncWindow = (DateTime.UtcNow - _shareResyncSince).TotalSeconds;
            DropDiagnosisBox.ToolTip =
                $"{_shareResyncCount} resyncs in the last {resyncWindow:0} s · " +
                "a seek this slow leaves the viewer chasing the clock";
            _dropSeverity = DropSeverity.Warning;
            ApplyDiagnosisLook(DropSeverity.Warning);
            return;
        }

        DropDiagnosisBox.Visibility = Visibility.Visible;
        var stats = RecentDropStats() ?? (Percent: 0, Dropped: 0, Presented: 0);
        var plan = _plan;

        var signals = new DropSignals(
            stats.Percent,
            stats.Dropped,
            stats.Presented,
            Math.Max(0, CpuOf(sample)),
            PercentOf(sample, "3D"),
            PercentOf(sample, "Compute"),
            PercentOf(sample, "Video Decode"),
            CodecEnginePercent(sample),
            sample.MemoryPercent,
            plan is { Mode: not FrameGenerationMode.Off } ? plan.DisplayFps : _sourceFps,
            _sourceFps,
            plan?.SourceMultiple ?? 1,
            plan is null
                ? 0
                : plan.Mode == FrameGenerationMode.SvpFlow
                    ? plan.SvpFlowScale
                    : plan.RifeScale,
            plan?.Mode ?? FrameGenerationMode.Off,
            _settings.FsrEnabled && !LowPowerPicture && OutputScaleRatio > 1.3,
            !string.IsNullOrEmpty(_media.Hwdec) &&
            !_media.Hwdec.Equals("no", StringComparison.OrdinalIgnoreCase),
            ShortCodecName(_media.Codec),
            StalledPlayback(),
            sample.CpuPercent,
            _settings.DebandingEnabled && !LowPowerPicture,
            // Subtitles cost the 3D engine as well as the CPU (mpv draws every
            // cue over the finished frame), and an automatic pass still running
            // is load of its own on the compute queue.
            _subtitlesVisible && (_asrAdded || _subtitleTracks.Any(track => track.IsSelected)),
            _asrBusy,
            // A share is the only playback that can lose frames to the network.
            _shareClientMode,
            _cacheBufferingPercent);

        var advice = DropDiagnosis.Diagnose(signals);

        DropHeadlineText.Text = advice.Headline;
        DropAdviceText.Text = advice.Advice;
        DropDiagnosisBox.ToolTip =
            advice.Reason + "\n" +
            stats.Dropped.ToString("N0", CultureInfo.InvariantCulture) + " of " +
            ((long)stats.Dropped + stats.Presented)
                .ToString("N0", CultureInfo.InvariantCulture) +
            " frames lost in the last twelve seconds, sampled once a second.\n" +
            CountersText(sample) + AudioSyncText();

        if (_dropSeverity == advice.Severity)
            return;

        _dropSeverity = advice.Severity;
        ApplyDiagnosisLook(advice.Severity);
    }

    /// <summary>
    /// The box's colours: quiet grey when nothing is wrong, amber or red with a
    /// pulsing halo when it is. Only the halo animates, and only while there is
    /// something to say, so a healthy file costs no animation ticks.
    /// </summary>
    private void ApplyDiagnosisLook(DropSeverity severity)
    {
        var accent = severity switch
        {
            DropSeverity.Critical => _perfDangerBrush,
            DropSeverity.Warning => _perfWarningBrush,
            _ => _perfSuccessBrush
        };

        DropDiagnosisBox.BorderBrush = severity == DropSeverity.Smooth
            ? _perfBorderSoftBrush
            : accent;
        // The advice is the sentence the user is meant to act on, so it carries
        // the same colour as the verdict it belongs to, not a dimmer one.
        DropHeadlineText.Foreground = severity == DropSeverity.Smooth
            ? _perfMutedBrush
            : accent;
        DropAdviceText.Foreground = severity == DropSeverity.Smooth
            ? _perfMutedBrush
            : accent;

        DropDiagnosisGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);

        if (severity == DropSeverity.Smooth)
        {
            DropDiagnosisGlow.Opacity = 0;
            return;
        }

        if (accent is SolidColorBrush solid)
            DropDiagnosisGlow.Color = solid.Color;

        DropDiagnosisGlow.BeginAnimation(
            DropShadowEffect.OpacityProperty,
            new DoubleAnimation(0.28, 0.82, TimeSpan.FromMilliseconds(1200))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            });
    }


    private DateTime _lastPerfLog = DateTime.MinValue;



    /// <summary>
    /// The media (codec) engine's utilisation - the same number Task Manager
    /// shows as "Video Codec Engine".
    ///
    /// This build of Windows reports that block as its own engine instance,
    /// `pid_…_eng_7_engtype_video codec engine`, so reading only the split
    /// engines (decode / encode / processing) left the slot at 0% while Task
    /// Manager read 25%. The split engines are the fallback for builds that do
    /// not publish the combined one, and they are never added on top of it:
    /// they are the same hardware block, and summing both would double-count.
    /// Only this player's and mpv's pids are sampled, so a separate ffmpeg
    /// export process is not counted.
    /// </summary>
    private static double CodecEnginePercent(PerformanceSample sample)
    {
        if (HasEngine(sample, "Video Codec"))
            return Math.Clamp(PercentOf(sample, "Video Codec"), 0, 100);

        var split = PercentOf(sample, "Video Decode") +
                    PercentOf(sample, "Video Encode") +
                    PercentOf(sample, "Video Processing");
        return Math.Clamp(split, 0, 100);
    }

    private static bool HasEngine(PerformanceSample sample, string name)
        => sample.Engines.Any(engine =>
            string.Equals(engine.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>mpv's codec description cut down to the codec's name. The
    /// description is free text - this machine's H.265 file reports
    /// "H.265 / HEVC (High Efficiency Video Coding)" - so the known names are
    /// matched inside it rather than taking a word from one end.</summary>
    private static string ShortCodecName(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
            return "--";

        var text = codec.ToUpperInvariant();
        if (text.Contains("HEVC") || text.Contains("H.265") || text.Contains("H265"))
            return "HEVC";
        if (text.Contains("H.264") || text.Contains("H264") || text.Contains("AVC"))
            return "H.264";
        if (text.Contains("AV1"))
            return "AV1";
        if (text.Contains("VP9"))
            return "VP9";
        if (text.Contains("VP8"))
            return "VP8";
        if (text.Contains("MPEG-2") || text.Contains("MPEG2"))
            return "MPEG-2";
        if (text.Contains("VC-1"))
            return "VC-1";

        return text.Split('\u00b7')[0].Trim();
    }

    private static double PercentOf(PerformanceSample sample, string name)
    {
        foreach (var engine in sample.Engines)
        {
            if (string.Equals(engine.Name, name, StringComparison.OrdinalIgnoreCase))
                return engine.Percent;
        }

        return 0;
    }

    /// <summary>
    /// The log's version: busiest first and with everything else folded into
    /// "Other", which is what makes an unexpected engine visible without widening
    /// the bottom bar.
    /// </summary>
    private static string FormatGpuSummary(PerformanceSample sample)
    {
        if (sample.Engines.Count == 0)
            return "--";

        var parts = new List<string>(4);
        var other = 0.0;
        foreach (var engine in sample.Engines)
        {
            if (parts.Count < 3 && engine.Percent >= 0.5)
                parts.Add(engine.Name + " " +
                          engine.Percent.ToString("0", CultureInfo.InvariantCulture) + "%");
            else
                other += engine.Percent;
        }

        if (other >= 0.5)
            parts.Add("Other " + other.ToString("0", CultureInfo.InvariantCulture) + "%");

        return parts.Count == 0 ? "--" : string.Join(" · ", parts);
    }

    /// <summary>
    /// Live A/V offset while frames are generated. mpv reports it as the
    /// difference between the audio clock and the last presented video frame, so
    /// a positive value means the picture is behind the sound. Showing it turns
    /// "the audio feels late" into a number that can be watched while seeking.
    /// </summary>
    private string AudioSyncText()
    {
        if (_plan is not { Mode: not FrameGenerationMode.Off } || _lastAvSync is not { } avsync)
            return string.Empty;

        var milliseconds = avsync * 1000;
        return $" · A/V {milliseconds:+0;-0;0} ms";
    }

    private async Task UpdateFrameStatsAsync()
    {
        if (_frameStatsUpdating)
            return;

        if (!_mpvReady)
        {
            _droppedFrameCount = 0;
            _processedFrameCount = 0;
            ApplyPerformanceText(_lastPerfSample);
            return;
        }

        _frameStatsUpdating = true;
        try
        {
            var droppedTask = GetIntSafeAsync("frame-drop-count");
            var decoderDroppedTask = GetIntSafeAsync("decoder-frame-drop-count");
            var processedTask = GetIntSafeAsync("estimated-frame-number");
            var avsyncTask = GetDoubleSafeAsync("avsync");
            await Task.WhenAll(droppedTask, decoderDroppedTask, processedTask, avsyncTask);
            _lastAvSync = avsyncTask.Result;

            if (!_mpvReady)
                return;

            // Off mode had no periodic sync record: a default-playback report
            // showing slow motion could not say whether mpv itself was running
            // at 1x, what refresh it believed the panel had, or where its own
            // A/V residual sat. Sample those alongside the generated-mode
            // reports, but only every five seconds so ordinary playback stays
            // quiet in app.log.
            if (_plan is { Mode: FrameGenerationMode.Off } &&
                !_isPaused &&
                DateTime.UtcNow - _lastOffDiagnosticAt >= TimeSpan.FromSeconds(5))
            {
                _lastOffDiagnosticAt = DateTime.UtcNow;
                var speedTask = GetDoubleSafeAsync("speed");
                var displayTask = GetDoubleSafeAsync("display-fps");
                var estimatedDisplayTask = GetDoubleSafeAsync("estimated-display-fps");
                var timeTask = GetDoubleSafeAsync("time-pos");
                var vfFpsTask = GetDoubleSafeAsync("estimated-vf-fps");
                var videoCorrectionTask = GetDoubleSafeAsync("video-speed-correction");
                var audioCorrectionTask = GetDoubleSafeAsync("audio-speed-correction");
                // Both separate "the picture arrived but was shown late"
                // (presentation) from "the picture is on time and the media
                // clock itself is slow" (the file), which a report of slow
                // playback cannot tell apart from avsync alone.
                var delayedTask = GetIntSafeAsync("vo-delayed-frame-count");
                var mistimedTask = GetIntSafeAsync("mistimed-frame-count");
                await Task.WhenAll(speedTask, displayTask, estimatedDisplayTask, timeTask,
                                   vfFpsTask, videoCorrectionTask, audioCorrectionTask,
                                   delayedTask, mistimedTask);
                if (!_mpvReady)
                    return;

                static string F(double? value, string format = "0.###") => value is null
                    ? "n/a"
                    : value.Value.ToString(format, CultureInfo.InvariantCulture);

                AppLog.Write("off diagnostics: " +
                             $"speed={F(speedTask.Result)} " +
                             $"display-fps={F(displayTask.Result, "0.##")} " +
                             $"estimated-display-fps={F(estimatedDisplayTask.Result, "0.##")} " +
                             $"avsync={F(avsyncTask.Result)}s " +
                             // Split, because the two have different causes and
                             // the summed figure could not name one: a VO drop is a
                             // frame the presenter could not show on time, a decoder
                             // drop is one the decoder threw away before the picture
                             // chain saw it (a region report of "half the frames"
                             // had to be guessed at until this line could say which).
                             $"drops={F(droppedTask.Result, "0")} " +
                             $"decoder-drops={F(decoderDroppedTask.Result, "0")} " +
                             $"time={F(timeTask.Result)}s " +
                             $"vf-fps={F(vfFpsTask.Result, "0.###")} " +
                             $"delayed={F(delayedTask.Result, "0")} " +
                             $"mistimed={F(mistimedTask.Result, "0")} " +
                             $"speed-correction={F(videoCorrectionTask.Result)}/{F(audioCorrectionTask.Result)}");
            }

            _droppedFrameCount = Math.Max(
                0, (droppedTask.Result ?? 0) + (decoderDroppedTask.Result ?? 0));

            // mpv reports progress in source frames, but with RIFE every source
            // frame becomes several presented frames. Scaling the denominator
            // keeps the drop ratio meaningful in Advanced mode.
            var sourceFrames = Math.Max(0, processedTask.Result ?? 0);
            var multiplier = _plan is { Interpolation: true } ? _plan.EffectiveMultiplier : 1.0;
            _processedFrameCount = (int)Math.Round(sourceFrames * multiplier);

            // The diagnosis reads a window of these, not just the total: one
            // lost frame early in a film is 1.6 % of a minute's frames, which
            // would keep the box shouting long after playback recovered.
            _dropHistory.Enqueue((DateTime.UtcNow, _droppedFrameCount, _processedFrameCount));
            ApplyPerformanceText(_lastPerfSample);
        }
        catch
        {
            // Performance stats are best effort and must never disturb playback.
        }
        finally
        {
            _frameStatsUpdating = false;
        }
    }

    private void ResetFrameStats()
    {
        _droppedFrameCount = 0;
        _processedFrameCount = 0;
        _dropHistory.Clear();
        DropDiagnosisBox.Visibility = Visibility.Collapsed;

        // The halo animates, and an animation on a collapsed element still
        // ticks; a new file starts calm and stops it.
        _dropSeverity = DropSeverity.Smooth;
        ApplyDiagnosisLook(DropSeverity.Smooth);
        ApplyPerformanceText(_lastPerfSample);
    }

    /// <summary>
    /// Opens a file or a stream address forwarded by a second instance (Explorer
    /// "Open with", a shell, or another launch with the address as its argument).
    /// Restores and focuses the player before loading. A stream address is not a
    /// file and is never looked for on disk (2026-12-01).
    /// </summary>
    public void OpenExternal(string path)
    {
        if (_shuttingDown || string.IsNullOrWhiteSpace(path))
            return;

        if (!MediaFormats.IsNetworkUrl(path) && !File.Exists(path))
        {
            ShowStatus("File not found: " + path, isError: true);
            return;
        }

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Show();
        Activate();

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            NativeMethods.SetForegroundWindow(hwnd);
        }

        _ = OpenMediaAsync(path);
    }

    private async Task OpenMediaAsync(string path, double startPosition = 0)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        // A tour cannot outlive the film the user asked for. The hold ends with
        // it, without an unpause: this open decides the film's pause state itself,
        // and letting the tour's release fire here wrote a pause into the mpv
        // that was already being replaced (0.60.74).
        _tourHoldsPlayback = false;
        // Dropped before the skip, not after: the overlay's Closed event arrives
        // after this method returns, and with the tour still named here the open's
        // own start paused the film for a tour that was already leaving - then
        // resumed it, writing an unpause into an mpv that was being replaced
        // (0.60.74).
        var leavingTour = _tour;
        _tour = null;
        leavingTour?.Skip();

        // A URL opens through the same path as a file, minus everything that
        // needs a file on this disk: the existence check, sidecar subtitles, a
        // remembered position, the folder walk, the waveform and the crop
        // detection. mpv's demuxers decide what plays on the other end.
        path = path.Trim();
        var remote = MediaFormats.IsNetworkUrl(path);
        if (!remote && !File.Exists(path))
        {
            ShowStatus("File not found: " + path, isError: true);
            return;
        }
        if (!remote && MediaFormats.IsSubtitle(path))
        {
            await AddSubtitleFileAsync(path);
            return;
        }

        // A new film ends Trim Mode with it. The export dialog is non-modal and
        // bound to the old clip - path, marks, duration, suggested output - so
        // leaving it up while another file loads left a window that exported
        // the previous film over the new one, and outlived the mode it belongs
        // to (Esc, a photo or a video all end that mode, so the open must too).
        if (_trimMode || _trimExportDialog is not null)
            CancelTrimMode();

        if (!remote && MediaFormats.IsImage(path))
        {
            await OpenPhotoAsync(path);
            return;
        }

        // Leaving the file being watched remembers where it was, before the
        // next one replaces it. The position is written here rather than only
        // on exit so a crash costs one file's progress, not all of them.
        RememberPosition(persist: true);

        // A position the caller asked for (a share, a trim preview, a command
        // line argument) wins over the remembered one; only an ordinary open of
        // a local file resumes.
        if (!remote && startPosition <= 0.05)
            startPosition = ResumeStartFor(path);

        // A local file replaces anything being watched over the network, and it
        // ends a share of the previous one: the host was serving that file.
        if (_shareClientMode)
            await LeaveShareAsync(quiet: true);
        StopShareHost();

        // A film opened from photo mode leaves it before anything else touches
        // the chrome, so the controls bar comes back with the player.
        if (_photoMode)
            ExitPhotoMode();

        var version = Interlocked.Increment(ref _openVersion);
        AppLog.Write($"open requested: {path}");
        UiWatchdog.Phase("open: waiting for the previous open");
        await _lifecycleLock.WaitAsync();
        try
        {
            if (version != _openVersion)
                return;

            _isBusy = true;
            _currentFile = path;
            _folderVideos = remote ? Array.Empty<string>() : FolderVideos.Scan(path);
            ResetFrameStats();
            _lastDropCount = -1;
            _dropWarningShown = false;
            _media = null;
            _plan = null;
            _pendingPlan = null;
            _sourceFps = 0;
            _isPaused = true;
            _atEnd = false;
            _subtitleSid = 0;
            _subtitleDelay = 0;
            _subtitlesVisible = _settings.SubtitlesVisible;
            _subtitleTracks.Clear();
            if (!remote)
                _settings.LastFolder = Path.GetDirectoryName(path) ?? _settings.LastFolder;
            ResetTimelineUi();
            UpdateMediaInfoUi();
            UpdateFramegenUi();
            UpdatePlaybackUi();

            ShowVideoLoading(path);
            ShowVideoSurface(true);
            UiWatchdog.Phase("open: preparing the video surface");
            await EnsureHostReadyAsync();
            if (version != _openVersion)
                return;

            AppLog.Write($"host ready: 0x{VideoHost.HostHandle.ToInt64():X}");
            StartupTrace.Mark("video host ready");
            await StopMpvAsync();
            _displayModes.RestoreAll();

            AppLog.Write("probing media");
            UiWatchdog.Phase("open: probing the file");
            var info = await ProbeAsync(path);
            if (version != _openVersion)
                return;

            AppLog.Write($"probe done: {info.Width}x{info.Height} {info.Fps:0.###}fps {info.Duration:0.###}s");
            StartupTrace.Mark("media probed");
            _media = info;
            _sourceFps = info.Fps;
            _duration = info.Duration;
            UpdateMediaInfoUi();

            var plan = CreatePlan(info.Fps);
            _pendingPlan = plan;
            if (version != _openVersion)
                return;

            AppLog.Write($"plan: source={plan.SourceFps:0.###} display={plan.DisplayFps:0.###} " +
                         $"sync={plan.SyncInterval} mode={plan.Mode} " +
                         $"note={plan.Note ?? "none"}");
            UiWatchdog.Phase("open: starting playback");
            try
            {
                await StartPlaybackAsync(path, plan, startPosition, paused: false);
            }
            catch
            {
                _displayModes.RestoreAll();
                throw;
            }

            if (version != _openVersion)
                return;

            if (!remote)
                AddRecentFile(path);
            _settingsService.Save(_settings);

            // The waveform is generated after playback is up, never before it:
            // the first frames must not compete with a sampling pass for the
            // disk. The pass waits a moment, reads short windows rather than the
            // whole file, and hands over partial profiles so the timeline fills
            // left to right while the film plays. A cached profile arrives
            // instantly; nothing here blocks the UI thread or the player.
            if (!remote)
                _ = LoadWaveformAfterPlaybackAsync(path, info.Duration, version);
            _ = LoadChaptersAsync(version);
            if (!remote)
                _ = ApplyCropIfEnabledAsync(version);
            // Automatic subtitles come after the picture is up, never before it:
            // a transcript is a background pass, and nothing here runs at all
            // while the card is Off.
            if (!remote)
                _ = MaybeStartAsrAsync(path, version);
            StartupTrace.Mark("playback started");
            UiWatchdog.Phase("playback");
        }
        catch (Exception ex)
        {
            AppLog.Write("open failed: " + ex);
            if (version == _openVersion)
            {
                ShowStatus("Could not open media: " + ex.Message, isError: true);
                ShowVideoSurface(false);
                _currentFile = null;
                _folderVideos = Array.Empty<string>();
                _media = null;
                _plan = null;
                ResetTimelineUi();
                UpdateMediaInfoUi();
                UpdateFramegenUi();
                UpdatePlaybackUi();
                _displayModes.RestoreAll();
            }
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // Photo mode
    // ------------------------------------------------------------------

    /// <summary>
    /// Opens a still, with none of the player started: no mpv process, no
    /// probe, no VapourSynth chain, no waveform pass, no refresh-rate switch and
    /// no timeline. A film that was playing is stopped first, because the same
    /// window is being reused and mpv's child window would sit over the image.
    /// </summary>
    private async Task OpenPhotoAsync(string path)
    {
        var version = Interlocked.Increment(ref _openVersion);
        AppLog.Write($"open photo: {path}");
        await _lifecycleLock.WaitAsync();
        try
        {
            if (version != _openVersion)
                return;

            _isBusy = true;
            await StopMpvAsync();
            _displayModes.RestoreAll();
            _mpvReady = false;
            _media = null;
            _plan = null;
            _sourceFps = 0;
            _duration = 0;
            _isPaused = true;
            _atEnd = false;
            _subtitleSid = 0;
            _subtitleDelay = 0;
            _subtitleTracks.Clear();
            _settings.LastFolder = Path.GetDirectoryName(path) ?? _settings.LastFolder;

            ResetTimelineUi();
            ResetFrameStats();
            EnterPhotoMode(path);
            UpdateFramegenUi();
            UpdatePlaybackUi();
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            AppLog.Write("photo open failed: " + ex);
            ShowStatus("Could not open image: " + ex.Message, isError: true);
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    private void EnterPhotoMode(string path)
    {
        _photoMode = true;

        // The folder is the list: the arrows walk every image beside this one in
        // name order, so the same press always lands on the same file.
        _photoFiles.Clear();
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
        {
            try
            {
                _photoFiles.AddRange(Directory.EnumerateFiles(folder)
                    .Where(MediaFormats.IsImage)
                    .OrderBy(file => file, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                AppLog.Write("photo folder scan failed: " + ex.Message);
            }
        }

        // Full paths: the file handed in can come from Explorer, a drop or a
        // forward-slash command line, and a plain string compare would then file
        // the very photo being shown as a second, extra entry.
        var fullPath = Path.GetFullPath(path);
        var index = _photoFiles.FindIndex(file =>
            string.Equals(Path.GetFullPath(file), fullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            _photoFiles.Insert(0, fullPath);
            index = 0;
        }

        AppLog.Write($"photo folder: {_photoFiles.Count} image(s), showing #{index + 1}");

        SidebarPopup.IsOpen = false;
        SubtitlePopup.IsOpen = false;
        VideoMenuPopup.IsOpen = false;
        if (_isFullscreen)
            ExitFullscreen();

        // Nothing of the player's chrome belongs to a still, the library button
        // included: there is no library, no media info and no playlist to show.
        SidebarToggleButton.Visibility = Visibility.Collapsed;
        FullscreenSidebarToggleButton.Visibility = Visibility.Collapsed;
        PhotoView.Visibility = Visibility.Visible;
        ApplyControlsBarVisibility();
        VideoHost.Visibility = Visibility.Collapsed;
        IdleOverlay.Visibility = Visibility.Collapsed;

        _photoNavVisible = true;
        LoadPhotoAt(index);
        ShowPhotoNav();
    }

    private void LoadPhotoAt(int index)
    {
        if (index < 0 || index >= _photoFiles.Count)
            return;

        _photoIndex = index;
        var path = _photoFiles[index];
        var decode = System.Diagnostics.Stopwatch.StartNew();
        StopPhotoAnimation();

        // A .gif is only a still when it has one frame; an animated one is
        // decoded once into composited frames and played here, with no mpv and
        // no timeline, exactly like the photos around it.
        var animation = AnimatedGif.TryLoad(path);
        if (animation is not null)
        {
            _photoAnimation = animation;
            _photoAnimationFrame = 0;
            PhotoView.Source = animation.Frames[0];
            _currentFile = path;
            _photoAnimationTimer.Interval = animation.Delays[0];
            _photoAnimationTimer.Start();
            StartupTrace.Mark($"gif decoded: {Path.GetFileName(path)} {animation.Width}x{animation.Height} {animation.Frames.Count} frames in {decode.ElapsedMilliseconds} ms");
        }
        else
        {
            var image = TakePreloadedPhoto(path) ?? PhotoImage.Load(path);
            if (image is null)
            {
                ShowStatus("Could not open image: " + Path.GetFileName(path), isError: true);
            }
            else
            {
                PhotoView.Source = image;
                _currentFile = path;
                StartupTrace.Mark($"photo decoded: {Path.GetFileName(path)} {image.PixelWidth}x{image.PixelHeight} in {decode.ElapsedMilliseconds} ms");
            }
        }

        UpdateMediaInfoUi();
        UpdatePhotoNavButtons();
    }

    /// <summary>The bitmap the command line photo was decoded into at startup,
    /// reused only for the file it was decoded from (it is frozen, so it can be
    /// handed to the view again on the way back to that picture).</summary>
    private BitmapImage? TakePreloadedPhoto(string path)
    {
        if (_photoPreloadTask is null || _photoPreloadPath is null)
            return null;
        if (!string.Equals(Path.GetFullPath(path), _photoPreloadPath, StringComparison.OrdinalIgnoreCase))
            return null;

        // XAML load and the decode run side by side; if the picture is the
        // slower of the two, waiting the remainder is still shorter than
        // decoding it a second time.
        return _photoPreloadTask.GetAwaiter().GetResult();
    }

    /// <summary>Nothing to step to past either end of the folder, so the arrow
    /// at that end is hidden rather than wrapping around.</summary>
    private void UpdatePhotoNavButtons()
    {
        var count = _photoFiles.Count;
        PhotoPrevButton.IsEnabled = _photoIndex > 0;
        PhotoNextButton.IsEnabled = _photoIndex >= 0 && _photoIndex < count - 1;
        PhotoPrevButton.ToolTip = _photoIndex > 0
            ? $"Previous photo (Left) · {_photoIndex} of {count}"
            : "First photo";
        PhotoNextButton.ToolTip = _photoIndex < count - 1
            ? $"Next photo (Right) · {_photoIndex + 2} of {count}"
            : "Last photo";

        ApplyPhotoNavVisibility();
    }

    /// <summary>A missing neighbour hides its arrow, and so does an idle mouse:
    /// the arrows are chrome over the picture, not part of it.</summary>
    private void ApplyPhotoNavVisibility()
    {
        var show = _photoMode && _photoNavVisible;
        PhotoPrevButton.Visibility = show && _photoIndex > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        PhotoNextButton.Visibility = show && _photoIndex >= 0 && _photoIndex < _photoFiles.Count - 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Brings the arrows back and restarts the one-second idle clock.
    /// Called on every mouse movement over the window and on keyboard
    /// navigation, so the chrome answers whichever input was used.</summary>
    private void ShowPhotoNav()
    {
        if (!_photoMode)
            return;

        _photoNavVisible = true;
        ApplyPhotoNavVisibility();

        _photoNavTimer.Stop();
        _photoNavTimer.Start();
    }

    private void PhotoNavTimer_Tick(object? sender, EventArgs e)
    {
        _photoNavTimer.Stop();
        HidePhotoNav();
    }

    /// <summary>Next GIF frame; the delays are the file's own, so the interval
    /// changes every tick. Looping is deliberate - a GIF is watched, not read.</summary>
    private void PhotoAnimationTimer_Tick(object? sender, EventArgs e)
    {
        if (_photoAnimation is not { } animation || animation.Frames.Count < 2)
        {
            StopPhotoAnimation();
            return;
        }

        _photoAnimationFrame = (_photoAnimationFrame + 1) % animation.Frames.Count;
        PhotoView.Source = animation.Frames[_photoAnimationFrame];
        _photoAnimationTimer.Interval = animation.Delays[_photoAnimationFrame];
    }

    private void StopPhotoAnimation()
    {
        _photoAnimationTimer.Stop();
        _photoAnimation = null;
        _photoAnimationFrame = 0;
    }

    private void HidePhotoNav()
    {
        _photoNavVisible = false;
        ApplyPhotoNavVisibility();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (_photoMode)
            ShowPhotoNav();

        // A move the window itself receives (the chrome, a popup, the idle drop
        // box) starts the reveal in the same message instead of waiting for the
        // poll. Only while a bar is away: with both shown the move can only lead
        // to a hide, and the timer owns that with the pointer's grace (0.60.51).
        if (_isFullscreen && (!_fullscreenTopBar.Shown || !_fullscreenBottomBar.Shown))
            UpdateFullscreenChrome();
    }

    private void ShowAdjacentPhoto(int delta)
    {
        if (!_photoMode)
            return;

        LoadPhotoAt(_photoIndex + delta);
        ShowPhotoNav();
    }

    private void PhotoPrevButton_Click(object sender, RoutedEventArgs e)
        => ShowAdjacentPhoto(-1);

    private void PhotoNextButton_Click(object sender, RoutedEventArgs e)
        => ShowAdjacentPhoto(1);

    /// <summary>Back to the empty player, chrome and all. Escape does this, and
    /// so does opening a video next.</summary>
    private void ExitPhotoMode()
    {
        if (!_photoMode)
            return;

        _photoMode = false;
        _photoNavVisible = false;
        _photoNavTimer.Stop();
        StopPhotoAnimation();
        PhotoView.Source = null;
        PhotoView.Visibility = Visibility.Collapsed;
        PhotoPrevButton.Visibility = Visibility.Collapsed;
        PhotoNextButton.Visibility = Visibility.Collapsed;
        SidebarToggleButton.Visibility = Visibility.Visible;
        FullscreenSidebarToggleButton.Visibility = Visibility.Visible;
        ApplyControlsBarVisibility();
        _photoFiles.Clear();
        _photoIndex = -1;
        _currentFile = null;
        _folderVideos = Array.Empty<string>();
        ShowVideoSurface(false);
        IdleOverlay.Visibility = Visibility.Visible;
        UpdateMediaInfoUi();
        UpdatePlaybackUi();
    }

    /// <summary>
    /// The state a restart carries over, read once from the instance that is
    /// about to be replaced. Every restart path - a settings switch, a filter
    /// that failed, an engine that had to fall back to Vulkan - goes through it,
    /// because they all meet the same trap.
    ///
    /// <c>--keep-open=yes</c> makes mpv pause itself on the last frame, so a
    /// restart after a file ran out reads <c>pause=true</c> from a player the
    /// viewer never stopped; reopening that paused put a fresh instance at 00:00
    /// (the near-end position is clamped back to the start) with no picture until
    /// Play was pressed (0.59.2). A second copy of the read in the filter-failure
    /// restart kept the trap alive there, which is why the capture is one method
    /// instead of three lines in two places (0.60.4).
    /// </summary>
    private async Task<(double Position, bool Paused)> CaptureRestartStateAsync()
    {
        var position = _lastTimePos;
        // A live switch pauses the clock itself while the new filter warms up,
        // so a failure it caused would otherwise be captured as a viewer pause
        // and reopen the film frozen. The switch's record of the viewer's state
        // wins while it is holding (0.60.74).
        var appPaused = _pauseBeforeSwitchHold ?? _isPaused;
        var atEnd = _atEnd;
        var mpvPaused = _pauseBeforeSwitchHold ??
                        (_mpvReady ? await GetBoolSafeAsync("pause") : null);
        if (_mpvReady)
            position = await GetDoubleSafeAsync("time-pos") ?? position;

        var playing = PlaybackResume.PlayAfterRestart(appPaused, mpvPaused, atEnd);
        AppLog.Write(
            $"restart: at {position:0.###}s paused={mpvPaused?.ToString() ?? appPaused.ToString()} " +
            $"at-end={atEnd} -> {(playing ? "playing" : "paused")}");
        return (position, !playing);
    }

    /// <summary>
    /// Set once per session: a backend switch is tried a single time, so a genuine
    /// crash cannot bounce the player between two backends.
    /// </summary>
    private bool _gpuFallbackTried;

    /// <summary>
    /// The device probe only proves that a vulkan device exists, not that mpv can
    /// present on it: an old driver can enumerate and still fail at vo init, where
    /// mpv exits with "Error opening/initializing the selected video_out" and the
    /// player is left with no picture at all. That machine still plays on d3d11, so
    /// the first such failure switches the backend and replays the file once.
    /// Returns true when the failure has been taken over, false when the caller
    /// should report it as before.
    /// </summary>
    /// <summary>
    /// True once mpv has a configured video output. "The file loaded" does not
    /// imply a picture: a backend that cannot present can keep playing audio with
    /// <c>vo-configured</c> false and every diagnostics field reading n/a, which is
    /// the dead player this guards against.
    /// </summary>
    private async Task<bool> WaitForVideoOutputAsync(TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            if (await GetBoolSafeAsync("vo-configured") == true)
                return true;
            await Task.Delay(200);
        }

        return false;
    }

    private bool TryGpuFallback(string reason)
    {
        if (_gpuFallbackTried || MpvOptions.GpuApiBackend == "d3d11" || _shuttingDown)
            return false;

        _gpuFallbackTried = true;
        MpvOptions.GpuApiBackend = "d3d11";
        AppLog.Write($"gpu: falling back to d3d11 ({reason})");

        if (_currentFile is null)
            return true;

        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await RestartForSettingsAsync();
            }
            catch (Exception ex)
            {
                AppLog.Write("gpu fallback restart failed: " + ex.Message);
            }
        }));
        return true;
    }

    private async Task RestartForSettingsAsync()
    {
        if (_currentFile is null)
        {
            UpdateFramegenUi();
            return;
        }

        await _lifecycleLock.WaitAsync();
        try
        {
            var file = _currentFile;
            if (file is null)
                return;

            _isBusy = true;
            var (position, paused) = await CaptureRestartStateAsync();

            // The card is deliberately not raised: the held frame covers the gap
            // inside the window instead of a topmost window over the desktop.
            await CaptureRestartPosterAsync();
            await StopMpvAsync();
            _displayModes.RestoreAll();

            // Low Power Mode must survive a restart: it rebuilds without frame
            // generation, not with it.
            var plan = CreatePlan(_sourceFps, LowPowerPicture ? FrameGenerationMode.Off : null);
            AppLog.Write($"restart plan: source={plan.SourceFps:0.###} display={plan.DisplayFps:0.###} " +
                         $"sync={plan.SyncInterval} mode={plan.Mode} note={plan.Note ?? "none"}");
            try
            {
                await StartPlaybackAsync(file, plan, position, paused);
            }
            catch
            {
                _displayModes.RestoreAll();
                throw;
            }

            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            // A restart that never got as far as painting would otherwise leave
            // the held frame on screen for good.
            HideRestartPoster();
            ShowStatus("Could not apply settings: " + ex.Message, isError: true);
            ShowVideoSurface(false);
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    

    private async Task<MediaInfo> ProbeAsync(string path)
    {
        // Reopening a file whose size and timestamp are unchanged needs no mpv:
        // the plan only uses these four values, and everything else the media
        // panel shows is read from the playing instance afterwards.
        if (MediaProbeCache.TryGet(path, out var cached))
        {
            AppLog.Write(
                $"probe cached: {cached.Width}x{cached.Height} {cached.Fps:0.###}fps {cached.Duration:0.###}s");
            return new MediaInfo
            {
                Path = path,
                Width = cached.Width,
                Height = cached.Height,
                Fps = cached.Fps,
                Duration = cached.Duration,
                IsHdr = cached.IsHdr,
                BitDepth = cached.BitDepth
            };
        }

        var baseline = new FrameGenerationPlan(0, 1, 60, FrameGenerationMode.Off);
        try
        {
            // A probe needs the metadata, not a window: no video output, no
            // audio device and no key bindings. That keeps the uncached open
            // (the first time a file is played) close to the cached one.
            await _mpv.StartAsync(BuildMpvOptions(baseline, paused: true, probeOnly: true));
            _mpvReady = true;
            await LoadFileAndWaitAsync(path);

            // Wait for the demuxer to publish the frame size instead of a flat
            // 150 ms sleep; a probe with --vo=null is usually ready at once.
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (await GetIntSafeAsync("video-params/w") is > 0)
                    break;
                await Task.Delay(10);
            }

            var info = await ReadMediaInfoAsync(path);
            MediaProbeCache.Store(
                path, info.Width, info.Height, info.Fps, info.Duration, info.IsHdr,
                info.BitDepth);
            return info;
        }
        finally
        {
            await StopMpvAsync();
        }
    }

    private async Task StartPlaybackAsync(
        string path,
        FrameGenerationPlan plan,
        double startPosition,
        bool paused)
    {
        // The loading card is a separate topmost window over the desktop. On a
        // fresh open it covers a surface that has nothing in it yet, but every
        // mode change restarts mpv too, and flashing a topmost window then made
        // the desktop redraw twice for a picture that was already on screen - a
        // background wallpaper engine read that as the screen being taken away
        // and given back (0.60.20).
        if (VideoHost.Visibility != Visibility.Visible || VideoHost.HostHandle == IntPtr.Zero)
            ShowVideoLoading(path);
        await EnsureHostReadyAsync();
        ShowVideoSurface(true);

        // The probe already told us whether this is HDR, and mpv needs that to
        // configure tone mapping at launch (see MpvOptions.HdrCorrection).
        if (_media is { } known)
            _hdrContent = known.IsHdr;

        UiWatchdog.Phase("playback: starting mpv");
        // Recorded because a background wallpaper tool reacts to a display mode
        // change, and a report of "the wallpaper restarts with frame generation"
        // needs the mode from before and after the restart to be checkable
        // (0.60.20).
        if (_displayModes.GetCurrent(GetDeviceName()) is { } display)
        {
            AppLog.Write(string.Create(CultureInfo.InvariantCulture,
                $"display mode: {display.Width}x{display.Height}@{display.RefreshHz}Hz"));
        }

        var startupOptions = BuildMpvOptions(plan, paused: true);
        await _mpv.StartAsync(startupOptions);
        _mpvReady = true;
        _runningFrameMode = plan.Mode;
        if (plan.Mode != FrameGenerationMode.Off)
            _frameGenFailureNote = null;
        _runningFrameEngine = plan.Mode == FrameGenerationMode.Advanced
            ? startupOptions.RifeEngine
            : null;
        VideoHost.AttachMpvChild();

        // mpv's window is a child HWND, and a child HWND always draws over WPF
        // content whatever the z-order (the airspace problem). The new instance
        // is black until its filter chain produces a frame, so it would cover the
        // held frame with black - which is what the 0.60.24 test measured: the
        // poster was there and the capture still read 0 for the whole warm-up.
        // Hidden until the picture is ready; the poster shows through (0.60.24).
        // The new child window stays visible from the start even while the held
        // frame covers the warm-up: hiding it and showing it again after the
        // filter chain has produced its first frame makes mpv rebuild the
        // swapchain, which is another few seconds of black (measured 0.60.38 -
        // the popup covers the child, so there is nothing to hide it for).

        await InstallKeyBindingsAsync();

        // Set the shader chain while mpv is still idle. Applying it after the
        // file loads costs about a second on a frame-generation mode, because
        // mpv does not answer property writes while the VapourSynth filter is
        // still producing its first frame; an idle instance answers at once.
        await ApplyUpscaleAsync();
        StartupTrace.Mark("shader chain set while idle");

        AppLog.Write("playback mpv ready, loading file");
        StartupTrace.Mark("mpv started for playback");
        UiWatchdog.Phase("playback: loading the file");
        try
        {
            await LoadFileAndWaitAsync(path);
        }
        catch (TimeoutException)
        {
            // A video output that hangs instead of exiting lands here: the file
            // never reports loaded. Same single retry on d3d11.
            if (TryGpuFallback("no picture within 20 s"))
                return;
            throw;
        }

        // A backend that enumerates but cannot present does not always exit: with
        // the vulkan loader present and no ICD, mpv kept playing audio with
        // vo-configured false and every diagnostics field reading n/a (measured
        // 2026-11-27). A file that reports loaded while no video output exists is
        // the same dead player as a crash, so ask before claiming playback.
        if (!await WaitForVideoOutputAsync(TimeSpan.FromSeconds(8)))
        {
            if (MpvOptions.GpuApiBackend == "d3d11" || _gpuFallbackTried)
                throw new InvalidOperationException("mpv configured no video output");

            // Retry this same open on d3d11 instead of restarting: a restart takes
            // the paused state of a playback that never began, which reopened the
            // file paused (measured 2026-11-27). Same arguments, one attempt.
            _gpuFallbackTried = true;
            MpvOptions.GpuApiBackend = "d3d11";
            AppLog.Write("gpu: falling back to d3d11 (no video output within 8 s)");
            await StopMpvAsync();
            _mpvReady = false;
            await StartPlaybackAsync(path, plan, startPosition, paused);
            return;
        }

        AppLog.Write("playback file loaded");
        StartupTrace.Mark("playback file loaded");

        // A remembered position that now sits inside the last ten seconds of
        // the film is the end, not a resume: start over instead of reopening
        // on the credits.
        if (startPosition > 0.05 && _duration > 10 && startPosition > _duration - 10)
            startPosition = 0;

        if (startPosition > 0.05)
        {
            try
            {
                await _mpv.CommandAsync("seek", startPosition, "absolute+exact");
            }
            catch
            {
                // A failed restore seek should not abort playback.
            }
        }

        // Wait for mpv to publish the transfer function rather than sleeping a
        // fixed 120 ms: the property normally answers straight away, and this
        // delay sits in front of the HDR, deband, upscale and unpause steps, so
        // it is felt on every open and every frame-generation switch.
        // The probe already established the transfer function on a filter-free
        // instance, where mpv knows it immediately. Waiting for it here meant
        // up to half a second of dead time on frame-generation modes, because a
        // RIFE/SVPflow filter does not publish video-params until its first
        // frame comes out. The live read is only a fallback.
        if (_media is { } probed)
        {
            _hdrContent = probed.IsHdr;
        }
        else
        {
            _hdrContent = HdrCorrectionService.IsHdrTransfer(await WaitForVideoGammaAsync());
            if (_hdrWaitTicks > 40)
                AppLog.Write($"hdr detection: video-params/gamma took {_hdrWaitTicks} ms to appear");
        }
        // Colour and debanding came in as launch options; only the status text
        // is left to update, which is what made this path cost 1.1 s on frame
        // generation before. Toggling either switch still applies live.
        UpdateHdrStatus();
        UpdateDebandStatus();

        // The tour owns the window while it runs: a film that opens under it
        // starts paused and is resumed when the tour closes, instead of playing
        // behind the captions (0.60.74).
        if (!paused && _tour is not null)
        {
            _tourHoldsPlayback = true;
            paused = true;
            AppLog.Write("tour: playback held while the tour runs");
        }

        try
        {
            await _mpv.SetPropertyAsync("pause", paused);
        }
        catch (Exception ex)
        {
            // This write was the whole mechanism behind the frozen picture at
            // 00:00, and the catch used to discard the one thing that would
            // have proved it: the exception. The retry loop below is what makes
            // playback recover; this line is what makes the next recurrence
            // explain itself in app.log instead of staying a theory.
            if (PlaybackResume.DescribeUnpauseFailure(!paused, ex) is { } failure)
                AppLog.Write(failure);
        }

        _isPaused = paused;
        _atEnd = false;

        // The write above is a request, not a fact: mpv holds its player thread
        // while a frame-generation filter initialises, and a property write that
        // lands then expires on the two-second write lock and is dropped. The
        // instance then sat paused at 00:00 while the app believed it was playing
        // - nothing presented, nothing dropped, GPU idle, and the box reading
        // smooth. This is the path a settings switch takes, which is why a fresh
        // open with the same plan was fine and a switch to Quality froze twice
        // (0.59.1).
        await EnsureRunningAsync(paused);

        StartupTrace.Mark("playback started");

        // Keep the loading card up while mpv is still producing its first
        // frames (frame generation especially can take several seconds before
        // the first picture appears); hiding it early left a black gap that
        // read as "not playing". The second HideVideoLoading() below covers
        // the normal case once media info has been read.

        // A count read for the previous film must not stand in for this one: the
        // observation below reports the new chain as soon as it exists.
        _chainChannels = 0;

        await ObservePropertiesAsync();

        _plan = plan;
        // Start the Off-mode diagnostic window here, after the plan is known,
        // so its first sample lands five seconds into playback rather than on
        // the startup timer tick.
        _lastOffDiagnosticAt = DateTime.UtcNow;
        UiWatchdog.Phase("playback: reading media info");
        _media = await ReadMediaInfoAsync(path);
        // Matroska carries no nominal frame rate, so mpv answers no container-fps
        // and, this early, no estimated-vf-fps either. The probe already read the
        // rate from the container's own timestamps; keep it rather than letting a
        // zero here blank the info panel and collapse the rate row to Match Hz.
        if (_media.Fps > 0.01)
            _sourceFps = _media.Fps;
        else
            _media.Fps = _sourceFps;
        _duration = _media.Duration > 0.01 ? _media.Duration : _duration;
        _seekMaximum = 0;
        UpdateMediaInfoUi();
        // The speaker selector is built from the file's layout and was only ever
        // filled at startup, with no file open - so it offered "All speakers"
        // alone for the whole session. This rebuilds it for the file that just
        // opened, before the DSP graph below is written.
        UpdateAudioUi();
        _ = RefreshAudioTracksAsync();
        _ = ApplyAudioDspAsync();
        UpdateFramegenUi();
        UpdatePlaybackUi();
        _lastTimePos = startPosition;
        _lastTimeUiUpdate = DateTime.MinValue;
        UpdateTimeUi(startPosition);
        UiWatchdog.Phase("playback");

        if (_isFullscreen)
        {
            _ = SendOscVisibilityAsync("never");
            _ = SendShowTextAsync("Esc exits fullscreen", 3200);
        }

        HideVideoLoading();
        if (RestartPosterPopup.IsOpen)
        {
            // The held frame covers the warm-up, and it stays up until the new
            // instance reports a frame instead of until it finishes loading the
            // file: a generator's chain produces nothing for seconds after
            // `file-loaded`, and revealing the child there is exactly the black
            // 0.60.36 measured (4.0 s Performance, 7.4 s Quality). `video-params`
            // is the first point at which a frame has reached the video output,
            // so it is the point at which the held frame has something to hand
            // over to (0.60.38).
            var frameClock = System.Diagnostics.Stopwatch.StartNew();
            var hadFrame = await WaitForMovingPictureAsync(startPosition, paused, 30000);
            AppLog.Write(
                $"restart: picture {(hadFrame ? "moving" : "never moved")} in {frameClock.ElapsedMilliseconds} ms " +
                $"(poster {(hadFrame ? "released" : "left up")})");
            await Task.Delay(40);
        }
        HideRestartPoster();

        // Generated frames are timed against the audio clock, so a fresh mpv
        // starts in sync. Warm-up stalls can still leave a static offset, and
        // mpv only clears one on the next seek, so verify once it settles.
        var generation = Interlocked.Increment(ref _playbackGeneration);
        _appliedAudioDelay = 0; // every mpv start begins with --audio-delay=0
        _cacheBufferingPercent = -1; // read again from the new instance
        _lastDropCount = -1;
        _dropWarningShown = false;
        if (plan.Mode != FrameGenerationMode.Off)
            _ = WatchAudioSyncAsync(generation);

        // Self-calibration is parked: the capture-correlation sweep on this
        // machine never produced a confident match (best r ~ 0), so triggering it
        // would only restart playback twice and fall back to the same figure. The
        // measurement code stays for when that is solved; the fault is recorded
        // in AGENTS.md.
    }

    /// <summary>
    /// Retries the unpause until mpv confirms it, then says so if it never does.
    /// The policy is <see cref="PlaybackResume"/>; a paused start is left alone.
    ///
    /// Called after every start and after every exact seek that held playback:
    /// both write <c>pause</c> while the player thread may still be rebuilding a
    /// frame-generation filter, which is how a single write gets dropped.
    ///
    /// "Did not answer" is not the same fault as "did not act on the write", and
    /// the tester's 0.60.78 log shows the cost of treating them alike: three
    /// ten-second writes plus their reads on a player that had already stopped
    /// answering, 52 s after the click. The first timeout now ends the loop and
    /// the caller restarts mpv (0.60.79).
    /// </summary>
    private async Task<ResumeOutcome> EnsureRunningAsync(bool paused, string? failureMessage = null)
    {
        if (!PlaybackResume.NeedsUnpause(!paused, null))
            return ResumeOutcome.NotNeeded;

        var unreadable = 0;

        for (var attempt = 0; attempt < PlaybackResume.MaxAttempts; attempt++)
        {
            if (!_mpvReady)
                return ResumeOutcome.StillPaused;

            // Write, then read. A read first would report "not confirmed" for a
            // pause this player made on purpose - a seek holds playback across a
            // filter rebuild - so every generating seek would log a lost write
            // that never happened.
            try
            {
                await _mpv.SetPropertyAsync(
                    "pause", false, PlaybackResume.UnpauseWriteSeconds);
            }
            catch (Exception ex)
            {
                if (PlaybackResume.DescribeUnpauseFailure(wantsToPlay: true, ex) is { } failure)
                    AppLog.Write(failure);

                if (PlaybackResume.IsUnresponsive(ex))
                {
                    AppLog.Write(
                        $"unpause gave up after {attempt + 1} attempt(s): mpv stopped answering");
                    ShowStatus(
                        failureMessage ?? "Playback did not resume \u00b7 restarting",
                        isError: true);
                    return ResumeOutcome.Unresponsive;
                }
            }

            var stillPaused = await GetBoolSafeAsync("pause");
            if (!PlaybackResume.NeedsUnpause(true, stillPaused))
            {
                if (attempt > 0)
                {
                    AppLog.Write(
                        $"unpause confirmed after {attempt + 1} attempt(s) - " +
                        $"{attempt} earlier write(s) did not reach the player");
                }

                return ResumeOutcome.Confirmed;
            }

            // An unreadable pause is a read that ran into the same wedged
            // playloop. One is a race; two in a row is an unresponsive player.
            if (stillPaused is null && ++unreadable >= PlaybackResume.MaxUnreadableReads)
            {
                AppLog.Write(
                    $"unpause gave up after {attempt + 1} attempt(s): pause unreadable");
                ShowStatus(
                    failureMessage ?? "Playback did not resume \u00b7 restarting",
                    isError: true);
                return ResumeOutcome.Unresponsive;
            }

            AppLog.Write(
                $"unpause not confirmed (attempt {attempt + 1}/{PlaybackResume.MaxAttempts}), " +
                $"pause={stillPaused?.ToString() ?? "unreadable"}");
            await Task.Delay(PlaybackResume.DelayFor(attempt));
        }

        AppLog.Write($"unpause gave up after {PlaybackResume.MaxAttempts} attempts");
        ShowStatus(
            failureMessage ?? "Playback did not start \u00b7 try opening the file again",
            isError: true);
        return ResumeOutcome.StillPaused;
    }

    /// <summary>
    /// Keeps audio and video locked while frames are generated, whatever rate
    /// the FPS slider picked.
    ///
    /// mpv times video against the audio clock, so a generator that can produce
    /// the requested rate stays at ~0 forever. When it cannot (4K at 38.5 fps
    /// measured ~35 fps on the RX 7900 XTX) the picture falls behind the audio a
    /// little each second and mpv never catches it up: frame dropping is already
    /// active, and it stops entirely once the effective rate drops below 10 fps,
    /// so the offset simply kept growing to 3 s in 40 s. Re-seeking to the audio
    /// position resets both clocks and is the only correction mpv offers; bounded
    /// this way the audio can never run away from the picture.
    /// </summary>
    private async Task WatchAudioSyncAsync(int generation)
    {
        _audioSyncWatchRunning = true;
        try
        {
        // The filter needs a moment before its numbers mean anything.
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
            return;

        await AlignStandingAudioOffsetAsync(generation);

        // A filter that has just restarted - a mode switch, a seek, the first
        // seconds of a file - is filling its queues and looks like a large
        // standing offset. Correcting against that bakes a wrong delay into the
        // rest of the playback, which is what made a mode switch leave the
        // audio wrong at every later point of the file.
        var settleAt = DateTime.UtcNow.AddSeconds(4);

        var repairs = 0;
        var warned = false;
        var unavailable = 0;
        var lastReport = DateTime.MinValue;
        var lastSyncReport = DateTime.MinValue;

        while (generation == Volatile.Read(ref _playbackGeneration) &&
               _mpvReady && !_shuttingDown)
        {
            if (_isPaused)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            var avsync = await GetDoubleSafeAsync("avsync");
            if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
                return;

            if (avsync is null)
            {
                // Unavailable while a seek rebuilds the filter chain. Ending the
                // watch here is what let a jump to a later scene stay unaligned
                // for the rest of the file, so wait it out instead.
                if (++unavailable > 40)
                    return;

                await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            unavailable = 0;

            if (DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(5))
            {
                lastReport = DateTime.UtcNow;
                AppLog.Write($"avsync {avsync.Value:0.###}s delay={TotalAudioDelaySeconds:0.###}s");
            }

            if (DateTime.UtcNow - lastSyncReport > TimeSpan.FromSeconds(30))
            {
                lastSyncReport = DateTime.UtcNow;
                await LogSyncReportAsync(avsync.Value, generation);
            }

            if (DateTime.UtcNow < settleAt || DateTime.UtcNow < _audioSyncSettleUntil)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            // During a fullscreen transition the renderer stalls and avsync is
            // meaningless; correcting against it bakes in a wrong delay or
            // triggers a re-seek. Wait it out and let the picture recover.
            if (DateTime.UtcNow < _fullscreenTransitionUntil)
            {
                settleAt = DateTime.UtcNow.AddSeconds(4);
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            // 100 ms of lip-sync error is plainly visible; a fifth of a frame is
            // not. Anything larger gets corrected.
            const double threshold = 0.1;
            if (Math.Abs(avsync.Value) > threshold)
            {
                // A correction that has to re-seek rebuilds the filter chain;
                // judging it again while it is still filling made the watchdog
                // re-seek every few seconds, and each re-seek is a stutter and
                // a handful of dropped frames. Give the new chain time to settle.
                if (Math.Abs(avsync.Value) > 1.0)
                    settleAt = DateTime.UtcNow.AddSeconds(4);

                if (await CorrectAvSyncAsync(avsync.Value, generation))
                    repairs++;
                else
                    return;

                // Repeated corrections mean the generator cannot hold the chosen
                // rate. That rate is exactly what the card asked for - there is no
                // model deciding it is reachable - so a restart on top of a
                // transient would only cost more buffers; say so once and point at
                // the sliders, which are what fixes a rate this machine cannot hold.
                if (!warned && repairs >= 4)
                {
                    warned = true;
                                         ShowStatus("Frame Generation is behind the audio clock · lower Resolution or FPS");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(1000));
                continue;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
        }
        finally
        {
            _audioSyncWatchRunning = false;
        }
    }

    /// <summary>
    /// Periodic record of what the player is doing about sync, so a regression
    /// shows up in <c>app.log</c> during ordinary playback: the mode and rate the
    /// compensation is derived from, the delay mpv really has, and mpv's own
    /// residual. mpv's clock cannot see the generated picture's lead — that is
    /// why the figure is measured outside and stored as a constant — so this line
    /// guards the other half: that the constant is still the one being applied.
    /// A silent retune by any path shows up as `sync regression`.
    /// </summary>
    private async Task LogSyncReportAsync(double avsync, int generation)
    {
        if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
            return;

        var mode = _plan?.Mode ?? _settings.SmoothMotion;
        var fps = _plan?.DisplayFps ?? 0;
        var expected = Math.Round(AudioDelaySeconds + _appliedAudioDelay, 3);
        var actual = await GetDoubleSafeAsync("audio-delay");
        var drops = await GetDoubleSafeAsync("frame-drop-count");
        var reportedDisplay = await GetDoubleSafeAsync("display-fps");
        var estimatedDisplay = await GetDoubleSafeAsync("estimated-display-fps");

        if (drops is not null)
        {
            var count = (int)drops.Value;
            if (_lastDropCount >= 0 && count - _lastDropCount > 150 && !_dropWarningShown)
            {
                _dropWarningShown = true;
                // Logged, not toasted: the drop box in the transport row now
                // carries the same news, with the lever to fix it.
                AppLog.Write($"drop warning: {count - _lastDropCount} frames dropped in the last sync window");
            }

            _lastDropCount = count;
        }

        AppLog.Write("sync report: " +
                     $"mode={mode} fps={fps:0.##} lead={FrameGenerationDelaySeconds * 1000:0}ms " +
                     $"expected={expected:0.###}s " +
                     $"mpv-delay={(actual is null ? "n/a" : actual.Value.ToString("0.###", CultureInfo.InvariantCulture) + "s")} " +
                     $"avsync={avsync:0.###}s " +
                     $"drops={(drops is null ? "n/a" : drops.Value.ToString("0", CultureInfo.InvariantCulture))} " +
                     $"display-fps={(reportedDisplay is null ? "n/a" : reportedDisplay.Value.ToString("0.##", CultureInfo.InvariantCulture))} " +
                     $"estimated-display-fps={(estimatedDisplay is null ? "n/a" : estimatedDisplay.Value.ToString("0.##", CultureInfo.InvariantCulture))}");

        if (actual is not null && Math.Abs(actual.Value - expected) > 0.02)
        {
            AppLog.Write($"sync regression: mpv is running audio-delay {actual.Value:0.###}s " +
                         $"but {mode} needs {expected:0.###}s " +
                         $"({FrameGenerationDelaySeconds * 1000:0} ms of measured picture lead)");

            // Something retuned the delay behind the player's back. Leaving it
            // wrong would undo the measured compensation for the rest of the
            // file, so put the right value back; mpv's own residual cannot see
            // this offset, so nothing else would ever catch it.
            try
            {
                await _mpv.SetPropertyAsync("audio-delay", expected);
                AppLog.Write($"sync regression: audio-delay put back to {expected:0.###}s");
            }
            catch
            {
                // Read-only right now; the next report tries again.
            }
        }
    }

    /// <summary>
    /// Corrects a measured A/V offset. A standing lag is fixed by moving the
    /// audio onto the picture with <c>audio-delay</c>: no filter rebuild, no
    /// dropped or repeated frame, so a jump to a new scene in a generating mode
    /// recovers in a fraction of a second. Only when the accumulated delay would
    /// pass a second — which means the picture is sliding backwards rather than
    /// sitting at a fixed offset — is the picture re-seeked to the audio clock.
    /// </summary>
    private async Task<bool> CorrectAvSyncAsync(double avsync, int generation)
    {
        if (_settings.AudioDelayMs != 0)
            return false;

        if (_appliedAudioDelay + avsync is var target && Math.Abs(target) <= 1.0)
        {
            try
            {
                await _mpv.SetPropertyAsync("audio-delay", Math.Round(target + AudioDelaySeconds, 3));
            }
            catch
            {
                return false;
            }

            _appliedAudioDelay = Math.Round(target, 3);
            AppLog.Write($"avsync {avsync:0.###}s -> audio-delay {_appliedAudioDelay:0.###}s");
            return true;
        }

        var position = await GetDoubleSafeAsync("time-pos");
        if (position is null || generation != Volatile.Read(ref _playbackGeneration))
            return false;

        try
        {
            await _mpv.CommandAsync("seek", position.Value, "absolute+exact");
            await _mpv.SetPropertyAsync("audio-delay", AudioDelaySeconds);
        }
        catch
        {
            return false;
        }

        _appliedAudioDelay = 0;
        _lastTimePos = position.Value;
        _lastTimeUiUpdate = DateTime.MinValue;
        AppLog.Write($"avsync {avsync:0.###}s -> resync at {position.Value:0.###}s " +
                     $"(audio-delay {TotalAudioDelaySeconds:0.###}s kept)");
        return true;
    }

    /// <summary>
    /// Removes a constant lip-sync offset, which is a different problem from the
    /// drift the watchdog above handles. A temporal filter has to see the next
    /// source frame before it can produce the frames after the current one, so
    /// the picture can sit a fixed fraction of a frame behind the audio clock at
    /// every presentation rate, and mpv neither reports it as drift nor corrects
    /// it on its own. Sampling <c>avsync</c> over a couple of seconds gives that
    /// standing offset; applying it as <c>audio-delay</c> moves the audio to the
    /// picture instead of moving the picture, so there is no seek and nothing is
    /// repeated or dropped. The samples are logged either way, so the figure on
    /// screen can be checked against what was measured.
    /// </summary>
    private async Task AlignStandingAudioOffsetAsync(int generation)
    {
        if (_settings.AudioDelayMs != 0)
            return;

        // Let the generator settle: a filter that is still warming up lags by
        // seconds, and aligning to that would bake in a wrong audio delay for
        // the whole file. Only a *steady* offset is treated as a real one.
        await Task.Delay(TimeSpan.FromSeconds(4));

        var samples = new List<double>(12);
        for (var i = 0; i < 12; i++)
        {
            if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
                return;

            var sample = await GetDoubleSafeAsync("avsync");
            if (sample is null || _isPaused)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                continue;
            }

            samples.Add(sample.Value);
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        if (samples.Count < 8)
            return;

        samples.Sort();
        var median = samples[samples.Count / 2];
        var spread = samples[^1] - samples[0];
        AppLog.Write("avsync samples: " +
                     string.Join(" ", samples.Select(value => value.ToString("0.###", CultureInfo.InvariantCulture))) +
                     $" median={median:0.###}s spread={spread:0.###}s");

        if (spread > 0.03)
            return; // still moving: the watchdog owns this one

        if (Math.Abs(median) < 0.02 || Math.Abs(median) > 0.3)
            return;

        if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
            return;

        try
        {
            await _mpv.SetPropertyAsync("audio-delay", Math.Round(median + AudioDelaySeconds, 3));
            _appliedAudioDelay = Math.Round(median, 3);
            AppLog.Write($"audio-delay aligned to {_appliedAudioDelay:0.###}s (picture was " +
                         (median > 0 ? "behind" : "ahead of") + " the audio clock)");
        }
        catch
        {
            // Alignment is best effort; playback continues unaligned.
        }
    }

    private MpvOptions BuildMpvOptions(FrameGenerationPlan plan, bool paused, bool probeOnly = false)
    {
        var hdr = ResolveHdr();

        // Resolved before mpv starts, so the very first frame is already
        // debanded the way this file deserves; the live toggle uses the same
        // value (CurrentDeband), so launch and runtime cannot disagree.
        var deband = CurrentDeband;
        return new MpvOptions
        {
            ProbeOnly = probeOnly,
            MpvPath = Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe"),
            Wid = VideoHost.HostHandle,
            Mode = plan.Mode,
            PictureLeadSeconds = PictureLeadFor(plan.Mode),
            ShareDelaySeconds = _shareAudioDelay,
            SourceFps = plan.SourceFps,
            TargetFps = plan.DisplayFps,
            TargetMultiple = plan.SourceMultiple,
            // The real panel rate, not the plan's presentation rate: mpv cannot
            // detect it through --wid and otherwise presents generated frames at
            // its 60 Hz fallback.
            DisplayFpsOverride = RifeDisplayRefresh,
            SvpFlowUseGpu = plan.SvpFlowUseGpu,
            SvpFlowScale = plan.SvpFlowScale,
            ColorMatrix = _media?.ColorMatrix,
            ColorRange = _media?.ColorRange,
            VapourSynthRoot = RifeFrameGenerator.RuntimeRoot,
            RifeTuning = plan.IsAdvanced
                ? new RifeTuning(plan.RifeScale, plan.RifeThreads, plan.RifeDeviceIndex)
                : null,
            RifeEngine = ResolveFrameEngine(),
            RifePackRoot = ComputePackService.Detect() is { Installed: true } pack
                ? pack.Folder
                : null,
            VideoWidth = _media?.Width ?? 0,
            VideoHeight = _media?.Height ?? 0,
            Volume = Math.Clamp(_settings.Volume, 0, 150),
            AudioFilterGraph = probeOnly
                ? null
                : AudioDsp.BuildGraph(_settings, _media?.AudioChannels ?? 0),
            AudioBitstream = _settings.AudioBitstream,
            AudioExclusive = _settings.AudioExclusive,
            Speed = Math.Clamp(_settings.PlaybackSpeed, 0.25, 4.0),
            SubtitleScale = Math.Clamp(_settings.SubtitleScale, 0.6, 2.0),
            SubtitlesVisible = _settings.SubtitlesVisible,
            AudioLanguages = _settings.AudioLanguages,
            SubtitleLanguages = _settings.SubtitleLanguages,
            AudioDevice = _settings.AudioDevice,
            HardwareDecoding = _settings.HardwareDecoding,
            HdrCorrection = hdr.Correction,
            HdrPassthrough = hdr.Passthrough,
            NativeHdr = hdr.NativeHdr,
            HdrPeakNits = hdr.Display.PeakNits,
            HdrContrast = hdr.Display.Contrast,
            HdrReferenceWhiteNits = hdr.Display.SdrWhiteNits,
            Deband = deband.Enabled,
            DebandIterations = deband.Iterations,
            DebandRange = deband.Range,
            DebandThreshold = deband.Threshold,

            // Sound plays on the viewer too: the host's own audio is delayed by
            // the same delay, so both rooms hear the same moment. The player's
            // own mute is the only thing that silences a viewer.
            Muted = _settings.Muted,
            SharedPlayback = _shareClientMode,
            Paused = paused,
            // Per copy: mpv holds this file open for writing, and one window
            // sharing it with another made the second mpv impossible to start
            // (`share open failed: ... 'mpv.log' is being used by another
            // process`), which is how the 0.60.26 two-instance test found it.
            LogPath = Path.Combine(AppPaths.Folder, "mpv.log")
        };
    }

    private async Task EnsureHostReadyAsync()
    {
        if (VideoHost.HostHandle != IntPtr.Zero)
            return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReady(object? sender, EventArgs e) => tcs.TrySetResult(true);

        VideoHost.HostReady += OnReady;
        try
        {
            VideoHost.Visibility = Visibility.Visible;
            UpdateLayout();
            if (VideoHost.HostHandle != IntPtr.Zero)
                return;

            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            if (VideoHost.HostHandle == IntPtr.Zero)
                throw new InvalidOperationException("The video surface could not be created.");
        }
        finally
        {
            VideoHost.HostReady -= OnReady;
        }
    }

    private void ShowVideoSurface(bool show)
    {
        if (!show)
        {
            HideVideoLoading();
            _restartPosterToken++;
            RestartPosterPopup.IsOpen = false;
            RestartPoster.Source = null;
            // A different film: the last held frame must not cover its open.
            _lastPoster = null;
            ResetFrameStats();
        }
        IdleOverlay.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        VideoHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Holds the last painted frame over an mpv restart.
    ///
    /// The "Opening video" card used to cover this gap, but it is a separate
    /// topmost window raised over the desktop for a picture that is already on
    /// screen. A grab of the player's own surface covers the same teardown inside
    /// the window: mpv's child window is destroyed at the start of every restart
    /// and the surface is black until the new instance paints, which reads as a
    /// flash on a mode change (0.60.22).
    /// </summary>
    /// <summary>
    /// Takes the frame mpv is presenting, with no chrome in it.
    ///
    /// It is the picture itself, not the screen, so the player's own sidebar and
    /// any other window on top cannot end up in it - and the sidebar covers a
    /// corner of the video exactly when a mode is switched from it, which is why
    /// a screen grab was never the right source (0.60.24). When mpv cannot give
    /// a frame there is simply no poster and the restart goes without one
    /// (0.60.25).
    /// </summary>
    private async Task CaptureRestartPosterAsync()
    {
        if (!_mpvReady || _photoMode || _media is null)
            return;

        // In this copy's own folder: two windows restarting at once must not
        // write each other's held frame.
        var path = Path.Combine(AppPaths.Folder, "restart-frame.png");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
                File.Delete(path);

            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _mpv.ScreenshotToFileAsync(path);
            }
            catch (MpvException) when (!File.Exists(path))
            {
                // One ask, then hold. mpv refuses a grab the instant it has no
                // frame to give - a switch that lands while a previous restart is
                // still loading gets here - and it keeps refusing until its chain
                // produces one, which is the whole warm-up (seconds for a
                // generator restart). Measured across two storm rounds: every
                // fresh frame arrived on the first ask, and every refusal stayed
                // refused through 400 ms of retries, so a retry loop bought no
                // grab and only delayed the restart it was covering (0.60.35).
                AppLog.Write(
                    "restart poster: no frame (" +
                    (_mpv.IsRunning ? "instance still warming" : "instance gone") + ")");
                HoldPreviousPoster();
                return;
            }

            // The command answers before mpv has finished writing the file.
            for (var i = 0; i < 100 && !File.Exists(path); i++)
                await Task.Delay(10);
            AppLog.Write($"restart poster: mpv frame in {started.ElapsedMilliseconds} ms");
            if (!File.Exists(path))
            {
                AppLog.Write("restart poster: mpv wrote no frame");
                return;
            }

            var image = new BitmapImage();
            image.BeginInit();
            // OnLoad copies the pixels now, so the file can go immediately.
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            ShowRestartPoster(image);
        }
        catch (Exception ex)
        {
            // A poster is a comfort, never a requirement: the restart proceeds.
            AppLog.Write("restart poster: mpv screenshot: " + ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // A stray frame in the app's own folder is harmless.
            }
        }
    }

    private void ShowRestartPoster(BitmapSource source)
    {
        _restartPosterToken++;
        RestartPoster.BeginAnimation(OpacityProperty, null);
        RestartPoster.Opacity = 1;
        RestartPoster.Source = source;
        SizeRestartPoster();
        RestartPosterPopup.IsOpen = true;
        _lastPoster = source;
        _lastPosterFile = _currentFile;
    }

    /// <summary>
    /// Sizes the held frame to the video area it covers.
    ///
    /// A popup's child is laid out on its own, so it cannot inherit the video
    /// grid's size and has to be given it; it is re-sized on every window size
    /// change while it is open.
    /// </summary>
    private void SizeRestartPoster()
    {
        RestartPosterSurface.Width = Math.Max(1, VideoFrame.ActualWidth);
        RestartPosterSurface.Height = Math.Max(1, VideoFrame.ActualHeight);
    }

    /// <summary>
    /// A popup is created as a topmost window of its own: this one must cover
    /// this window's video and nothing else, and must not take the mouse away
    /// from the warm-up it covers - a restart can last seconds, and the user may
    /// want to click through it.
    /// </summary>
    private void RestartPosterPopup_Opened(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(RestartPosterSurface) is not HwndSource source ||
            source.Handle == IntPtr.Zero)
            return;

        NativeMethods.SetWindowPos(source.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        var styles = NativeMethods.GetWindowLongPtr(source.Handle, NativeMethods.GWL_EXSTYLE).ToInt64();
        var wanted = styles | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        if (wanted != styles)
            NativeMethods.SetWindowLongPtr(source.Handle, NativeMethods.GWL_EXSTYLE, new IntPtr(wanted));
    }

    private void RestartPosterPopup_Closed(object? sender, EventArgs e)
    {
        RestartPoster.Source = null;
        RestartPoster.BeginAnimation(OpacityProperty, null);
        RestartPoster.Opacity = 1;
    }

    /// <summary>
    /// Keeps the frame that is already on screen over a restart whose grab could
    /// not be taken.
    ///
    /// A warm-up that never produced a frame has nothing to give, but the window
    /// must not go blank: the previous held frame is the same film a second or two
    /// earlier, and holding it is what a restart looked like anyway. Blank is the
    /// one outcome a user reads as a crash (0.60.32).
    /// </summary>
    private void HoldPreviousPoster()
    {
        // A frame of another film is not a poster for this one: after a file
        // switch with no successful grab yet there is nothing to hold.
        if (_lastPoster is null ||
            !string.Equals(_lastPosterFile, _currentFile, StringComparison.OrdinalIgnoreCase))
            return;

        ShowRestartPoster(_lastPoster);
        AppLog.Write("restart poster: holding the previous frame");
    }

    /// <summary>Fades the held frame out once the new mpv has painted.</summary>
    private void HideRestartPoster()
    {
        if (!RestartPosterPopup.IsOpen)
            return;

        // The held frame is over: mpv's window goes back on even when the restart
        // failed and no picture is coming, so the surface is never left hidden.
        VideoHost.SetChildVisible(true);

        var token = _restartPosterToken;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(
            1, 0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            // A capture in the meantime owns the surface now.
            if (token != _restartPosterToken)
                return;

            RestartPosterPopup.IsOpen = false;
        };
        RestartPoster.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Waits until the instance reports a real frame, not just a loaded file.
    ///
    /// `video-params` is published when a frame reaches the video output, which
    /// for a generator is the moment its filter chain finishes its first frame -
    /// seconds after `file-loaded`. The old pick-up took `file-loaded` as proof
    /// and put an unpainted child window on screen, which is the black the
    /// 0.60.36 captures measured (0.60.38).
    /// </summary>
    private async Task<bool> WaitForPresentedFrameAsync(int timeoutMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (!_mpvReady || !_mpv.IsRunning)
                return false;
            if (await GetIntSafeAsync("video-params/w") is > 0)
                return true;
            await Task.Delay(30);
        }
        return false;
    }

    /// <summary>
    /// Waits until the new instance is showing its own picture, not just holding
    /// a frame in its filter chain.
    ///
    /// `video-params` is not that moment: mpv publishes it when the first frame
    /// comes out of the chain, and the video output then still needs seconds to
    /// present (measured 0.60.38: 6.1 s of black behind a released poster). The
    /// playback clock is: this file carries no audio, so it only advances while
    /// frames are being consumed, and a stalled generator leaves it standing.
    /// The held frame is released once the clock is 0.25 s past the position it
    /// was grabbed at, which is only possible if the picture has moved on.
    /// </summary>
    private async Task<bool> WaitForMovingPictureAsync(double heldPosition, bool paused, int timeoutMs)
    {
        if (!await WaitForPresentedFrameAsync(timeoutMs))
            return false;

        // A paused restart has nothing to move: the frame that is there is the
        // picture, so the held frame has done its job.
        if (paused)
            return true;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (!_mpvReady || !_mpv.IsRunning)
                return false;
            var position = await GetDoubleSafeAsync("time-pos");
            if (position is { } now && now >= heldPosition + 0.25)
                return true;
            await Task.Delay(80);
        }
        return false;
    }

    private void ShowVideoLoading(string? path)
    {
        var window = EnsureVideoLoadingWindow();
        _videoLoadingTitle!.Text = string.IsNullOrWhiteSpace(path)
            ? "Opening video"
            : Path.GetFileName(path);
        window.Topmost = Topmost;
        PositionVideoLoadingWindow();
        if (!window.IsVisible)
            window.Show();
        PositionVideoLoadingWindow();
        window.UpdateLayout();

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero && NativeMethods.GetWindowRect(handle, out var placed))
        {
            var main = new WindowInteropHelper(this).Handle;
            var frame = NativeMethods.GetWindowRect(main, out var outer) ? outer : default;
            var clientOrigin = new NativeMethods.POINT();
            NativeMethods.ClientToScreen(main, ref clientOrigin);
            AppLog.Write($"loading card: {placed.Left},{placed.Top} " +
                $"{placed.Right - placed.Left}x{placed.Bottom - placed.Top} · " +
                $"frame {frame.Left},{frame.Top} {frame.Right - frame.Left}x{frame.Bottom - frame.Top} · " +
                $"client {clientOrigin.X},{clientOrigin.Y} · " +
                $"title {TitleBarRow.ActualHeight:0.#} bar {ControlsRow.ActualHeight:0.#} dip");
        }
    }

    private void HideVideoLoading()
    {
        if (_videoLoadingWindow is { IsVisible: true })
            _videoLoadingWindow.Hide();
    }

    private Window EnsureVideoLoadingWindow()
    {
        if (_videoLoadingWindow is not null)
            return _videoLoadingWindow;

        _videoLoadingTitle = new TextBlock
        {
            FontFamily = (FontFamily)FindResource("DisplayFont"),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 520
        };

        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 520,
            Margin = new Thickness(32)
        };

        // The same card the idle screen draws, so an open looks like the player
        // rather than a bare black sheet with two lines on it: one rounded badge,
        // the display font, the muted subtitle and the accent bar (0.60.76).
        var badge = new Border
        {
            Width = 76,
            Height = 76,
            CornerRadius = new CornerRadius(24),
            Background = (Brush)FindResource("ControlBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        badge.Child = new TextBlock
        {
            Text = "\uE714",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 32,
            Foreground = (Brush)FindResource("Accent2Brush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(badge);

        _videoLoadingTitle!.FontSize = 20;
        _videoLoadingTitle.Margin = new Thickness(0, 20, 0, 0);
        panel.Children.Add(_videoLoadingTitle);
        panel.Children.Add(new TextBlock
        {
            Text = "Opening video...",
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = (Brush)FindResource("TextMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new ProgressBar
        {
            IsIndeterminate = true,
            Width = 180,
            Height = 2,
            Margin = new Thickness(0, 18, 0, 0),
            Background = (Brush)FindResource("ControlBrush"),
            Foreground = (Brush)FindResource("Accent2Brush"),
            BorderThickness = new Thickness(0)
        });

        var backdrop = (Brush)FindResource("VideoBackgroundBrush");
        var root = new Grid { Background = backdrop };
        root.Children.Add(panel);

        _videoLoadingWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = true,
            Background = backdrop,
            Focusable = false,
            Owner = this,
            Content = root
        };

        return _videoLoadingWindow;
    }

    /// <summary>
    /// The video area in screen device pixels, taken from the window's client
    /// rectangle and its own rows.
    ///
    /// WPF's screen transforms are not usable for this: on this window
    /// <c>PointToScreen</c> and <c>TransformToAncestor</c> both reported the video
    /// area 14 px right and 28 px down of where the picture actually starts
    /// (measured 2026-11-27 at 150 %: transforms said 932,624 for a picture whose
    /// first row is 918,596), which left a strip of desktop at the window's left
    /// edge and the film showing above the card. The client rectangle and the
    /// row heights are the layout the renderer uses, so the card lands on the
    /// picture instead of near it.
    /// </summary>
    private (int X, int Y, int Width, int Height) VideoAreaRectInDevicePixels(Matrix toDevice)
    {
        var main = new WindowInteropHelper(this).Handle;
        var origin = new NativeMethods.POINT();
        if (main == IntPtr.Zero ||
            !NativeMethods.GetClientRect(main, out var client) ||
            !NativeMethods.ClientToScreen(main, ref origin))
        {
            var point = VideoAreaGrid.PointToScreen(new Point(0, 0));
            var size = toDevice.Transform(
                new Point(VideoAreaGrid.ActualWidth, VideoAreaGrid.ActualHeight));
            return ((int)Math.Round(point.X), (int)Math.Round(point.Y),
                Math.Max(1, (int)Math.Round(size.X)), Math.Max(1, (int)Math.Round(size.Y)));
        }

        var title = (int)Math.Round(TitleBarRow.ActualHeight * toDevice.M22);
        var bar = (int)Math.Round(ControlsRow.ActualHeight * toDevice.M22);
        var column = (int)Math.Round(_sidebarColumn * toDevice.M11);
        var width = Math.Max(1, client.Right - client.Left - column);
        var height = Math.Max(1, client.Bottom - client.Top - title - bar);
        return (origin.X + column, origin.Y + title, width, height);
    }

    /// <summary>
    /// Puts the card exactly on the video area, in device pixels.
    ///
    /// It used to place the card by converting the area's screen point into DIPs
    /// and assigning <c>Left</c>/<c>Top</c>. At 150 % that landed the card 14 px
    /// right and 28 px down of the picture (measured 2026-11-27, window 1283x669
    /// DIP: video area at 932,624, card window at 918,596 + the same size), so a
    /// strip of the surface under it showed at the left edge and the card ran past
    /// the frame on the right. <c>SetWindowPos</c> takes device pixels and cannot
    /// be scaled twice.
    /// </summary>
    private void PositionVideoLoadingWindow()
    {
        if (_videoLoadingWindow is null)
            return;

        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
            return;

        var toDevice = target.TransformToDevice;
        var (x, y, width, height) = VideoAreaRectInDevicePixels(toDevice);

        var handle = new WindowInteropHelper(_videoLoadingWindow).Handle;
        if (handle != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                handle, IntPtr.Zero, x, y, width, height,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            // No window yet: the same rectangle in the DIPs WPF takes, which the
            // first Show converts and the SetWindowPos above then corrects.
            _videoLoadingWindow.Left = x / Math.Max(0.01, toDevice.M11);
            _videoLoadingWindow.Top = y / Math.Max(0.01, toDevice.M22);
            _videoLoadingWindow.Width = Math.Max(1, VideoAreaGrid.ActualWidth);
            _videoLoadingWindow.Height = Math.Max(1, VideoAreaGrid.ActualHeight);
        }

        _videoLoadingWindow.Topmost = Topmost;
    }

    private async Task StopMpvAsync()
    {
        _mpvReady = false;
        try
        {
            await _mpv.StopAsync();
        }
        catch
        {
            // Best effort.
        }
        VideoHost.DetachMpvChild();
    }

    private async Task LoadFileAndWaitAsync(string path)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fileLoadedTcs = tcs;
        _expectingFileLoad = true;
        try
        {
            await _mpv.LoadFileAsync(path, "replace");
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            if (ReferenceEquals(_fileLoadedTcs, tcs))
                _fileLoadedTcs = null;
            _expectingFileLoad = false;
        }
    }

    private async Task InstallKeyBindingsAsync()
    {
        if (!_mpvReady)
            return;

        var bindings = BuildMpvBindings();
        var assigned = new HashSet<string>(
            bindings.Select(item => item.Key), StringComparer.Ordinal);

        // Any key this app has ever claimed is neutralized first. That stops
        // mpv's built-in action from firing when a shortcut was moved away,
        // while the priority-13 bindings below replace the rest.
        var managed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in ShortcutCatalog.All)
        {
            managed.Add(ShortcutCatalog.ToMpvKey(
                ShortcutCatalog.GetKey(_settings.Shortcuts, definition.Id)));
            managed.Add(ShortcutCatalog.ToMpvKey(definition.DefaultKey));
        }

        foreach (var key in new[] { "f", "F11", "MBTN_LEFT_DBL", "WHEEL_UP", "WHEEL_DOWN" })
            managed.Add(key);

        // Remember keys claimed by earlier bindings in this session so a
        // rebind cannot resurrect mpv's built-in action on the old key.
        _managedMpvKeys.UnionWith(managed);
        foreach (var key in _managedMpvKeys)
        {
            if (!assigned.Contains(key))
                await KeybindSafeAsync(key, "ignore");
        }

        foreach (var (key, command) in bindings)
            await KeybindSafeAsync(key, command);
    }

    private List<(string Key, string Command)> BuildMpvBindings()
    {
        var bindings = new List<(string Key, string Command)>();

        void Add(string id, string command)
            => bindings.Add((ShortcutCatalog.ToMpvKey(GetShortcut(id)), command));

        Add("playPause", "cycle pause");
        Add("seekBack", "seek -10");
        Add("seekForward", "seek 10");
        Add("volumeUp", "add volume 2");
        Add("volumeDown", "add volume -2");
        Add("mute", "cycle mute");
        Add("subtitles", "cycle sub-visibility");
        Add("fullscreen", "script-message savitar-key fullscreen");
        Add("open", "script-message savitar-key open");
        for (var percent = 10; percent <= 90; percent += 10)
            Add($"seek{percent}", $"seek {percent} absolute-percent+exact");
        Add("seekStart", "seek 0 absolute+exact");
        Add("escape", "script-message savitar-key escape");

        // Aliases stay available until another action claims the same key.
        var claimed = new HashSet<string>(
            bindings.Select(item => item.Key), StringComparer.Ordinal);
        if (!claimed.Contains("f"))
            bindings.Add(("f", "script-message savitar-key fullscreen"));
        if (!claimed.Contains("F11"))
            bindings.Add(("F11", "script-message savitar-key fullscreen"));

        bindings.Add(("MBTN_LEFT_DBL", "script-message savitar-key fullscreen"));
        bindings.Add(("WHEEL_UP", "add volume 2"));
        bindings.Add(("WHEEL_DOWN", "add volume -2"));
        return bindings;
    }

    private async Task KeybindSafeAsync(string key, string command)
    {
        try
        {
            // No reply is awaited: mpv applies key binds in order and the table
            // is ~35 entries, so waiting for each one put tens of round trips
            // between "mpv started" and "file loading".
            await _mpv.SendCommandAsync("keybind", key, command);
        }
        catch
        {
            // Optional bindings must never stop playback.
        }
    }

    private async Task ObservePropertiesAsync()
    {
        string[] names =
        {
            "time-pos", "duration", "pause", "volume", "speed", "mute",
            "sub-visibility", "eof-reached", "hwdec-current", "video-params",
            "cache-buffering-state", "audio-params/channel-count"
        };

        // Sent without waiting for each reply: this runs on the playback-start
        // path and the subscriptions are one-way instructions.
        var pending = new List<Task>(names.Length);
        foreach (var name in names)
            pending.Add(_mpv.ObservePropertyNoReplyAsync(name));

        try
        {
            await Task.WhenAll(pending);
        }
        catch
        {
            // Ignore properties the running mpv build does not expose.
        }
    }

    /// <summary>
    /// libplacebo has to translate ArtCNN's six passes to DXBC before the first
    /// frame can use them, which is ~15 s on the first use and nothing after
    /// that (mpv keeps a shader cache). The compile happens inside mpv, so there
    /// is nothing to await here - instead this watches the cache directory grow
    /// and keeps a "compiling" notice up for as long as it is happening, then
    /// clears it. No stored state: if the objects are already there nothing
    /// appears.
    /// </summary>
    private void WatchShaderCompile()
    {
        if (_shaderCompileTimer is null)
            return;

        _shaderCompileCount = CountShaderObjects();
        _shaderCompileQuiet = 0;
        _shaderCompileTimer.Stop();
        if (_shaderCompileCount < 0)
            return;

        _shaderCompileTimer.Start();
    }

    private int CountShaderObjects()
    {
        try
        {
            var directory = MpvOptions.ShaderCacheDirectory;
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "shader_*").Length
                : 0;
        }
        catch
        {
            return -1;
        }
    }

    private void ShaderCompileTimer_Tick(object? sender, EventArgs e)
    {
        var count = CountShaderObjects();
        if (count < 0)
        {
            _shaderCompileTimer.Stop();
            return;
        }

        if (count > _shaderCompileCount)
        {
            _shaderCompileCount = count;
            _shaderCompileQuiet = 0;

            if (!_shaderCompileNotified)
            {
                _shaderCompileNotified = true;
                AppLog.Write("shader compile started: ArtCNN is being compiled for this size");
                Sidebar.UpscaleStatusText.Text =
                    LocalizationService.T("Compiling shaders · first use only");
                Sidebar.UpscaleStatusText.Foreground = (Brush)FindResource("TextMutedBrush");
                Sidebar.UpscaleCompileProgress.Visibility = Visibility.Visible;
            }

            return;
        }

        // ArtCNN's six passes compile one after another with gaps of a few
        // seconds, so "done" means no new object for four seconds.
        if (_shaderCompileNotified && ++_shaderCompileQuiet >= ShaderCompileQuietTicks)
        {
            _shaderCompileTimer.Stop();
            _shaderCompileNotified = false;
            AppLog.Write($"shader compile finished: {count} cache object(s)");
            Sidebar.UpscaleCompileProgress.Visibility = Visibility.Collapsed;
            UpdateUpscaleStatus(applied: true);
        }
        else if (!_shaderCompileNotified)
        {
            // Nothing compiled in the first second: the cache is already warm.
            _shaderCompileTimer.Stop();
        }
    }

    /// <summary>
    /// The render scale of the frame the shaders actually see: a frame generator
    /// renders at a fraction of the source size and lets mpv scale it up, and the
    /// chain is built while mpv is idle (before the plan is stored), so the
    /// settings say which mode is about to run.
    /// </summary>
    private double GeneratorRenderScale => (_plan ?? _pendingPlan) switch
    {
        { Mode: FrameGenerationMode.Advanced } plan => plan.RifeScale,
        { Mode: FrameGenerationMode.SvpFlow } plan => plan.SvpFlowScale,
        _ => 1.0,
    };

    /// <summary>
    /// How far this picture is being enlarged, as the ratio ArtCNN gates on:
    /// the smaller of the horizontal and vertical output-to-source ratios, since
    /// its shader needs both above 1.3. Unknown geometry reads as 1 (no upscale).
    /// </summary>
    private double OutputScaleRatio
    {
        get
        {
            if (_media is null || _media.Width <= 0 || _media.Height <= 0)
                return 1.0;

            var width = VideoAreaGrid.ActualWidth;
            var height = VideoAreaGrid.ActualHeight;
            if (width <= 0 || height <= 0)
                return 1.0;

            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            return SharpenTuning.DeliveredRatio(
                _media.Width, _media.Height, GeneratorRenderScale,
                width * scaleX, height * scaleY);
        }
    }

    /// <summary>
    /// The sharpening the chain runs with: the slider, less what the ArtCNN pass
    /// already contributes when the chain upscales (see <see cref="SharpenTuning"/>).
    /// </summary>
    private int CurrentSharpness =>
        SharpenTuning.Resolve(_settings.FsrSharpness, OutputScaleRatio);

    private async Task ApplyUpscaleAsync()
    {
        if (!_mpvReady)
        {
            UpdateUpscaleStatus();
            return;
        }

        try
        {
            // Pipeline order, which is fixed by mpv/libplacebo: deband (while
            // the planes are read, before scaling) -> ArtCNN refinement (LUMA,
            // upscaling only) -> adaptive sharpen (OUTPUT, skipped when the
            // output is smaller than the delivered frame). Nothing trails the
            // sharpen any more: the old HDR white-point trim biased a tone map
            // that measures neutral on its own, so it is gone.

            var preShaders = new List<string>();
            var hdrPlan = ResolveHdr();

            // A native HDR output carries PQ codes, where the pass's fixed gain
            // lifts near-black about three times as much as gamma does. The
            // shader therefore holds the curve at 0.2 up to 0.2 nit and reaches
            // full strength at 1 nit, which measures level with the SDR path
            // (bench/pq-sharpen.py --match-pq); the slider means the same thing
            // on both. Tone-mapped HDR on an SDR desktop is gamma, so it uses
            // the SDR program unchanged.
            var sharpness = CurrentSharpness;
            var pqSignal = _hdrContent && hdrPlan.NativeHdr;

            // Low Power Mode (or a share viewer that turned its own chain off)
            // draws with bilinear filtering and no shaders: the upscaling chain
            // is what a 4K picture spends its GPU on, and it is the first thing
            // an old PC has to give up.
            var light = LowPowerPicture;
            await _upscale.ApplyAsync(
                _mpv,
                _settings.FsrEnabled && !light,
                sharpness,
                preShaders,
                pqSignal: pqSignal,
                cheap: light);
            AppLog.Write($"upscale chain: artcnn={_settings.FsrEnabled && !light} " +
                         $"sharpness={SharpenTuning.Describe(_settings.FsrSharpness, OutputScaleRatio)} " +
                         $"pq-signal={pqSignal} passthrough={hdrPlan.Passthrough}" +
                         (light ? " light=yes" : string.Empty));
            UpdateUpscaleStatus(applied: true);
            UpdateSharpnessText();

            // Enabling the chain for a size the cache has not seen means mpv is
            // about to compile it, and the picture waits while that happens.
            if (_settings.FsrEnabled && !light)
                WatchShaderCompile();
        }
        catch (Exception ex)
        {
            Sidebar.UpscaleStatusText.Text =
                LocalizationService.Format("Upscaling unavailable: {0}", ex.Message);
        }
    }

    private async Task ApplyHdrAsync()
    {
        if (!_mpvReady)
        {
            UpdateHdrStatus();
            return;
        }

        try
        {
            var plan = ResolveHdr();
            await _hdr.ApplyAsync(_mpv, _hdrContent, plan);
            AppLog.Write($"hdr apply: content={_hdrContent} mode={_settings.HdrMode} " +
                         $"correction={plan.Correction} passthrough={plan.Passthrough} " +
                         $"peak={plan.Display.PeakNits:0} contrast={plan.Display.Contrast:0.###} " +
                         $"white={plan.Display.SdrWhiteNits:0} " +
                         $"peak-source={DisplayCapability.SourceLabel(plan.Display.PeakSource)}");
        }
        catch (Exception ex)
        {
            AppLog.Write("color apply failed: " + ex);
            Sidebar.HdrStatusText.Text =
                LocalizationService.Format("Color pipeline unavailable: {0}", ex.Message);
        }

        UpdateHdrStatus();
    }

    private async Task ApplyDebandAsync()
    {
        if (!_mpvReady)
        {
            UpdateDebandStatus();
            return;
        }

        try
        {
            // Debanding is another full-frame pass; the light share path leaves it
            // out for a PC that is already dropping frames.
            var deband = CurrentDeband;
            AppLog.Write($"deband apply: depth={_media?.BitDepth ?? 0} {deband.Describe()}");
            await _mpv.SetPropertyAsync("deband", deband.Enabled);
            if (deband.Enabled)
            {
                // Same values as the launch options in MpvClient (measured):
                // stronger reconstruction, and grain 0 so no synthetic noise is
                // added on top of the dither the renderer already applies.
                await _mpv.SetPropertyAsync("deband-iterations", deband.Iterations);
                await _mpv.SetPropertyAsync("deband-range", deband.Range);
                await _mpv.SetPropertyAsync("deband-threshold", deband.Threshold);
                await _mpv.SetPropertyAsync("deband-grain", 0);
            }
        }
        catch
        {
            // Debanding is best-effort; playback must continue.
        }

        UpdateDebandStatus();
    }

    /// <summary>
    /// The three flags the player uses, resolved once from the mode, the file
    /// and the display, so launch options, live apply and the status line can
    /// never disagree about what is actually happening.
    /// </summary>
    private HdrPlan.Result ResolveHdr()
    {
        var display = DisplayHdrService.Current();
        var capability = DisplayHdrService.ResolveCapability(
            _settings.HdrDisplay, _settings.HdrDisplayPeakNits,
            _settings.HdrDisplayBlackNits, display);
        return HdrPlan.Resolve(_settings.HdrMode, _hdrContent, display, capability);
    }

    /// <summary>
    /// The card's Stream: line, describing what the playing file carries. Empty and
    /// hidden while nothing is open, and its tags are cleared there so the next file
    /// cannot inherit them before its own frames arrive.
    /// </summary>
    private void UpdateStreamLine()
    {
        if (_media is null)
        {
            Sidebar.HdrStreamText.Text = string.Empty;
            Sidebar.HdrStreamText.Visibility = Visibility.Collapsed;
            return;
        }

        var stream = HdrCorrectionService.DescribeStream(
            _media.ColorMatrix, _media.Gamma, _media.Primaries);
        Sidebar.HdrStreamText.Text = stream.Length == 0
            ? string.Empty
            : LocalizationService.Format("Stream: {0}", stream);
        Sidebar.HdrStreamText.Visibility = stream.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateHdrStatus()
    {
        if (_sidebar is null)
            return;

        var display = DisplayHdrService.Current();
        var capability = DisplayHdrService.ResolveCapability(
            _settings.HdrDisplay, _settings.HdrDisplayPeakNits,
            _settings.HdrDisplayBlackNits, display);
        var plan = HdrPlan.Resolve(_settings.HdrMode, _hdrContent, display, capability);

        UpdateStreamLine();
        Sidebar.HdrDisplayText.Text = display.Describe();
        Sidebar.HdrPanelText.Text = display.DescribePanel();

        // SDR content has no HDR signal at all, so the card says so outright
        // instead of leaving a greyed selector to be interpreted.
        // No file open means no claim about the file: the warning appears only
        // when something is playing and it carries no HDR signal.
        Sidebar.HdrUnavailableText.Visibility = !_hdrContent && _currentFile is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Off / Passthrough is selectable on every desktop, but an SDR desktop
        // has no HDR surface to hand the signal to, so the card names what that
        // pick actually shows instead of overriding it.
        Sidebar.HdrBypassUnavailableText.Visibility = _hdrContent
            && !display.Enabled
            && _settings.HdrMode == HdrMode.Off
                ? Visibility.Visible
                : Visibility.Collapsed;

        PopulateHdrModes();

        // The capability field only has a meaning while the tone mapper runs:
        // SDR content has no HDR signal, and Off / Passthrough uses no target.
        // A lock means exactly "this field cannot be changed", so it sits on the
        // field's own label and is re-evaluated on every populate - never left
        // over from the previous file or the previous mode.
        var usesCapability = plan.Correction;
        Sidebar.HdrDisplayCombo.IsEnabled = usesCapability;
        PopulateHdrDisplayProfiles();
        Sidebar.HdrDisplayLabel.Text = LocalizationService.T(usesCapability
            ? "Display capability"
            : "Display capability 🔒");
        var manualRows = usesCapability && _settings.HdrDisplay == HdrDisplayProfile.Manual;
        Sidebar.HdrManualRow.Visibility = manualRows ? Visibility.Visible : Visibility.Collapsed;
        if (manualRows)
            UpdateManualSummary(capability);

        if (!_hdrContent)
        {
            // The warning above already says the file is SDR and what to do, so
            // this row stays empty instead of repeating it in different words.
            Sidebar.HdrStatusText.Text = string.Empty;
            return;
        }

        // The resolved peak is already printed by panel: directly above (the panel's
        // EDID pair), by the manual pair when a pair is typed, and by a tier's own
        // name in the combo; repeating it here is what pushed this line onto a second
        // one at the card's width. The floor stays because it is the one number the
        // card cannot show elsewhere, and it keeps its tag only when it is not the
        // panel's own - the HDR path's nominal 800,000:1, or a typed pair.
        var blackValue = capability.BlackNits.ToString("0.####");
        var black = double.IsPositiveInfinity(capability.Contrast)
            ? LocalizationService.T("infinite contrast")
            : capability.BlackSource == HdrCapabilitySource.Edid
                ? LocalizationService.Format("black {0}", blackValue)
                : LocalizationService.Format("black {0} ({1})", blackValue,
                    DisplayCapability.SourceLabel(capability.BlackSource));

        // Dolby Vision is named when mpv reports the stream as DV: its decoder hands
        // the renderer the RPU and libplacebo reshapes it to PQ before this map (the
        // format filter's dolbyvision flag is on by default), so the token describes
        // the signal on both output paths. It survives frame generation too - the
        // VapourSynth chain still reports colormatrix=dolbyvision.
        var dolbyVision = string.Equals(
            _media?.ColorMatrix, "dolbyvision", StringComparison.OrdinalIgnoreCase);
        var tone = dolbyVision ? "Dolby Vision" : LocalizationService.T("HDR output");

        // "Mode:" sits beside the card's Stream:, Display: and Panel: lines, so the
        // four facts read as one block instead of a sentence with no label.
        // Both passthrough branches also lose the reason the capability field is
        // locked ("capability not used"), which the lock glyph on that field and the
        // warning above already say.
        if (plan.Passthrough)
            Sidebar.HdrStatusText.Text = LocalizationService.T(plan.NativeHdr
                ? "Mode: off / passthrough · signal untouched"
                : "Mode: off / passthrough · signal not mapped");
        else if (plan.NativeHdr)
            Sidebar.HdrStatusText.Text =
                LocalizationService.Format("Mode: dynamic · {0} · {1}", tone, black);
        else
            // Names the curve, not the file's metadata: ST 2094-40 is the HDR10+
            // curve and it follows dynamic metadata when a file carries it, but a
            // plain HDR10 file has none and the old wording claimed otherwise for
            // every HDR file alike (0.60.75).
            Sidebar.HdrStatusText.Text = LocalizationService.Format("Mode: dynamic · {0} · {1}",
                dolbyVision ? tone : LocalizationService.T("HDR10+ aware"), black);
    }

    private void UpdateDebandStatus()
    {
        if (_sidebar is null)
            return;

        Sidebar.DebandStatusText.Text = LowPowerPicture
            ? LocalizationService.T("Off · Low Power Mode")
            : _settings.DebandingEnabled
                ? LocalizationService.Format("Active · {0}", CurrentDeband.Describe())
                : LocalizationService.T("Off · gradients may band");
    }

    /// <summary>
    /// Low Power Mode is the user's answer to an old PC, never the player's: it
    /// gives up the upscaling chain, debanding and frame generation, and scales
    /// with bilinear filtering. Shaders and debanding change live; a running
    /// generator is a VapourSynth filter inside the chain, so it needs a rebuild
    /// either way.
    /// </summary>
    private async void LowPowerToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        var on = Sidebar.LowPowerToggle.IsChecked == true;
        _settings.LowPowerMode = on;
        _settingsService.Save(_settings);
        UpdateLowPowerStatus();
        UpdateUpscaleStatus();
        UpdateDebandStatus();
        AppLog.Write($"low power: {(on ? "on" : "off")}");

        if (!_mpvReady)
            return;

        // Turning it on has to remove a running generator; turning it off has to
        // bring back the mode the player would otherwise use, which a suppressed
        // plan no longer reports.
        var generating = on
            ? _plan is { Mode: not FrameGenerationMode.Off }
            : _settings.SmoothMotion != FrameGenerationMode.Off;
        if (generating)
        {
            await RestartForSettingsAsync();
            return;
        }

        await ApplyDebandAsync();
        await ApplyUpscaleAsync();
    }

    private void UpdateLowPowerStatus()
    {
        if (_sidebar is null)
            return;

        Sidebar.LowPowerStatusText.Text = LocalizationService.T(LowPowerPicture
            ? "On · everything above is suspended"
            : "Off · everything above runs");

        ApplyLowPowerHolds();
    }

    /// <summary>
    /// What Low Power Mode takes away, shown as taken away: the two switches it
    /// suspends read off and the frame-generation row says Off, because none of them
    /// are running. The settings behind them are not touched, so turning Low Power
    /// Mode off brings back exactly what the user chose - and the controls stay
    /// clickable, because moving one is the user saying they want it more than the
    /// cheap picture (0.60.62).
    /// </summary>
    private void ApplyLowPowerHolds()
    {
        if (_sidebar is null)
            return;

        var low = LowPowerPicture;
        foreach (var toggle in new[] { Sidebar.UpscaleToggle, Sidebar.DebandToggle })
            UiFx.SetHeldOff(toggle, low);

        UpdateFrameGenSelectionVisuals();
    }

    /// <summary>
    /// Turning on something Low Power Mode gives up turns Low Power Mode off: the
    /// control the user just moved is the newer instruction, and a switch reading off
    /// because the mode held it down must mean "on" when it is clicked.
    ///
    /// Returns false when the cheap picture is not Low Power Mode's to give back - a
    /// share viewer whose own settings say to play the source. That flag only reaches
    /// the picture on the next join, so the caller must leave its switch reading off
    /// rather than force it on with nothing behind it (0.60.65).
    /// </summary>
    private bool LeaveLowPower(string why)
    {
        if (_settings.LowPowerMode)
        {
            _settings.LowPowerMode = false;
            _settingsService.Save(_settings);
            SetSwitchQuietly(Sidebar.LowPowerToggle, false);
            UpdateLowPowerStatus();
            // The switches come back on with their own states, so the lines under them
            // have to stop saying Low Power Mode took them (0.60.62).
            UpdateUpscaleStatus();
            UpdateDebandStatus();
            AppLog.Write($"low power: off ({why})");
        }

        if (_shareClientMode && !_settings.ShareUsePlayerSettings)
        {
            AppLog.Write($"{why}: held by this party's own picture setting");
            return false;
        }

        return true;
    }

    /// <summary>Says why a held switch stayed off, once: the remedy is in the Share
    /// card, not on this one (0.60.65).</summary>
    private void ExplainSharePictureHold() =>
        ShowStatus("This party plays the source picture · turn on Use my player's settings in Watch Party, then join again.",
            isError: true);

    /// <summary>Writes a switch's state without running the change it would raise, for
    /// code that is already applying that change (0.60.62).</summary>
    private void SetSwitchQuietly(System.Windows.Controls.Primitives.ToggleButton? toggle, bool on)
    {
        if (toggle is null || toggle.IsChecked == on)
            return;

        _suppressUiEvents = true;
        try
        {
            toggle.IsChecked = on;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateUpscaleStatus(bool applied = false)
    {
        if (_sidebar is null)
            return;

        if (LowPowerPicture)
        {
            Sidebar.UpscaleStatusText.Text =
                LocalizationService.T("Off · Low Power Mode · bilinear only");
            Sidebar.UpscaleCompileProgress.Visibility = Visibility.Collapsed;
            return;
        }

        if (!_settings.FsrEnabled)
        {
            Sidebar.UpscaleStatusText.Text = LocalizationService.T("Off · Lanczos scaling");
            Sidebar.UpscaleCompileProgress.Visibility = Visibility.Collapsed;
            return;
        }

        var sharpness = CurrentSharpness;
        if (sharpness <= 0)
        {
            Sidebar.UpscaleStatusText.Text =
                LocalizationService.T("Active · sharpening bypassed (0)");
            return;
        }

        // A native HDR output runs the PQ program, whose curve is scaled by the
        // pixel's luminance so that the slider means the same thing it does on
        // the SDR path. The status says so instead of calling the signal a
        // compromise.
        var pqSignal = _hdrContent && ResolveHdr().NativeHdr;
        var curveHeight = UpscaleShaderService
            .SharpnessPercentToCurveHeight(sharpness)
            .ToString("0.##", CultureInfo.InvariantCulture);
        var suffix = (pqSignal ? LocalizationService.T(" · PQ-matched") : string.Empty)
            + (sharpness != _settings.FsrSharpness
                ? LocalizationService.Format(" · {0} of {1}, upscaled",
                    sharpness, _settings.FsrSharpness)
                : string.Empty);
        // The card's own subtitle already names ArtCNN and the sharpening pass,
        // so the status is the state only: the curve actually in the shader, or
        // that nothing has been drawn yet.
        Sidebar.UpscaleStatusText.Text = applied
            ? LocalizationService.Format("Active · curve {0}{1}", curveHeight, suffix)
            : LocalizationService.Format("Active · applies when a file opens{0}", suffix);
    }

    /// <summary>
    /// Measures this machine's picture lead for one mode the first time that mode
    /// plays, so the audio compensation comes from what this card and this
    /// generator actually do rather than from a figure measured elsewhere.
    ///
    /// Two captures of the same film window: one with frames generated, one with
    /// generation off. Both record (audio position, picture brightness) pairs, so
    /// the shift that lines their brightness changes up is how far the generated
    /// picture runs ahead of the sound. The result is stored per mode and used
    /// from then on, including by the sync report that guards playback.
    /// </summary>
    private async Task CalibratePictureLeadAsync(FrameGenerationMode mode, int generation)
    {
        if (Interlocked.CompareExchange(ref _calibrating, 1, 0) != 0)
            return;

        var label = mode.ToString();
        try
        {
            if (_currentFile is null || _settings.PictureLeadByMode.ContainsKey(label))
                return;

            // The first seconds after a start are the filter filling its queues;
            // the lead is only steady once that has finished.
            await Task.Delay(TimeSpan.FromSeconds(4));
            if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
                return;

            var position = await GetDoubleSafeAsync("time-pos");
            if (position is null)
                return;

            AppLog.Write($"sync calibration: measuring {label} at {position:0.###}s");
            ShowStatus($"Measuring {label} lip-sync…");

            var generated = await PictureLeadCalibration.RecordAsync(
                VideoHost.MpvHandle,
                () => GetDoubleSafeAsync("audio-pts"),
                TimeSpan.FromSeconds(6),
                CancellationToken.None);

            if (!_mpvReady || generation != Volatile.Read(ref _playbackGeneration))
                return;

            // The reference pass: the same film window with nothing generated.
            if (!await RestartAtAsync(position.Value, FrameGenerationMode.Off, generation))
                return;

            var reference = await PictureLeadCalibration.RecordAsync(
                VideoHost.MpvHandle,
                () => GetDoubleSafeAsync("audio-pts"),
                TimeSpan.FromSeconds(6),
                CancellationToken.None);

            if (generated.Count > 0 && reference.Count > 0)
            {
                AppLog.Write(
                    $"sync calibration: {label} capture {generated.Count}/{reference.Count} samples " +
                    $"· pts {generated[0].AudioPts:0.###}→{generated[^1].AudioPts:0.###} vs " +
                    $"{reference[0].AudioPts:0.###}→{reference[^1].AudioPts:0.###} " +
                    $"· luma {generated.Min(s => s.Luma):0.0}–{generated.Max(s => s.Luma):0.0} vs " +
                    $"{reference.Min(s => s.Luma):0.0}–{reference.Max(s => s.Luma):0.0}");
            }

            var measured = PictureLeadCalibration.Measure(generated, reference);
            if (!measured.Found)
            {
                AppLog.Write(
                    $"sync calibration: {label} could not be matched " +
                    $"({measured.GeneratedSamples} vs {measured.ReferenceSamples} samples, " +
                    $"best r={measured.Correlation:0.00} at {measured.LagSeconds * 1000:0}ms) · " +
                    $"keeping {FrameGenerationPlanner.GeneratedPictureLeadSeconds * 1000:0} ms");
                await RestartAtAsync(position.Value, mode, generation);
                return;
            }

            var previous = PictureLeadFor(mode);
            var lead = Math.Clamp(
                previous + measured.LagSeconds,
                0.02,
                PictureLeadCalibration.MaxLeadSeconds);

            _settings.PictureLeadByMode[label] = Math.Round(lead, 3);
            _settingsService.Save(_settings);

            AppLog.Write(
                $"sync calibration: {label} lead {previous * 1000:0}ms → {lead * 1000:0}ms " +
                $"(lag {measured.LagSeconds * 1000:+0;-0}ms, r={measured.Correlation:0.00}, " +
                $"{measured.GeneratedSamples} vs {measured.ReferenceSamples} samples)");

            await RestartAtAsync(position.Value, mode, generation);
            ShowStatus($"{label} lip-sync measured: {lead * 1000:0} ms");
        }
        catch (Exception ex)
        {
            AppLog.Write($"sync calibration: {label} failed · {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _calibrating, 0);
        }
    }

    /// <summary>
    /// Restarts the current file at one position in a given mode, unless playback
    /// has already moved on, and takes the same lifecycle lock a settings change
    /// does so the two cannot restart mpv on top of each other.
    /// </summary>
    private async Task<bool> RestartAtAsync(
        double position,
        FrameGenerationMode mode,
        int generation)
    {
        var file = _currentFile;
        if (file is null || generation != Volatile.Read(ref _playbackGeneration))
            return false;

        AppLog.Write($"restart at {position:0.###}s mode={mode}");
        await _lifecycleLock.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _playbackGeneration))
                return false;

            var plan = CreatePlan(_sourceFps, mode);
            _isBusy = true;
            await StopMpvAsync();
            _displayModes.RestoreAll();
            await StartPlaybackAsync(file, plan, position, paused: false);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"sync calibration: restart failed · {ex.Message}");
            return false;
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    private FrameGenerationPlan CreatePlan(
        double sourceFps,
        FrameGenerationMode? modeOverride = null)
    {
        var mode = modeOverride ?? _settings.SmoothMotion;
        var currentRefresh = _displayModes.GetCurrent(GetDeviceName())?.RefreshHz ?? 60;

        // Never change the desktop display mode. Presentation is snapped to an
        // even divisor of the current refresh, so the result works on both
        // fixed-refresh and VRR displays without asking VRR to follow an
        // arbitrary rate.
        return FrameGenerationPlanner.Create(
            sourceFps,
            currentRefresh,
            mode,
            RifeFrameGenerator.IsAvailable() || ResolveFrameEngine().IsTorch,
            _media?.Width ?? 0,
            _media?.Height ?? 0,
            _settings.RifeScale,
            _settings.RifeRatePreset,
            SvpFlowFrameGenerator.IsAvailable(),
            _settings.SvpFlowUseGpu,
            _settings.SvpFlowScale,
            _settings.SvpFlowRatePreset);
    }

    private string GetDeviceName()
        => _mainHwnd != IntPtr.Zero ? DisplayModeService.GetDeviceName(_mainHwnd) : @"\\.\DISPLAY1";

    private void ToggleFullscreen()
    {
        // Fullscreen re-arranges the window the tour is pointing at; the guide
        // stands down rather than chasing its targets.
        _tour?.Skip();

        if (_isFullscreen)
            ExitFullscreen();
        else
            EnterFullscreen();
    }

    private async void EnterFullscreen()
    {
        if (_isFullscreen || _fullscreenTransitionActive)
            return;

        _fullscreenTransitionActive = true;
        await BeginFullscreenTransitionAsync();

        // Fullscreen gives the small window back even when it was entered from
        // a maximized one: a maximized window's rect is the work area, so the
        // restore used to come back maximized. Normalize first - before the
        // fullscreen flag is set, so Window_StateChanged does not apply the
        // fullscreen bounds over the rect about to be saved.
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;

        _isFullscreen = true;
        _savedTopmost = Topmost;

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeMethods.GetWindowRect(hwnd, out _savedWindowRect);

        if (SidebarPopup.IsOpen)
            SidebarPopup.IsOpen = false;
        SubtitlePopup.IsOpen = false;
        VideoMenuPopup.IsOpen = false;
        SpeedFanPopup.IsOpen = false;

        TitleBar.Visibility = Visibility.Collapsed;
        TitleBarRow.Height = new GridLength(0);
        AttachControlsToFullscreenBar();
        ControlsRow.Height = new GridLength(0);
        VideoAreaGrid.Margin = new Thickness(0);
        VideoFrame.CornerRadius = new CornerRadius(0);
        VideoFrame.BorderThickness = new Thickness(0);
        RootBorder.BorderThickness = new Thickness(0);
        Chrome.ResizeBorderThickness = new Thickness(0);
        UpdateVideoEdgeInset();
        SetWindowCorner(fullscreen: true);

        // Fullscreen is a geometry, not a stack: the window must not pin itself
        // above other applications, or the user cannot switch away at all.
        // Placed, laid out and settled in one pass: the bars and the reveal timer
        // are sized from the window's own width, so they are laid out at the size
        // the window ends up with (2026-11-27).
        EnterFullscreenSettled();

        // The custom bottom bar replaces mpv's on-screen controls.
        _ = SendOscVisibilityAsync("never");
        _ = SendShowTextAsync("Esc exits fullscreen", 3200);
    }

    /// <summary>
    /// Places the window on its monitor, lays the fullscreen chrome out at that
    /// size, settles the content into it, and only then finishes the transition -
    /// the finish is what shows mpv's child and restarts playback, so it has to
    /// follow the new geometry (2026-11-27).
    /// </summary>
    private async void EnterFullscreenSettled()
    {
        ApplyFullscreenBounds();
        UpdateFullscreenChromeLayout();
        ResetFullscreenBars();
        _fullscreenChromeTimer.Start();

        // The finish reveals the child, so it waits for the settle: a picture
        // shown mid-fade is a picture no transform can reach (2026-11-27).
        await UiFx.WindowStateSettle(this, SettlingFlyout);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FinishFullscreenTransition));
    }

    private void ApplyFullscreenBounds()
    {
        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return;

        // Place the window through WPF's own geometry, not a raw SetWindowPos.
        // Resizing the HWND behind WPF's back left the render surface and the
        // hosted video window on the old size: the compositor then showed the
        // last frame stretched across the new window, which is exactly the
        // frozen, distorted fullscreen picture this replaces. WindowStyle=None
        // means the window rect is the client rect, so the monitor's pixels map
        // one-to-one through the current DPI.
        // Use the target monitor's DPI for the very first size, so the window
        // lands at the right size in one pass instead of being corrected (and
        // visibly re-stretched) by the deferred Loaded pass below.
        var (scaleX, scaleY) = MonitorScale(monitor);

        Left = info.rcMonitor.Left / scaleX;
        Top = info.rcMonitor.Top / scaleY;
        Width = info.rcMonitor.Width / scaleX;
        Height = info.rcMonitor.Height / scaleY;

        // Lay out synchronously so the video host (and mpv child) follow the
        // new size in the same pass instead of one frame later.
        UpdateLayout();
        VideoHost.ResizeMpvChild();

        // The monitor can live on another DPI (a 4K OLED beside a 1080p
        // screen), so re-apply once WPF has seen the new size and DPI.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var now = VisualTreeHelper.GetDpi(this);
            var sx = now.DpiScaleX > 0 ? now.DpiScaleX : 1.0;
            var sy = now.DpiScaleY > 0 ? now.DpiScaleY : 1.0;
            if (Math.Abs(Left - info.rcMonitor.Left / sx) > 0.5 ||
                Math.Abs(Top - info.rcMonitor.Top / sy) > 0.5 ||
                Math.Abs(Width - info.rcMonitor.Width / sx) > 0.5 ||
                Math.Abs(Height - info.rcMonitor.Height / sy) > 0.5)
            {
                Left = info.rcMonitor.Left / sx;
                Top = info.rcMonitor.Top / sy;
                Width = info.rcMonitor.Width / sx;
                Height = info.rcMonitor.Height / sy;
            }

            UpdateLayout();
            VideoHost.ResizeMpvChild();
        }));
    }

    private void UpdateFullscreenChromeLayout()
    {
        // The open sidebar spawns inside the video area, in the slot between the
        // top and bottom bars - the same slot it has in maximised mode - instead
        // of pushing either bar aside. The bars are overlays sized to the video
        // area, so the flyout simply inboards into that slot and the bars keep
        // their full width; no overlap with the bar's own tabs is possible because
        // the flyout starts below the top bar and ends above the bottom one.
        // The window's width, not the picture's: the picture is inset by the
        // flyout's column while the sidebar is open, and the bars belong to the
        // window (0.60.34).
        var width = Math.Max(0, MainGrid.ActualWidth);

        FullscreenTopBarPopup.HorizontalOffset = 0;
        FullscreenTopBar.Width = width;
        FullscreenTopBar.Height = FullscreenTopBarHeight;

        FullscreenBottomBarChrome.Width = width;
        var bottomHeight = GetFullscreenBottomBarHeight();
        FullscreenBottomBarPopup.HorizontalOffset = 0;
        FullscreenBottomBarPopup.VerticalOffset =
            Math.Max(0, VideoAreaGrid.ActualHeight - bottomHeight);

        if (_isFullscreen)
            SetSidebarHeight();
    }

    /// <summary>Sizes the sidebar flyout: the video area in normal mode, or the
    /// video area minus the fullscreen top/bottom bars while fullscreen, so the
    /// flyout spawns between the bars rather than covering or displacing them.</summary>
    /// <summary>
    /// Lays the picture out beside the flyout while it is open, over a backdrop
    /// the window itself paints.
    ///
    /// Nothing is under the column any more, so no popup surface can leak the
    /// film through the way it did in the 2026-11-25 stress round, and the
    /// picture's left edge is the flyout's right edge instead of sitting inside
    /// the window's. Closing restores the full-width picture.
    /// </summary>
    private void ApplySidebarColumn(bool open)
        => ApplySidebarColumnWidth(open ? SidebarView.ColumnWidth : 0);

    /// <summary>
    /// Puts the column's width, the backdrop painted behind the flyout and the
    /// picture's left inset at one number, and slides the flyout so its right edge
    /// is the column's edge at every step.
    ///
    /// The film follows by itself: mpv refits on every child resize, and the fit is
    /// measured rather than assumed - 16:9 fits, it never crops, so from 0 to
    /// 283.3 DIP the film keeps its width and slides right at half the column's
    /// speed, and past that it narrows and gains letterbox
    /// (<c>docs/benchmarks/2026-11-26-sidebar-push-geometry.md</c>). Driving this
    /// one number is therefore the whole push (0.60.47).
    /// </summary>
    private void ApplySidebarColumnWidth(double width)
    {
        width = Math.Clamp(width, 0, SidebarView.ColumnWidth);
        _sidebarColumn = width;
        SidebarBackdrop.Width = width;
        SidebarBackdrop.Visibility = width > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        VideoAreaGrid.Margin = new Thickness(width, 0, 0, 0);

        // The panel is revealed by clipping it to the column, not by sliding its
        // window: a popup positioned at a negative offset is still drawn whole
        // (Windows clamps it), so a sliding window put the full 320 DIP of panel
        // over the film from the first frame and the picture only *looked* like it
        // jumped to its place. Clipped, the drawer arrives from the left edge at
        // the column's speed and the film slides out from behind its right edge
        // (0.60.47).
        SidebarPopup.HorizontalOffset = 0;
        if (width >= SidebarView.ColumnWidth - 0.5)
        {
            Sidebar.Root.Clip = null;
        }
        else
        {
            var height = Sidebar.Root.Height > 1 ? Sidebar.Root.Height : Sidebar.Root.ActualHeight;
            Sidebar.Root.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, width), Math.Max(1, height)));
        }
    }

    /// <summary>Builds (or closes) the column along the one motion curve, from
    /// wherever it currently is - so a reopen mid-close reverses instead of
    /// jumping back to zero.</summary>
    private void AnimateSidebarColumn(bool open, Action? done = null)
    {
        _sidebarRamp?.Dispose();

        // Fullscreen owns the geometry outright (margin 0, no column): the panel
        // opens over the picture rather than pushing it, so the column stays at
        // zero and only the clip is cleared.
        //
        // It used to call ApplySidebarColumn(false) here, which clips the panel to
        // the column - zero wide - so the toggle opened the flyout and drew
        // nothing of it, and the close path closed the popup in the same breath. In
        // fullscreen the sidebar simply never appeared (2026-11-26).
        if (_isFullscreen)
        {
            ApplySidebarColumnWidth(0);
            Sidebar.Root.Clip = null;
            done?.Invoke();
            return;
        }

        // Pacing of the push itself, not of the panel: the film moves by mpv
        // refitting its child on every step, so the gaps between steps are what
        // "choppy" actually means here. Logged for both paths so a close from the
        // picture can be held against the close from the button instead of
        // described (2026-11-27).
        _sidebarTraceClock = Stopwatch.StartNew();
        _sidebarTraceSteps = 0;
        _sidebarTraceLongGaps = 0;
        _sidebarTraceWorstGap = 0;
        _sidebarTraceLastStepAt = 0;
        _sidebarTraceWriteTotal = 0;
        _sidebarTraceWriteWorst = 0;
        VideoHost.ResetResizeTrace();
        AppLog.Write(
            $"sidebar column: ramp {(open ? "open" : "close")} from {_sidebarColumn:F0} to " +
            $"{(open ? SidebarView.ColumnWidth : 0):F0} ({(open ? 220 : 180)} ms, {SidebarStepMs} ms steps)");

        _sidebarRamp = UiFx.Ramp(
            _sidebarColumn,
            open ? SidebarView.ColumnWidth : 0,
            open ? 220 : 180,
            width =>
            {
                var now = _sidebarTraceClock.Elapsed.TotalMilliseconds;
                if (_sidebarTraceSteps > 0)
                {
                    var gap = now - _sidebarTraceLastStepAt;
                    _sidebarTraceWorstGap = Math.Max(_sidebarTraceWorstGap, gap);
                    if (gap > 20)
                        _sidebarTraceLongGaps++;
                }

                _sidebarTraceLastStepAt = now;
                _sidebarTraceSteps++;

                var write = Stopwatch.StartNew();
                ApplySidebarColumnWidth(width);
                var writeMs = write.Elapsed.TotalMilliseconds;
                _sidebarTraceWriteTotal += writeMs;
                _sidebarTraceWriteWorst = Math.Max(_sidebarTraceWriteWorst, writeMs);
            },
            () =>
            {
                ApplySidebarColumn(open);
                _sidebarRamp = null;
                ReportSidebarRamp();
                done?.Invoke();
            },
            SidebarStepMs);
    }

    /// <summary>
    /// One push's pacing and its split: the column writes themselves, the
    /// cross-process refits they caused in mpv's window, and what is left - layout,
    /// render and present (2026-11-27).
    /// </summary>
    private void ReportSidebarRamp()
    {
        var elapsed = _sidebarTraceClock.Elapsed.TotalMilliseconds;
        var steps = Math.Max(1, _sidebarTraceSteps);
        var refit = VideoHost.ResizeTotalMs;
        var residual = Math.Max(0, elapsed - _sidebarTraceWriteTotal - refit);
        AppLog.Write(
            $"sidebar column: ramp done in {elapsed:0} ms, {_sidebarTraceSteps} steps, " +
            $"gaps >20 ms {_sidebarTraceLongGaps}, worst {_sidebarTraceWorstGap:0} ms · " +
            $"writes {_sidebarTraceWriteTotal / steps:0.0} ms/step (worst {_sidebarTraceWriteWorst:0.0}) · " +
            $"mpv refit {refit:0.0} ms in {VideoHost.ResizeCalls} calls " +
            $"(worst {VideoHost.ResizeWorstMs:0.0}) · rest {residual / steps:0.0} ms/step");
    }

    /// <summary>Close with the same push running backwards, the flyout leaving
    /// before the window is told it is shut (0.60.47).</summary>
    private void CloseSidebarAnimated()
    {
        if (!SidebarPopup.IsOpen)
            return;

        AnimateSidebarColumn(false, () => SidebarPopup.IsOpen = false);
    }

    private void SetSidebarHeight()
    {
        var area = _isFullscreen
            ? Math.Max(0, VideoAreaGrid.ActualHeight)
            : Math.Max(0, MainGrid.ActualHeight);
        var topInset = _isFullscreen ? FullscreenTopBarHeight : 0;
        var bottomInset = _isFullscreen ? GetFullscreenBottomBarHeight() : 0;
        Sidebar.Root.Height = Math.Max(200, Math.Max(0, area - topInset - bottomInset));
        SidebarPopup.VerticalOffset = topInset;
    }

    /// <summary>Drops a popup's topmost HWND flag so an open flyout cannot float
    /// above other applications; must run while the popup is open.</summary>
    private void SetPopupNotTopmost(FrameworkElement child)
    {
        if (PresentationSource.FromVisual(child) is not HwndSource source
            || source.Handle == IntPtr.Zero)
            return;

        NativeMethods.SetWindowPos(source.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private double GetFullscreenBottomBarHeight()
    {
        var height = FullscreenBottomBarChrome.ActualHeight;
        if (height > 1)
            return height;

        var width = Math.Max(1, VideoAreaGrid.ActualWidth);
        FullscreenBottomBarChrome.Measure(new Size(width, double.PositiveInfinity));
        height = FullscreenBottomBarChrome.DesiredSize.Height;
        return height > 1 ? height : 72;
    }

    /// <summary>
    /// One drag's pacing: how many value changes arrived, the worst gap between two
    /// of them, and the worst time one took to handle. Reported when the drag ends,
    /// so a drag can be read from the log instead of described (2026-11-27).
    /// </summary>
    private sealed class DragTrace(string name)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _lastAt = -1;
        private int _steps;
        private double _worstGap;
        private double _worstWork;
        private double _totalWork;

        public void Step(double workMs)
        {
            var now = _clock.Elapsed.TotalMilliseconds;
            if (_lastAt >= 0)
                _worstGap = Math.Max(_worstGap, now - _lastAt);
            _lastAt = now;
            _steps++;
            _totalWork += workMs;
            _worstWork = Math.Max(_worstWork, workMs);
        }

        public void Report()
        {
            if (_steps == 0)
                return;

            AppLog.Write(
                $"{name}: {_steps} steps, worst gap {_worstGap:0} ms, work avg " +
                $"{_totalWork / _steps:0.#} ms, worst {_worstWork:0.#} ms");

            _steps = 0;
            _worstGap = 0;
            _worstWork = 0;
            _totalWork = 0;
            _lastAt = -1;
            _clock.Restart();
        }
    }

    /// <summary>One fullscreen bar's motion: where it stands between hidden and
    /// seated, and the ramp moving it.</summary>
    private sealed class FullscreenBar
    {
        public FullscreenBar(Popup popup, FrameworkElement element, TranslateTransform slide, bool fromTop)
        {
            Popup = popup;
            Element = element;
            Slide = slide;
            FromTop = fromTop;
        }

        public Popup Popup { get; }
        public FrameworkElement Element { get; }
        public TranslateTransform Slide { get; }

        /// <summary>True for the top bar: it leaves upwards, the bottom bar down.</summary>
        public bool FromTop { get; }

        public bool Shown { get; set; }
        public double Travel { get; set; }
        public IDisposable? Ramp { get; set; }
    }

    /// <summary>
    /// Slides one fullscreen bar onto the picture, or off it, on the same
    /// <see cref="UiFx.Ramp"/> the sidebar push runs - from wherever the bar
    /// currently is, so a bar caught mid-leave turns around instead of jumping
    /// back to its edge (0.60.48).
    ///
    /// One number is both the travel and the fade: a full bar-height away is zero
    /// opacity, seated is opaque, so the two cannot disagree. The travel reads as
    /// arriving from outside because the popup's own window edge clips the bar on
    /// the way, and in fullscreen that edge is the screen's - a top bar has
    /// nothing above the screen to slide out of, so the clip is what sells it.
    ///
    /// The popup is not closed until the ramp lands, on either side: it is the
    /// window the bar is drawn in, so closing it first would blink the bar out
    /// instead of letting it leave.
    /// </summary>
    private void SetFullscreenBarShown(FullscreenBar bar, bool show)
    {
        if (show == bar.Shown)
            return;

        bar.Shown = show;
        var away = bar.FromTop ? -FullscreenTopBarHeight : GetFullscreenBottomBarHeight();
        var span = Math.Abs(away) > 1 ? Math.Abs(away) : 1;

        void Apply(double value)
        {
            bar.Travel = value;
            bar.Slide.Y = value;
            bar.Element.Opacity = Math.Clamp(1 - Math.Abs(value) / span, 0, 1);
        }

        void StartRamp()
        {
            bar.Ramp?.Dispose();
            bar.Ramp = UiFx.Ramp(
                bar.Travel,
                show ? 0 : away,
                show ? FullscreenBarRevealMs : FullscreenBarHideMs,
                Apply,
                () =>
                {
                    bar.Ramp = null;
                    if (!show)
                        bar.Popup.IsOpen = false;
                });
        }

        if (!show || bar.Popup.IsOpen)
        {
            StartRamp();
            return;
        }

        // A popup window's position is decided while it opens, and WPF nudges it
        // to keep the child inside the monitor. Opened with the bar already one
        // height outside its edge, the *popup* moved inward by that height instead
        // of the bar arriving - and the bar then seated a bar-height inside the
        // screen edge (measured 2026-11-26, both bars). So it opens seated and
        // transparent, and the travel starts once the popup has been placed.
        bar.Travel = 0;
        Apply(0);
        bar.Element.Opacity = 0;
        bar.Popup.IsOpen = true;
        SetPopupNotTopmost(bar.Element);

        _ = bar.Element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // A bar that was hidden again before this ran is already ramping out
            // from its seat; it must not be thrown back to the edge first.
            if (!bar.Shown || !bar.Popup.IsOpen)
                return;

            bar.Travel = away;
            Apply(away);
            StartRamp();
        }));
    }

    /// <summary>Puts a bar away with no travel. The paths that use this are
    /// re-laying-out the window, so a slide would be seen over geometry that is
    /// about to change.</summary>
    private void ResetFullscreenBar(FullscreenBar bar)
    {
        bar.Ramp?.Dispose();
        bar.Ramp = null;
        bar.Shown = false;
        bar.Travel = 0;
        bar.Slide.Y = 0;
        bar.Element.Opacity = 1;
        bar.Popup.IsOpen = false;
    }

    private void ResetFullscreenBars()
    {
        ResetFullscreenBar(_fullscreenTopBar);
        ResetFullscreenBar(_fullscreenBottomBar);
    }

    /// <summary>The controls bar belongs to video only. Photo mode hides it
    /// whether it is docked under the video or reparented into the fullscreen
    /// bottom bar: the reparenting used to force it visible, so exiting
    /// fullscreen on a photo left the video's transport under the picture.</summary>
    private void ApplyControlsBarVisibility()
        => ControlsBar.Visibility = _photoMode ? Visibility.Collapsed : Visibility.Visible;

    private void AttachControlsToFullscreenBar()
    {
        if (ReferenceEquals(FullscreenBottomBarHost.Content, ControlsBar))
            return;

        if (ControlsBar.Parent is Panel parent)
            parent.Children.Remove(ControlsBar);

        FullscreenBottomBarHost.Content = ControlsBar;
        ApplyControlsBarVisibility();
    }

    private void DetachControlsFromFullscreenBar()
    {
        if (!ReferenceEquals(FullscreenBottomBarHost.Content, ControlsBar))
            return;

        FullscreenBottomBarHost.Content = null;
        if (ControlsBar.Parent is Panel parent)
            parent.Children.Remove(ControlsBar);

        RootGrid.Children.Add(ControlsBar);
        Grid.SetRow(ControlsBar, 2);
        ApplyControlsBarVisibility();
        ControlsRow.Height = GridLength.Auto;
    }

    private async void ExitFullscreen()
    {
        if (!_isFullscreen || _fullscreenTransitionActive)
            return;

        _fullscreenTransitionActive = true;
        await BeginFullscreenTransitionAsync();

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;

        TearDownFullscreenChrome();

        // Same rule as entering: the restore goes through WPF's geometry so the
        // render surface and the video host resize with the window instead of
        // being left behind by a raw SetWindowPos on the HWND, and the content
        // settles into the smaller window the same way (2026-11-27).
        if (hwnd != IntPtr.Zero && _savedWindowRect.Width > 0 && _savedWindowRect.Height > 0)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            Topmost = _savedTopmost;
            Left = _savedWindowRect.Left / scaleX;
            Top = _savedWindowRect.Top / scaleY;
            Width = _savedWindowRect.Width / scaleX;
            Height = _savedWindowRect.Height / scaleY;
            UpdateLayout();
            VideoHost.ResizeMpvChild();
            var settle = UiFx.WindowStateSettle(this, SettlingFlyout);

            // Scheduled after the settle, not beside it: the finish shows mpv's
            // child, which the fade cannot reach (2026-11-27).
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(async () =>
            {
                await settle;
                FinishFullscreenTransition();
            }));
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FinishFullscreenTransition));
        }
    }

    // Ends the fullscreen chrome - bars, reveal timer, topmost, in-window
    // layout - without moving the window; the caller places it. Shared by
    // ExitFullscreen (restores the saved rect) and the top-bar drag (places
    // the window under the pointer instead).
    private void TearDownFullscreenChrome()
    {
        // The fan hangs off a chip that is about to move back into the window.
        SpeedFanPopup.IsOpen = false;

        var teardownClock = Stopwatch.StartNew();
        _isFullscreen = false;
        _fullscreenChromeTimer.Stop();
        AppLog.Write("chrome: teardown (closing bar popups)");
        ResetFullscreenBars();

        Topmost = _savedTopmost;

        TitleBar.Visibility = Visibility.Visible;
        TitleBarRow.Height = new GridLength(36);
        DetachControlsFromFullscreenBar();
        VideoAreaGrid.Margin = new Thickness(0);
        VideoFrame.CornerRadius = new CornerRadius(0);
        VideoFrame.BorderThickness = new Thickness(0);
        RootBorder.BorderThickness = new Thickness(0);
        Chrome.ResizeBorderThickness = new Thickness(6);
        UpdateVideoEdgeInset();
        SetWindowCorner(fullscreen: false);

        _ = SendOscVisibilityAsync("never");
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var mpvClock = Stopwatch.StartNew();
            VideoHost.ResizeMpvChild();
            AppLog.Write($"chrome: deferred mpv resize took {mpvClock.ElapsedMilliseconds}ms");
        }));
        UpdateSidebarToggleVisual();
        AppLog.Write($"chrome: teardown sync took {teardownClock.ElapsedMilliseconds}ms");
    }

    private void FullscreenChromeTimer_Tick(object? sender, EventArgs e) => UpdateFullscreenChrome();

    /// <summary>
    /// Decides each fullscreen bar from where the pointer is, and starts the
    /// reveal the moment it arrives. Two callers: the chrome poll (which is what
    /// sees the pointer over mpv's window) and <see cref="Window_MouseMove"/>, so a
    /// move WPF does deliver costs no poll interval at all (0.60.51).
    /// </summary>
    private void UpdateFullscreenChrome()
    {
        if (!_isFullscreen)
        {
            _fullscreenChromeTimer.Stop();
            ResetFullscreenBars();
            return;
        }

        var now = DateTime.UtcNow;
        UpdateFullscreenBar(
            _fullscreenTopBar,
            IsCursorAtFullscreenTop() || FullscreenTopBar.IsMouseOver,
            ref _topBarAwaySince,
            now);

        // Photo mode has no controls bar, so there is nothing to reveal at the
        // bottom of a fullscreen still: an empty dark strip would just sit on
        // the picture.
        //
        // The speed fan stays open while the bottom bar does, because the fan is
        // anchored to a chip inside that bar: hiding the bar takes the chip out
        // of the tree, and the popup goes with it. Reaching a speed means
        // leaving the bar, so without this the fan closed exactly as the pointer
        // approached it. The bar is held only while the fan is open; closing the
        // fan (a chip, or a click elsewhere) lets the bar hide again.
        UpdateFullscreenBar(
            _fullscreenBottomBar,
            !_photoMode && (SpeedFanPopup.IsOpen ||
                            IsCursorAtFullscreenBottom() ||
                            FullscreenBottomBarChrome.IsMouseOver ||
                            FullscreenBottomBarHost.IsMouseOver),
            ref _bottomBarAwaySince,
            now);
    }

    /// <summary>
    /// Reveals at once and hides only after the pointer has been away for the
    /// grace period, so the fast poll cannot flicker a bar the pointer is merely
    /// crossing.
    /// </summary>
    private void UpdateFullscreenBar(FullscreenBar bar, bool wanted, ref DateTime awaySince, DateTime now)
    {
        if (wanted)
        {
            awaySince = DateTime.MinValue;
            if (!bar.Shown)
            {
                UpdateFullscreenChromeLayout();
                SetFullscreenBarShown(bar, true);
            }

            return;
        }

        if (!bar.Shown)
        {
            awaySince = DateTime.MinValue;
            return;
        }

        if (awaySince == DateTime.MinValue)
        {
            awaySince = now;
            return;
        }

        if (now - awaySince < FullscreenChromeHideDelay)
            return;

        awaySince = DateTime.MinValue;
        SetFullscreenBarShown(bar, false);
    }

    private bool IsCursorAtFullscreenTop()
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
            return false;

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
            return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        var revealHeight = (FullscreenTopBarHeight * dpi.DpiScaleY) + 14;

        // Use the monitor edge, not the window rect: a snapped window can sit a
        // pixel or two off the physical edge, and the pointer at y=0 must still
        // reveal the bar (and so the exit button).
        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return cursor.X >= info.rcMonitor.Left &&
                   cursor.X <= info.rcMonitor.Right &&
                   cursor.Y >= info.rcMonitor.Top - 2 &&
                   cursor.Y <= info.rcMonitor.Top + revealHeight;
        }

        return cursor.X >= rect.Left &&
               cursor.X <= rect.Right &&
               cursor.Y >= rect.Top - 2 &&
               cursor.Y <= rect.Top + revealHeight;
    }

    private bool IsCursorAtFullscreenBottom()
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
            return false;

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
            return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        var revealHeight = (GetFullscreenBottomBarHeight() * dpi.DpiScaleY) + 14;
        return cursor.X >= rect.Left &&
               cursor.X <= rect.Right &&
               cursor.Y >= rect.Bottom - revealHeight &&
               cursor.Y <= rect.Bottom + 2;
    }

    private async Task SendShowTextAsync(string text, int durationMs)
    {
        if (!_mpvReady)
            return;

        try
        {
            await _mpv.CommandAsync("show-text", text, durationMs);
        }
        catch
        {
            // The OSD is optional.
        }
    }

    private async Task SendOscVisibilityAsync(string mode)
    {
        if (!_mpvReady)
            return;

        try
        {
            await _mpv.CommandAsync("script-message", "osc-visibility", mode, "silent");
        }
        catch
        {
            // OSC is optional.
        }
    }

    private void ApplySettingsToUi()
    {
        _suppressUiEvents = true;
        try
        {
            VolumeSlider.Value = Math.Clamp(_settings.Volume, 0, 150);
            UpdateVolumeReadout();
            UpdateSpeedButtonText();
            SidebarPopup.IsOpen = false;
            UpdateSidebarToggleVisual();
            UpdatePlaybackUi();

            // The cards below apply their own copy when CreateSidebar builds
            // them; writing into a tree nobody can see yet only forces it to be
            // parsed before the window appears.
            if (_sidebar is null)
                return;

            Sidebar.UpscaleToggle.IsChecked = _settings.FsrEnabled;
            Sidebar.SharpnessSlider.Value = Math.Clamp(_settings.FsrSharpness, 0, 100);
            SyncHdrModeUi();
            SyncHdrDisplayUi();
            Sidebar.AudioDelaySlider.Value = _settings.AudioDelayMs;
            Sidebar.AudioDelayValueText.Text =
                LocalizationService.Format("{0} ms", _settings.AudioDelayMs);
            Sidebar.BitstreamToggle.IsChecked = _settings.AudioBitstream;
            Sidebar.ExclusiveToggle.IsChecked = _settings.AudioExclusive;
            Sidebar.NightModeToggle.IsChecked = _settings.AudioNightMode;
            Sidebar.DialogueBoostToggle.IsChecked = _settings.AudioDialogueBoost;
            Sidebar.SpatializerToggle.IsChecked = _settings.AudioSpatializer;
            Sidebar.LoudnessToggle.IsChecked = _settings.AudioLoudnessNormalization;
            Sidebar.PeakLimiterToggle.IsChecked = _settings.AudioPeakLimiter;
            RebuildEqTargets(_media?.AudioChannels ?? 0, _settings.AudioEqTarget);
            var eqCurve = AudioDsp.Curve(_settings, _eqTarget);
            SetEqBands(eqCurve);
            SelectEqPreset(AudioDsp.PresetFor(eqCurve));
            UpdateAudioUi();
            Sidebar.DebandToggle.IsChecked = _settings.DebandingEnabled;
            Sidebar.LowPowerToggle.IsChecked = _settings.LowPowerMode;
            SelectAudioDevice();
            Sidebar.HistoryToggle.IsChecked = _settings.FileHistoryEnabled;
            Sidebar.UpscaleOptions.Visibility = _settings.FsrEnabled ? Visibility.Visible : Visibility.Collapsed;
            UpdateLowPowerStatus();
            UpdateSharpnessText();
            UpdateUpscaleStatus();
            UpdateHdrStatus();
            UpdateDebandStatus();
            UpdateFramegenUi();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    /// <summary>
    /// Tells the video host how wide the window's resize border is, so a press
    /// over the film near the window's side starts the window's own sizing loop.
    ///
    /// The border used to be unreachable with a film playing, and the first fix
    /// (a strip cut from the picture) was based on the assumption that mpv's
    /// child took the mouse. Measured on 2026-11-29 it does not: mpv creates that
    /// window disabled (`style=0x58000000`), so the host receives every press over
    /// the picture and only the parent's hit test was missing. The picture is
    /// therefore flush, and this width is purely the hit zone.
    /// Fullscreen has no resize border and asks for none.
    /// </summary>
    private void UpdateVideoEdgeInset()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var strip = _isFullscreen ? 0 : Chrome.ResizeBorderThickness.Left;
        VideoHost.EdgeStrip = (int)Math.Ceiling(Math.Max(0, strip) * scale);
    }

    private void UpdateWindowChromeState()
    {
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        RootBorder.BorderThickness = new Thickness(0);
    }

    private void UpdateSidebarToggleVisual()
    {
        var open = SidebarPopup.IsOpen;
        var foreground = open
            ? (Brush)FindResource("Accent2Brush")
            : (Brush)FindResource("TextMutedBrush");
        var tooltip = open ? "Hide sidebar" : "Show sidebar";

        SidebarToggleButton.ToolTip = tooltip;
        SidebarToggleButton.Foreground = foreground;
        FullscreenSidebarToggleButton.ToolTip = tooltip;
        FullscreenSidebarToggleButton.Foreground = foreground;
    }

    private void ApplyDwmAttributes()
    {
        if (_mainHwnd == IntPtr.Zero)
            return;

        try
        {
            var dark = 1;
            if (NativeMethods.DwmSetWindowAttribute(
                    _mainHwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
            {
                NativeMethods.DwmSetWindowAttribute(_mainHwnd, 19, ref dark, sizeof(int));
            }

            // Square by request: Windows 11 rounds every top-level window by default,
            // and a video player is a rectangle - the rounded top corners cut the
            // picture's own frame and the window's buttons sit outside the radius
            // (0.60.64).
            var corner = NativeMethods.DWMWCP_DONOTROUND;
            NativeMethods.DwmSetWindowAttribute(
                _mainHwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // Windows 11 draws a thin native border around every top-level
            // window. The app paints its own border in windowed mode, and the
            // native one shows up around the video in fullscreen.
            var border = NativeMethods.DWMWA_COLOR_NONE;
            NativeMethods.DwmSetWindowAttribute(
                _mainHwnd, NativeMethods.DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch
        {
            // DWM attributes are cosmetic and Windows-version dependent.
        }
    }

    private void SetWindowCorner(bool fullscreen)
    {
        if (_mainHwnd == IntPtr.Zero)
            return;

        try
        {
            var corner = fullscreen ? NativeMethods.DWMWCP_DONOTROUND : NativeMethods.DWMWCP_ROUND;
            NativeMethods.DwmSetWindowAttribute(
                _mainHwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch
        {
            // Cosmetic only.
        }
    }

    private void RestoreWindowBounds()
    {
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var workArea = SystemParameters.WorkArea;

        var width = Math.Max(MinWidth, _settings.WindowWidth);
        var height = Math.Max(MinHeight, _settings.WindowHeight);
        var left = _settings.WindowLeft;
        var top = _settings.WindowTop;
        var hasPosition = left is double && top is double;

        // A window saved on a display with different scaling can exceed the
        // current screen. Keep the whole window reachable so the title bar and
        // controls bar are never clipped off-screen.
        var limit = virtualScreen;
        if (hasPosition)
        {
            var candidate = new Rect(left!.Value, top!.Value, width, height);
            if (!virtualScreen.IntersectsWith(candidate))
            {
                hasPosition = false;
            }
            else if (workArea.Contains(
                         candidate.Left + candidate.Width / 2,
                         candidate.Top + candidate.Height / 2))
            {
                // Taskbar-aware bounds for the primary display.
                limit = workArea;
            }
        }
        else
        {
            limit = workArea;
        }

        width = Math.Min(width, limit.Width);
        height = Math.Min(height, limit.Height);
        Width = width;
        Height = height;

        if (hasPosition)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Clamp(left!.Value, limit.Left, Math.Max(limit.Left, limit.Right - width));
            Top = Math.Clamp(top!.Value, limit.Top, Math.Max(limit.Top, limit.Bottom - height));
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    /// <summary>
    /// Where an ordinary open of this file should start: the remembered
    /// position when the file has not changed since it was stored, otherwise 0.
    /// Size and write time are the identity - a re-encode at the same path is a
    /// different cut, and resuming into the middle of it is worse than starting
    /// over. An entry under five seconds is noise (opened and closed) and is
    /// dropped on read.
    /// </summary>
    private double ResumeStartFor(string path)
    {
        if (!_settings.ResumePoints.TryGetValue(path, out var point))
            return 0;

        FileInfo info;
        try
        {
            info = new FileInfo(path);
        }
        catch (Exception)
        {
            return 0;
        }

        if (!info.Exists || info.Length != point.Size || info.LastWriteTimeUtc.Ticks != point.Ticks)
        {
            _settings.ResumePoints.Remove(path);
            return 0;
        }

        if (point.Seconds < 5)
        {
            _settings.ResumePoints.Remove(path);
            return 0;
        }

        return point.Seconds;
    }

    /// <summary>
    /// Stores the playing file's position. Called on pause, before another file
    /// replaces this one, and on close; unter five seconds or within ten
    /// seconds of the end the entry is dropped, because "resume at 0:02" and
    /// "resume on the credits" are both worse than starting fresh.
    /// </summary>
    private void RememberPosition(bool persist)
    {
        var path = _currentFile;
        if (path is null || !_mpvReady || _shareClientMode || _photoMode || _atEnd)
            return;
        if (MediaFormats.IsImage(path) || MediaFormats.IsSubtitle(path))
            return;

        var seconds = _lastTimePos;
        if (seconds < 5 || (_duration > 10 && seconds > _duration - 10))
        {
            if (_settings.ResumePoints.Remove(path) && persist)
                _settingsService.Save(_settings);
            return;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return;
            _settings.ResumePoints[path] = new ResumePoint
            {
                Seconds = Math.Round(seconds, 1),
                Size = info.Length,
                Ticks = info.LastWriteTimeUtc.Ticks,
            };
        }
        catch (Exception)
        {
            return;
        }

        if (persist)
            _settingsService.Save(_settings);
    }

    // ---------------------------------------------------------------------
    // Chapters
    // ---------------------------------------------------------------------

    private readonly List<(double Time, string Title)> _chapters = new();

    /// <summary>
    /// Reads mpv's chapter list for the file that just loaded and draws its
    /// marks on the timeline. A file with no chapters clears the marks instead
    /// of leaving the previous film's behind.
    /// </summary>
    private async Task LoadChaptersAsync(int version)
    {
        var chapters = new List<(double Time, string Title)>();
        try
        {
            var json = await GetPropertySafeAsync("chapter-list");
            if (json is { ValueKind: JsonValueKind.Array } root)
            {
                foreach (var chapter in root.EnumerateArray())
                {
                    if (!chapter.TryGetProperty("time", out var timeElement) ||
                        !timeElement.TryGetDouble(out var time))
                        continue;

                    var title = GetString(chapter, "title");
                    chapters.Add((time, string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim()));
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("chapters: read failed - " + ex.Message);
        }

        if (version != _openVersion)
            return;

        chapters.Sort((a, b) => a.Time.CompareTo(b.Time));
        _chapters.Clear();
        _chapters.AddRange(chapters);
        DrawChapterMarks();
    }

    /// <summary>
    /// One small tick per chapter on the bar, clickable to seek. Marks are
    /// rebuilt from the chapter list on every resize because their position is
    /// a fraction of the bar's width, not a fixed pixel offset.
    /// </summary>
    private void DrawChapterMarks()
    {
        if (ChapterMarksCanvas is null)
            return;

        ChapterMarksCanvas.Children.Clear();
        if (_duration <= 0.05 || _chapters.Count == 0)
            return;

        var width = ChapterMarksCanvas.ActualWidth;
        var height = ChapterMarksCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var brush = TryFindResource("Accent2Brush") as Brush ?? Brushes.White;
        foreach (var (time, title) in _chapters)
        {
            // The first chapter is the file's start and would sit under the
            // playhead's left edge; a mark there is noise, not navigation.
            if (time <= 0.5 || time >= _duration - 0.5)
                continue;

            var mark = new Border
            {
                Width = 5,
                Height = 11,
                CornerRadius = new CornerRadius(2.5),
                Background = brush,
                Opacity = 0.85,
                Cursor = Cursors.Hand,
                ToolTip = FormatHoverTime(time) + (title.Length > 0 ? " · " + title : string.Empty),
            };
            mark.MouseLeftButtonDown += async (_, args) =>
            {
                args.Handled = true;
                await SeekAsync(time);
            };

            Canvas.SetLeft(mark, Math.Clamp(time / _duration * width - 2.5, 0, width - 5));
            Canvas.SetTop(mark, (height - 11) / 2.0);
            ChapterMarksCanvas.Children.Add(mark);
        }
    }

    /// <summary>The chapter whose start is at or before <paramref name="seconds"/>.</summary>
    private string ChapterTitleAt(double seconds)
    {
        string title = string.Empty;
        foreach (var (time, name) in _chapters)
        {
            if (time > seconds)
                break;
            title = name;
        }

        return title;
    }

    /// <summary>Page Down / Page Up: the next or previous chapter start.</summary>
    private async Task JumpChapterAsync(int direction)
    {
        if (_chapters.Count == 0 || !_mpvReady)
            return;

        var position = _lastTimePos;
        var target = 0.0;
        if (direction > 0)
        {
            foreach (var (time, _) in _chapters)
            {
                if (time > position + 1.0)
                {
                    target = time;
                    break;
                }
            }
        }
        else
        {
            foreach (var (time, _) in _chapters)
            {
                if (time >= position - 1.5)
                    break;
                target = time;
            }
        }

        if (target > 0.05)
            await SeekAsync(target);
    }

    // ---------------------------------------------------------------------
    // Hover thumbnails
    // ---------------------------------------------------------------------

    private readonly Dictionary<int, BitmapImage> _hoverThumbs = new();

    // One decode at a time. Two ffmpegs were allowed in flight, and each of
    // them is a fresh process seeking into the file mpv is playing: on the
    // 2026-11-27 report scrubbing the timeline dropped frames in bursts exactly
    // while new thumbnails were being made, and a second decoder halves the
    // disk headroom the demuxer has left. The cache added in MpvClient absorbs
    // a short stall; this keeps the stall short.
    private readonly SemaphoreSlim _hoverThumbGate = new(1, 1);
    private string? _hoverThumbFile;
    private int _hoverThumbBucket = -1;

    /// <summary>The place the pointer moved to while a decode was running, so a
    /// sweep still gets a frame per decode instead of every other one.</summary>
    private int _hoverThumbWanted = -1;

    // Summed per scrub, written once when the badge closes, so the cost of the
    // badge is in app.log instead of being inferred from a drop count.
    private int _hoverThumbDecodes;
    private double _hoverThumbTotalMs;
    private double _hoverThumbWorstMs;

    /// <summary>
    /// Decodes one frame under the pointer and shows it in the hover badge.
    /// Thumbs are keyed by whole second and cached per file, so dragging along
    /// the bar re-uses what it has already decoded; a decode that loses the race
    /// is simply dropped rather than queued.
    /// </summary>
    private async Task UpdateHoverThumbnailAsync(double time)
    {
        var path = _currentFile;
        if (path is null || _duration <= 0.05 || !File.Exists(path))
            return;

        if (!string.Equals(_hoverThumbFile, path, StringComparison.OrdinalIgnoreCase))
        {
            _hoverThumbs.Clear();
            _hoverThumbFile = path;
        }

        var bucket = (int)Math.Round(Math.Clamp(time, 0, _duration));
        if (bucket == _hoverThumbBucket)
            return;

        if (_hoverThumbs.TryGetValue(bucket, out var cached))
        {
            _hoverThumbBucket = bucket;
            ShowHoverThumbnail(cached);
            return;
        }

        // A request that cannot start must not mark the second as attempted:
        // nothing was shown and nothing was decoded, so the next mouse move over
        // the same place has to ask again. Only a shown frame or a decode that
        // actually starts latches the bucket.
        if (!await _hoverThumbGate.WaitAsync(0))
        {
            _hoverThumbWanted = bucket;
            return;
        }

        _hoverThumbBucket = bucket;

        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var image = await DecodeThumbnailAsync(path, bucket, _hdrContent);
            watch.Stop();
            var elapsed = watch.Elapsed.TotalMilliseconds;
            _hoverThumbDecodes++;
            _hoverThumbTotalMs += elapsed;
            _hoverThumbWorstMs = Math.Max(_hoverThumbWorstMs, elapsed);

            if (image is not null)
            {
                _hoverThumbs[bucket] = image;
                while (_hoverThumbs.Count > 64)
                {
                    var oldest = _hoverThumbs.Keys.Min();
                    _hoverThumbs.Remove(oldest);
                }

                if (bucket == _hoverThumbBucket)
                    ShowHoverThumbnail(image);
            }
        }
        finally
        {
            _hoverThumbGate.Release();
        }

        // The pointer moved on while this decode ran. Take where it is now, so
        // the badge follows a sweep at the speed of one decoder rather than
        // falling a second behind it, and never run two decoders at once.
        var follow = _hoverThumbWanted;
        _hoverThumbWanted = -1;
        if (follow >= 0 && follow != bucket && TimelineHoverPopup.IsOpen)
            await UpdateHoverThumbnailAsync(follow);
    }

    private void ShowHoverThumbnail(BitmapImage image)
    {
        if (TimelineHoverImage is null)
            return;
        if (!ReferenceEquals(TimelineHoverImage.Source, image))
            TimelineHoverImage.Source = image;
        if (TimelineHoverImage.Visibility != Visibility.Visible)
            TimelineHoverImage.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The hover badge's decode for an HDR source: the PQ/HLG signal mapped to
    /// SDR before it becomes a JPEG.
    ///
    /// Without it ffmpeg writes the transfer function's own codes into an SDR
    /// JPEG, so an HDR film's thumbnails arrive almost black - a dark film's badge
    /// read a mean of 21 against a plain SDR still's 79, which looks like no
    /// thumbnail at all (measured 2026-11-27 on the 4K HDR 60 demo). Peak 100 nit
    /// against hable is the same order the player's Dynamic map lands on for an
    /// SDR desktop; an exact match would need st2094-40, which ffmpeg's software
    /// tonemap does not carry.
    /// </summary>
    private const string HoverThumbHdrFilter =
        "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709," +
        "tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv," +
        "format=yuv420p,scale=320:-2";

    /// <summary>
    /// The same grab without the tone map, for an HDR file the chain cannot
    /// decode: a dark thumbnail beats no thumbnail.
    /// </summary>
    private static async Task<bool> RetryPlainThumbnailAsync(
        string ffmpeg, string path, int seconds, string output)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-loglevel");
        info.ArgumentList.Add("error");
        info.ArgumentList.Add("-ss");
        info.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add(path);
        info.ArgumentList.Add("-frames:v");
        info.ArgumentList.Add("1");
        info.ArgumentList.Add("-vf");
        info.ArgumentList.Add("scale=320:-2");
        info.ArgumentList.Add("-q:v");
        info.ArgumentList.Add("6");
        info.ArgumentList.Add("-y");
        info.ArgumentList.Add(output);

        using var retry = Process.Start(info);
        if (retry is null)
            return false;
        HelperJob.Attach(retry);
        try
        {
            try
            {
                retry.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception)
            {
                // Already gone, or protected; the retry still works.
            }

            _ = retry.StandardError.ReadToEndAsync();
            _ = retry.StandardOutput.ReadToEndAsync();
            await retry.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return retry.ExitCode == 0 && File.Exists(output);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            HelperProcess.Terminate(retry);
        }
    }

    /// <summary>One 320-pixel-wide frame at <paramref name="seconds"/>, via ffmpeg.</summary>
    private static async Task<BitmapImage?> DecodeThumbnailAsync(string path, int seconds, bool hdr)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        if (!File.Exists(ffmpeg))
            return null;

        var folder = Path.Combine(Path.GetTempPath(), "SavitarPlayer", "hover");
        Directory.CreateDirectory(folder);
        var output = Path.Combine(folder, "thumb-" + seconds.ToString(CultureInfo.InvariantCulture) + ".jpg");

        try
        {
            var info = new ProcessStartInfo(ffmpeg)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add("-loglevel");
            info.ArgumentList.Add("error");
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("-frames:v");
            info.ArgumentList.Add("1");
            info.ArgumentList.Add("-vf");
            info.ArgumentList.Add(hdr ? HoverThumbHdrFilter : "scale=320:-2");
            info.ArgumentList.Add("-q:v");
            info.ArgumentList.Add("6");
            info.ArgumentList.Add("-y");
            info.ArgumentList.Add(output);

            using var process = Process.Start(info);
            if (process is null)
                return null;
            HelperJob.Attach(process);
            try
            {
                // Below normal: this decode exists to fill a 320-pixel badge,
                // and mpv is decoding the same film for the screen beside it.
                try
                {
                    process.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
                catch (Exception)
                {
                    // Already gone, or protected; the decode still works.
                }

                _ = process.StandardError.ReadToEndAsync();
                _ = process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

                if (process.ExitCode != 0 && hdr &&
                    await RetryPlainThumbnailAsync(ffmpeg, path, seconds, output))
                {
                    AppLog.Write("hover thumb: tone map failed, plain grab used");
                }
                else if (process.ExitCode != 0 || !File.Exists(output))
                {
                    return null;
                }
            }
            finally
            {
                // A hover that gave up after five seconds left ffmpeg decoding
                // the film behind it; the timeout has to end the process too.
                HelperProcess.Terminate(process);
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(output, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Black-bar cropping
    // ---------------------------------------------------------------------

    /// <summary>
    /// Applies the remembered crop choice to the file that just opened. The
    /// rectangle comes from ffmpeg's cropdetect over a window of the file,
    /// because mpv's <c>video-crop</c> takes a rect and does not detect one.
    /// </summary>
    private async Task ApplyCropIfEnabledAsync(int version)
    {
        if (!_settings.CropBlackBars || _currentFile is null)
            return;

        // cropdetect needs to seek, and a stream's server decides whether it
        // can: a local file is the only case this promises.
        if (MediaFormats.IsNetworkUrl(_currentFile))
            return;

        // A minute in is a good sample of a film and a wasted seek in a short
        // clip: a 30 s file has nothing at 60 s, so the sample point follows the
        // duration when that is shorter.
        var start = _duration > 4 ? Math.Min(60, _duration / 4) : 0;
        var rect = await DetectCropRectAsync(_currentFile, start);
        if (rect is null || version != _openVersion || !_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("video-crop", rect);
            AppLog.Write("crop: " + rect);
        }
        catch (Exception ex)
        {
            AppLog.Write("crop: apply failed - " + ex.Message);
        }
    }

    /// <summary>Context-menu switch for the crop; the menu closes first, because
    /// detection takes a moment and the menu would otherwise sit over the film.</summary>
    private async Task ToggleCropFromMenuAsync()
    {
        CloseVideoMenu();
        await SetCropAsync(!_settings.CropBlackBars);
    }

    /// <summary>Turns cropping on or off for the playing file and remembers the choice.</summary>
    private async Task SetCropAsync(bool enabled)
    {
        if (_currentFile is not null && MediaFormats.IsNetworkUrl(_currentFile))
        {
            ShowStatus("Crop works on local files only", isError: true);
            return;
        }

        _settings.CropBlackBars = enabled;
        _settingsService.Save(_settings);

        if (!_mpvReady || _currentFile is null)
            return;

        try
        {
            if (!enabled)
            {
                await _mpv.SetPropertyAsync("video-crop", string.Empty);
                ShowStatus("Black bars shown");
                return;
            }

            var start = _duration > 4 ? Math.Min(60, _duration / 4) : 0;
            var rect = await DetectCropRectAsync(_currentFile, start);
            if (rect is null)
            {
                ShowStatus("No black bars found", isError: true);
                return;
            }

            await _mpv.SetPropertyAsync("video-crop", rect);
            ShowStatus("Cropped to " + rect);
        }
        catch (Exception ex)
        {
            ShowStatus("Crop failed: " + ex.Message, isError: true);
        }
    }

    /// <summary>
    /// ffmpeg's cropdetect over a minute of the film, as mpv's WxH+X+Y. Null
    /// when the frame is already tight (the detected box is the whole video).
    /// </summary>
    private static async Task<string?> DetectCropRectAsync(string path, double startSeconds)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        if (!File.Exists(ffmpeg))
            return null;

        try
        {
            var info = new ProcessStartInfo(ffmpeg)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add("-nostats");
            info.ArgumentList.Add("-ss");
            info.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            info.ArgumentList.Add("-i");
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("-vf");
            info.ArgumentList.Add("cropdetect=24:2:0");
            info.ArgumentList.Add("-frames:v");
            info.ArgumentList.Add("120");
            info.ArgumentList.Add("-an");
            info.ArgumentList.Add("-f");
            info.ArgumentList.Add("null");
            info.ArgumentList.Add("-");

            using var process = Process.Start(info);
            if (process is null)
                return null;
            HelperJob.Attach(process);
            string errors;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync();
                errors = await process.StandardError.ReadToEndAsync()
                    .WaitAsync(TimeSpan.FromSeconds(30));
                _ = output;
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                // cropdetect is a minute of decoding: a pass that timed out must
                // not keep reading the file after the answer was given up on.
                HelperProcess.Terminate(process);
            }

            var last = -1;
            var index = errors.LastIndexOf("crop=", StringComparison.Ordinal);
            if (index >= 0)
                last = index;
            if (last < 0)
                return null;

            var end = errors.IndexOfAny(new[] { ' ', '\r', '\n' }, last + 5);
            var value = end < 0 ? errors[(last + 5)..] : errors[(last + 5)..end];
            var parts = value.Split(':');
            if (parts.Length != 4 ||
                !int.TryParse(parts[0], out var width) ||
                !int.TryParse(parts[1], out var height) ||
                !int.TryParse(parts[2], out var x) ||
                !int.TryParse(parts[3], out var y))
                return null;

            if (width <= 0 || height <= 0)
                return null;

            return width.ToString(CultureInfo.InvariantCulture) + "x" +
                   height.ToString(CultureInfo.InvariantCulture) + "+" +
                   x.ToString(CultureInfo.InvariantCulture) + "+" +
                   y.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Audio: device, extra tracks, languages
    // ---------------------------------------------------------------------

    private async Task AddAudioFileAsync(string path)
    {
        if (!_mpvReady || _currentFile is null)
        {
            ShowStatus("Load a video before adding an audio track.", isError: true);
            return;
        }

        try
        {
            await _mpv.CommandAsync("audio-add", path, "select");
            ShowStatus("Added audio: " + Path.GetFileName(path));
            _ = RefreshAudioTracksAsync();
        }
        catch (Exception ex)
        {
            ShowStatus("Could not add audio: " + ex.Message, isError: true);
        }
    }

    /// <summary>
    /// The output devices mpv can see, from <c>--audio-device=help</c>. Runs a
    /// throwaway mpv, which is the only way to list devices without opening a
    /// window; it exits immediately.
    /// </summary>
    private async Task<IReadOnlyList<(string Id, string Name)>> ListAudioDevicesAsync()
    {
        var devices = new List<(string Id, string Name)> { ("auto", "Default device") };
        var mpv = Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe");
        if (!File.Exists(mpv))
            return devices;

        try
        {
            var info = new ProcessStartInfo(mpv)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("--no-config");
            info.ArgumentList.Add("--audio-device=help");

            using var process = Process.Start(info);
            if (process is null)
                return devices;
            HelperJob.Attach(process);
            string output;
            try
            {
                output = await process.StandardOutput.ReadToEndAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                // The throwaway mpv is a helper like any other: if it did not
                // answer in five seconds it is still running, and it is ended.
                HelperProcess.Terminate(process);
            }

            // mpv prints one device per line as `'wasapi/{guid}' (Name)`. The
            // id is quoted, so the quotes have to come off before the id is
            // handed back as --audio-device; a header line has no quotes and is
            // skipped by the same rule.
            foreach (var line in output.Split('\n'))
            {
                var text = line.Trim();
                if (text.Length < 3 || (text[0] != '\'' && text[0] != '"'))
                    continue;

                var close = text.IndexOf(text[0], 1);
                if (close < 0)
                    continue;

                var id = text[1..close].Trim();
                var name = text[(close + 1)..].Trim();
                if (name.StartsWith("(", StringComparison.Ordinal) && name.EndsWith(")", StringComparison.Ordinal))
                    name = name[1..^1].Trim();
                if (id.Length == 0 || string.Equals(id, "auto", StringComparison.Ordinal))
                    continue;
                if (name.Length == 0)
                    name = id;

                devices.Add((id, name));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("audio devices: list failed - " + ex.Message);
        }

        return devices;
    }

    private async Task ApplyAudioDeviceAsync(string id)
    {
        _settings.AudioDevice = id;
        _settingsService.Save(_settings);
        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("audio-device", id);
            ShowStatus("Audio device: " + (id == "auto" ? "default" : id));
        }
        catch (Exception ex)
        {
            ShowStatus("Could not switch audio device: " + ex.Message, isError: true);
        }
    }

    /// <summary>Preferred track languages; empty means "let mpv decide".</summary>
    private void SetTrackLanguages(string? audio, string? subtitles)
    {
        if (audio is not null)
            _settings.AudioLanguages = audio.Trim();
        if (subtitles is not null)
            _settings.SubtitleLanguages = subtitles.Trim();

        _settingsService.Save(_settings);

        // Languages are launch arguments, so they take effect on the next open;
        // the status line says so instead of pretending the current file changed.
        ShowStatus("Track languages saved (applies to the next file)");
    }

    /// <summary>
    /// Fills the sidebar's device list from mpv and selects the remembered one.
    /// The first entry is always mpv's own default, so a machine whose devices
    /// changed still has a valid choice.
    /// </summary>
    private async Task PopulateAudioDevicesAsync(SidebarView view)
    {
        var devices = await ListAudioDevicesAsync();
        if (!ReferenceEquals(Sidebar, view))
            return;

        view.AudioDeviceCombo.Items.Clear();
        foreach (var (id, name) in devices)
        {
            view.AudioDeviceCombo.Items.Add(new ComboBoxItem
            {
                Content = name,
                Tag = id,
                ToolTip = id,
            });
        }

        SelectAudioDevice();
    }

    /// <summary>Points the combo at the remembered device without changing it.</summary>
    private void SelectAudioDevice()
    {
        if (_sidebar is null)
            return;

        foreach (var item in Sidebar.AudioDeviceCombo.Items)
        {
            if (item is ComboBoxItem { Tag: string id } &&
                string.Equals(id, _settings.AudioDevice, StringComparison.Ordinal))
            {
                Sidebar.AudioDeviceCombo.SelectedItem = item;
                return;
            }
        }

        if (Sidebar.AudioDeviceCombo.Items.Count > 0)
            Sidebar.AudioDeviceCombo.SelectedIndex = 0;
    }

    private async void AudioDeviceCombo_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;
        if (Sidebar.AudioDeviceCombo.SelectedItem is ComboBoxItem { Tag: string id } &&
            !string.Equals(id, _settings.AudioDevice, StringComparison.Ordinal))
            await ApplyAudioDeviceAsync(id);
    }

    /// <summary>
    /// Language boxes in the subtitle flyout. They save on leaving the field,
    /// and only when something actually changed.
    /// </summary>
    private void TrackLanguageBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var audio = (AudioLanguageBox.Text ?? string.Empty).Trim();
        var subtitles = (SubtitleLanguageBox.Text ?? string.Empty).Trim();
        if (audio == _settings.AudioLanguages && subtitles == _settings.SubtitleLanguages)
            return;

        SetTrackLanguages(audio, subtitles);
    }

    private void SaveSettings()
    {
        if (!_isFullscreen)
        {
            var width = ActualWidth > 0 ? ActualWidth : Width;
            var height = ActualHeight > 0 ? ActualHeight : Height;
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, width, height)
                : RestoreBounds;

            if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
            {
                _settings.WindowLeft = bounds.Left;
                _settings.WindowTop = bounds.Top;
                _settings.WindowWidth = bounds.Width;
                _settings.WindowHeight = bounds.Height;
            }

            _settings.WindowMaximized = WindowState == WindowState.Maximized;
        }

        _settings.Volume = Math.Clamp(VolumeSlider.Value, 0, 150);
        _settings.PlaybackSpeed = SnapSpeed(_settings.PlaybackSpeed);
        _settings.Shortcuts = ShortcutCatalog.Normalize(_settings.Shortcuts);

        // A sidebar that was never built has not been edited either: the loaded
        // settings already hold what it would read back.
        if (_sidebar is not null)
        {
            _settings.FsrEnabled = Sidebar.UpscaleToggle.IsChecked == true;
            _settings.FsrSharpness = (int)Math.Round(Sidebar.SharpnessSlider.Value);
            // The mode is written by HdrModeCombo_Changed. The combo can show the
            // effective Dynamic while the stored choice is Off (an SDR desktop),
            // and reading it back here would erase that choice.
            if (Sidebar.HdrDisplayCombo.SelectedItem is ComboBoxItem { Tag: HdrDisplayProfile displayProfile })
                _settings.HdrDisplay = displayProfile;
            _settings.DebandingEnabled = Sidebar.DebandToggle.IsChecked == true;
            _settings.LowPowerMode = Sidebar.LowPowerToggle.IsChecked == true;
            _settings.FileHistoryEnabled = Sidebar.HistoryToggle.IsChecked == true;
            _settings.AudioBitstream = Sidebar.BitstreamToggle.IsChecked == true;
            _settings.AudioExclusive = Sidebar.ExclusiveToggle.IsChecked == true;
            _settings.AudioNightMode = Sidebar.NightModeToggle.IsChecked == true;
            _settings.AudioDialogueBoost = Sidebar.DialogueBoostToggle.IsChecked == true;
            _settings.AudioSpatializer = Sidebar.SpatializerToggle.IsChecked == true;
            _settings.AudioLoudnessNormalization = Sidebar.LoudnessToggle.IsChecked == true;
            _settings.AudioPeakLimiter = Sidebar.PeakLimiterToggle.IsChecked == true;
        }

        _settingsService.Save(_settings);
    }

    private void RestoreDisplayModeSafely()
    {
        try
        {
            _displayModes.RestoreAll();
        }
        catch
        {
            // Process teardown must not throw.
        }
    }

    /// <summary>How many files the recent list keeps. Opening a fourth film
    /// drops the oldest one, so the list stays short enough to read at a glance.</summary>
    private const int RecentFileLimit = 3;

    private void PopulateRecentFiles()
    {
        if (_sidebar is null)
            return;

        Sidebar.RecentPanel.Children.Clear();

        if (!_settings.FileHistoryEnabled)
        {
            Sidebar.RecentPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.T("History off · recent files disabled"),
                FontSize = 11,
                Foreground = (Brush)FindResource("TextDimBrush"),
                Margin = new Thickness(2, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        if (_settings.RecentFiles.Count == 0)
        {
            Sidebar.RecentPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.T("No recent files"),
                FontSize = 11,
                Foreground = (Brush)FindResource("TextDimBrush"),
                Margin = new Thickness(2, 4, 0, 0)
            });
            return;
        }

        foreach (var path in _settings.RecentFiles.Take(RecentFileLimit))
        {
            var button = new Button
            {
                Style = (Style)FindResource("RecentItemStyle"),
                Tag = path,
                ToolTip = path,
                Focusable = false
            };

            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = Path.GetFileName(path),
                FontSize = 12,
                Foreground = (Brush)FindResource("TextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            panel.Children.Add(new TextBlock
            {
                Text = Path.GetDirectoryName(path) ?? string.Empty,
                FontSize = 10,
                Foreground = (Brush)FindResource("TextDimBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            button.Content = panel;
            button.Click += RecentButton_Click;
            Sidebar.RecentPanel.Children.Add(button);
        }
    }

    private void AddRecentFile(string path)
    {
        if (!_settings.FileHistoryEnabled)
        {
            // History is opt-in and must remain empty while disabled.
            if (_settings.RecentFiles.Count > 0)
            {
                _settings.RecentFiles.Clear();
                PopulateRecentFiles();
            }
            return;
        }

        _settings.RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _settings.RecentFiles.Insert(0, path);
        if (_settings.RecentFiles.Count > RecentFileLimit)
            _settings.RecentFiles.RemoveRange(
                RecentFileLimit, _settings.RecentFiles.Count - RecentFileLimit);
        PopulateRecentFiles();
    }

    private void ResetTimelineUi()
    {
        _duration = 0;
        _seekMaximum = 0;
        _lastTimePos = 0;
        _updatingSeekSlider = true;
        try
        {
            SeekSlider.Maximum = 1;
            SeekSlider.Value = 0;
        }
        finally
        {
            _updatingSeekSlider = false;
        }

        CurrentTimeText.Text = "00:00";
        DurationText.Text = "00:00";

        // The waveform belongs to the file that just closed; drop it and the
        // handled borders so the next file starts clean.
        ClearWaveZoom();
        _trimPeaks = null;
        _waveBaseline = null;
        _waveImage = null;
        _wavePathPeaks = null;
        TrimWaveformCanvas.Children.Clear();
        UpdateTrimHandlePlacement();
        HideTimelineHover();
    }

    private void UpdateTimeUi(double position)
    {
        if (double.IsNaN(position) || double.IsInfinity(position) || position < 0)
            position = 0;

        // Trim Mode lights only the clip's range: the pill and clock stay
        // inside it even if mpv reports a position beyond the End handle. While
        // a handle is being dragged, leave the pill where it is - the handle
        // previews its time and only the release seek moves the caret.
        if (_dragTrimHandle == 0)
            position = ClampToTrimRange(position);

        if (_duration > 0.05)
        {
            if (Math.Abs(_seekMaximum - _duration) > 0.01)
            {
                _updatingSeekSlider = true;
                try
                {
                    SeekSlider.Maximum = _duration;
                    _seekMaximum = _duration;
                }
                finally
                {
                    _updatingSeekSlider = false;
                }
            }

            if (!_userSeeking)
            {
                _updatingSeekSlider = true;
                try
                {
                    SeekSlider.Value = Math.Clamp(position, 0, _duration);
                }
                finally
                {
                    _updatingSeekSlider = false;
                }
            }
        }

        CurrentTimeText.Text = FormatTime(position);
        DurationText.Text = FormatTime(_duration);
        UpdatePlayhead();
    }

    /// <summary>Stops at the End handle instead of playing past the trimmed
    /// range, and puts the pill exactly on the boundary.</summary>
    private async Task StopAtTrimOutAsync(double outPoint)
    {
        _isPaused = true;
        try
        {
            await _mpv.SetPropertyAsync("pause", true);
            await _mpv.CommandAsync("seek", outPoint, "absolute+exact");
        }
        catch
        {
            // Playback control is best effort.
        }

        _lastTimePos = outPoint;
        UpdateTimeUi(outPoint);
        UpdatePlaybackUi();
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    private void UpdateMediaInfoUi()
    {
        // A share is identified by its URL, whose path segment is escaped: show
        // the file's own name, not "Sequence%2001.mp4". A stream names itself the
        // same way the trim card's suggestion does - last segment, or the host
        // when that segment is only `.m3u8` - but with the host's dots kept, so the
        // title bar reads `demo.unified-streaming.com` and not `.m3u8` (2026-11-30).
        var fileName = _currentFile is null
            ? LocalizationService.T("No media")
            : _shareClientMode
                ? Uri.UnescapeDataString(Path.GetFileName(_currentFile))
                : MediaFormats.IsNetworkUrl(_currentFile)
                    ? StreamNaming.Title(_currentFile)
                    : Path.GetFileName(_currentFile);
        TitleMediaText.Text = _currentFile is null ? string.Empty : fileName;

        // Replayed by CreateSidebar when the tree is built.
        if (_sidebar is null)
            return;

        Sidebar.InfoFileName.Text = fileName;

        if (_media is null)
        {
            Sidebar.InfoResolution.Text = "—";
            Sidebar.InfoFrameRate.Text = "—";
            Sidebar.InfoCodec.Text = "—";
            Sidebar.InfoDecode.Text = "—";
            Sidebar.InfoDisplay.Text = "—";
            Sidebar.InfoOutput.Text = "—";
            Sidebar.InfoAudio.Text = "—";
            Sidebar.InfoSubtitles.Text = "—";
            return;
        }

        Sidebar.InfoResolution.Text = _media.Width > 0 ? $"{_media.Width} × {_media.Height}" : "Audio only";
        Sidebar.InfoFrameRate.Text = _media.Fps > 0.01 ? $"{_media.Fps:0.###} fps" : "—";
        Sidebar.InfoCodec.Text = string.IsNullOrWhiteSpace(_media.Codec) ? "—" : _media.Codec;
        Sidebar.InfoDecode.Text = FormatHwdec(_media.Hwdec);
        Sidebar.InfoAudio.Text = string.IsNullOrWhiteSpace(_media.AudioCodec) ? "—" : _media.AudioCodec;
        Sidebar.InfoSubtitles.Text = _media.SubtitleCount switch
        {
            <= 0 => "None",
            1 => _media.SubtitleSummary,
            _ => $"{_media.SubtitleCount} tracks · {_media.SubtitleSummary}"
        };

        var mode = _displayModes.GetCurrent(GetDeviceName());
        Sidebar.InfoDisplay.Text = mode is { } current
            ? $"{current.Width} × {current.Height} · {current.RefreshHz} Hz"
            : "—";

        if (_plan is { Interpolation: true } plan)
        {
            // Source on the left, delivered on the right: the pair says what the
            // generator did, so no multiplier readout sits beside it repeating
            // the same ratio.
            Sidebar.InfoOutput.Text = $"{_media.Fps:0}/{plan.DisplayFps:0} (generated)";
        }
        else if (_media.Fps > 0.01)
        {
            Sidebar.InfoOutput.Text = $"{_media.Fps:0} fps";
        }
        else
        {
            Sidebar.InfoOutput.Text = "—";
        }
    }

    /// <summary>
    /// The card's controls follow the settings and the open file. It paints no
    /// summary and no engine note any more: the three mode buttons, the
    /// Resolution and FPS rows and the drop box are the card (0.60.39).
    /// </summary>
    private void UpdateFramegenUi()
    {
        if (_sidebar is null)
            return;

        UpdateComputePackUi();
        UpdateAsrUi();
        UpdateFrameEngineUi();
        UpdateFrameGenSelectionVisuals();
        UpdateTuningControls();
    }

    /// <summary>True while the pack is being fetched, so a second click is a no-op.</summary>
    private bool _computePackBusy;

    /// <summary>
    /// How long a "the pack is / is not offered" answer has to hold before the
    /// row follows it. One mode switch repaints this card more than once - the
    /// click's own refresh, then the restart path's - and detection can answer
    /// differently inside that window (the GPU probe is not ready yet, or the
    /// installed folder is being re-measured), which drew the row and took it
    /// back about 100 ms later, leaving a gap in the card (0.60.44).
    /// </summary>
    private const int PackRowSettleMs = 600;

    /// <summary>What detection last offered, and what the row is actually drawn
    /// from. They differ only while a flip is being held.</summary>
    private bool _packRowDetected;
    private bool _packRowShown;
    private long _packRowDecidedAt;
    private DispatcherTimer? _packRowSettle;

    /// <summary>Cancel for the running download; null when none is running.</summary>
    private CancellationTokenSource? _computePackCancel;

    /// <summary>
    /// What the row should keep saying after a download ends badly. The card is
    /// repainted from <see cref="ComputePackService.Detect"/> on every frame-
    /// generation refresh, so a message written straight into the row would be
    /// gone before it could be read.
    /// </summary>
    private string? _computePackNotice;
    private bool _computePackNoticeIsError;

    /// <summary>
    /// Set when the pack's engine failed to start once this session. It makes
    /// <see cref="ResolveFrameEngine"/> answer Vulkan, so a broken PyTorch stack
    /// costs one failed launch instead of a loop of them; picking the engine on
    /// the card clears it.
    /// </summary>
    private bool _engineFellBackToVulkan;

    /// <summary>The mode whose filter failed to start on the current film, and
    /// the line the card says about it. While it is set the card shows source
    /// frames instead of the stored mode, because that is what is playing; a
    /// mode chip clears it and asks for a rebuild (0.60.74).</summary>
    private string? _frameGenFailureNote;

    /// <summary>Set by a live switch whose filter failed on start. The caller
    /// then leaves the recovery to the fallback instead of falling through to a
    /// second restart that would race it (0.60.74).</summary>
    private bool _frameGenSwitchAbandoned;

    /// <summary>
    /// One live filter change at a time, newest wins.
    ///
    /// The tester's 0.60.78 log is what this exists for: a second mode click
    /// queued behind a <c>vf</c> write that never returned, so the film paid the
    /// first write's timeout, then the retry loop's three more, then the second
    /// click's write - 52 s during which the picture was already frozen. A newer
    /// request cancels the one waiting on this lock; the write already inside
    /// mpv cannot be recalled, which is why the timeout below restarts instead of
    /// retrying (0.60.79).
    /// </summary>
    private readonly SemaphoreSlim _frameGenApplyLock = new(1, 1);

    /// <summary>Cancel for the newest filter change; the one before it is
    /// cancelled the moment this is replaced.</summary>
    private CancellationTokenSource? _frameGenApplyCancel;

    /// <summary>The viewer's pause state from before a live switch paused the
    /// clock for the rebuild, or null when no switch is holding it. The fallback
    /// restart reads this instead of mpv's own pause, which the hold itself
    /// wrote - in one of two forced-failure runs that read reopened the film
    /// frozen and the other resumed it (0.60.74).</summary>
    private bool? _pauseBeforeSwitchHold;

    /// <summary>The mode the frame-generation card shows as chosen. A failed
    /// filter leaves the film on source frames, so the card follows the picture
    /// and not the stored preference (0.60.74).</summary>
    private FrameGenerationMode DisplayedFrameMode =>
        _frameGenFailureNote is not null ? FrameGenerationMode.Off : _settings.SmoothMotion;

    /// <summary>
    /// The engine Quality will run. Auto follows the pack, an explicit Vulkan
    /// stays Vulkan, and a failed Torch start leaves Vulkan in place for the
    /// rest of the session.
    /// </summary>
    private FrameEngineChoice ResolveFrameEngine()
    {
        var choice = FrameEngineResolver.Resolve(
            _settings.FrameEngine, ComputePackService.Detect());
        if (_engineFellBackToVulkan && choice.IsTorch)
        {
            return new FrameEngineChoice(
                FrameEngine.Vulkan,
                ComputePackEngine.None,
                FrameEngineResolver.VulkanLabel,
                $"the {choice.Label} engine failed to start · Quality is on Vulkan");
        }

        return choice;
    }

    /// <summary>
    /// The Quality-engine row and the line that names the running generator.
    /// The row exists only when a pack is installed and Quality is selected;
    /// the line exists in Performance too. Both report the mode and engine the
    /// running filter was built with, not the button last clicked, so a swap
    /// mpv has not taken is never announced as active (0.60.70, 0.60.71).
    /// </summary>
    private void UpdateFrameEngineUi()
    {
        if (_sidebar is null)
            return;

        var state = ComputePackService.Detect();
        var choice = ResolveFrameEngine();
        var quality = DisplayedFrameMode == FrameGenerationMode.Advanced;
        var performance = DisplayedFrameMode == FrameGenerationMode.SvpFlow;
        var filterRunning = _mpvReady && !_mpv.VapourSynthFilterFailed;
        var qualityActive = quality && filterRunning &&
                            _plan is { Mode: FrameGenerationMode.Advanced } &&
                            _runningFrameMode == FrameGenerationMode.Advanced;
        var performanceActive = performance && filterRunning &&
                                _plan is { Mode: FrameGenerationMode.SvpFlow } &&
                                _runningFrameMode == FrameGenerationMode.SvpFlow;

        // The engine is a Quality setting: Performance never uses the pack, and Off
        // has nothing to choose, so the row is only there with Quality selected
        // (0.60.70).
        var show = state.Installed && quality;
        Sidebar.FrameEngineRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UiFx.RevealOnShow(Sidebar.FrameEngineRow);

        // Performance says the same thing the engine row says for Quality: a
        // finished switch reads Active, and nothing claims to run before mpv has
        // the filter (0.60.71).
        Sidebar.FrameGenModeStatusText.Visibility =
            _frameGenFailureNote is not null || performance
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (_frameGenFailureNote is { } failureNote)
        {
            // A filter that could not start is the card's own state, not a toast
            // that has gone by the time the viewer looks at it (0.60.74).
            Sidebar.FrameGenModeStatusText.Text = failureNote;
            Sidebar.FrameGenModeStatusText.Foreground = (Brush)FindResource("WarningBrush");
        }
        else if (performance)
        {
            Sidebar.FrameGenModeStatusText.Text = LocalizationService.T(performanceActive
                ? "Active · open-SVPflow is generating this film"
                : "Selected · open-SVPflow starts with Performance");
            Sidebar.FrameGenModeStatusText.Foreground = (Brush)FindResource(
                performanceActive ? "Accent2Brush" : "TextDimBrush");
        }

        if (!show)
            return;

        Sidebar.FrameEngineTorchButton.Content =
            ComputePackService.EngineLabelOf(state.InstalledRuntime);
        Sidebar.FrameEngineTorchButton.IsEnabled =
            state.InstalledRuntime != ComputePackEngine.None;
        SetModeButtonState(Sidebar.FrameEngineTorchButton, choice.IsTorch);
        SetModeButtonState(Sidebar.FrameEngineVulkanButton, !choice.IsTorch);

        // Active names the engine the filter was built with. A click that has not
        // reached mpv yet leaves the old engine named: the line follows the
        // picture, not the pointer (0.60.71).
        var runningLabel = _runningFrameEngine is { } running
            ? (running.IsTorch ? running.Label : FrameEngineResolver.VulkanLabel)
            : FrameEngineResolver.VulkanLabel;
        Sidebar.FrameEngineStatusText.Text = choice.Note
            ?? (qualityActive
                ? LocalizationService.Format("Active · {0} is generating this film", runningLabel)
                : LocalizationService.Format("Selected · {0} starts with Quality", choice.Label));
        Sidebar.FrameEngineStatusText.Foreground = (Brush)FindResource(
            choice.Note is not null ? "WarningBrush" : qualityActive ? "Accent2Brush" : "TextDimBrush");
    }

    /// <summary>
    /// The fallback control: an explicit pick in either direction, remembered.
    /// The script is regenerated and reloaded in place, so a change keeps the
    /// film running (0.60.70).
    /// </summary>
    private void FrameEngine_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents ||
            sender is not Button { CommandParameter: string engine })
        {
            return;
        }

        var wanted = engine == "vulkan" ? FrameEngine.Vulkan : FrameEngine.Torch;
        if (_settings.FrameEngine == wanted)
        {
            UpdateFramegenUi();
            return;
        }

        _settings.FrameEngine = wanted;
        _engineFellBackToVulkan = false;
        AppLog.Write("frame engine: " + wanted);
        _settingsService.Save(_settings);
        UpdateFramegenUi();
        QueueRifeRestart();
    }

    /// <summary>
    /// The compute pack row. It is drawn from what is on disk right now, not
    /// from what a previous run downloaded: a pack dropped in by hand is found
    /// the moment the card refreshes.
    /// </summary>
    private void UpdateComputePackUi()
    {
        if (_sidebar is null)
            return;

        var state = ComputePackService.Detect();
        var card = Sidebar.ComputePackCard;

        // The pack only upgrades Quality - it is a second RIFE engine, and
        // Performance never uses it - so the row is only there with Quality
        // selected (0.60.42). Detection itself is held to one answer per switch
        // by ComputePackRowOffered (0.60.44).
        //
        // An installed pack leaves the card: the row only exists to offer the
        // download, and once it is on disk the Quality engine row above already
        // names and switches what the picture runs on. Reported for a while as
        // "Installed · ROCm 10.2" with a size chip, it was a finished job still
        // sitting in the way of the next one.
        var show = ComputePackRowOffered(state.CardVisible)
            && !state.Installed
            && _settings.SmoothMotion == FrameGenerationMode.Advanced;
        if (show != _packRowShown)
        {
            _packRowShown = show;
            AppLog.Write($"compute pack row: {(show ? "shown" : "hidden")} "
                + $"(mode {ModeDisplayName(_settings.SmoothMotion)}, offered {state.CardVisible}, "
                + $"installed {state.Installed})");
        }

        card.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UiFx.RevealOnShow(card);
        if (!show)
            return;

        if (_computePackBusy)
            return; // the running download owns the row until it finishes

        // Installed carries no size: measuring an installed pack walks the whole
        // folder (562 ms here) for a number nothing needs, and the archive size is
        // the one the viewer already saw when they downloaded it (0.60.75).
        Sidebar.ComputePackSizeText.Text = state.Installed
            ? string.Empty
            : state.Asset?.SizeLabel ?? string.Empty;
        Sidebar.ComputePackStatusText.Text = state.Headline;
        Sidebar.ComputePackStatusText.Foreground = (Brush)FindResource(
            state.Installed ? "SuccessBrush" : "TextBrush");
        if (_computePackNotice is { Length: > 0 } notice)
        {
            Sidebar.ComputePackStatusText.Text = notice;
            if (_computePackNoticeIsError)
                Sidebar.ComputePackStatusText.Foreground = (Brush)FindResource("WarningBrush");
        }

        Sidebar.ComputePackWhyText.Text = state.Detail;
        Sidebar.ComputePackButton.Content = state.Asset is null
            ? "Download"
            : $"Download {state.Asset.SizeLabel}";
        Sidebar.ComputePackButton.Visibility = state.CanDownload
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!state.CanDownload)
            Sidebar.ComputePackProgress.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The offered/not-offered answer the row is allowed to act on. A flip that
    /// arrives inside <see cref="PackRowSettleMs"/> of the last decision is held
    /// and the card is asked again once the window has passed, so a mode switch
    /// can never draw the row and pull it back in the same breath - while a
    /// genuine change (a pack copied in by hand, a real single answer) still
    /// lands, a moment later.
    /// </summary>
    private bool ComputePackRowOffered(bool detected)
    {
        var now = Environment.TickCount64;
        if (detected != _packRowDetected)
        {
            if (now - _packRowDecidedAt < PackRowSettleMs)
            {
                SchedulePackRowRecheck();
                return _packRowDetected;
            }

            _packRowDecidedAt = now;
            _packRowDetected = detected;
        }

        return _packRowDetected;
    }

    private void SchedulePackRowRecheck()
    {
        _packRowSettle ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(PackRowSettleMs)
        };
        _packRowSettle.Tick -= PackRowRecheck_Tick;
        _packRowSettle.Tick += PackRowRecheck_Tick;
        _packRowSettle.Stop();
        _packRowSettle.Start();
    }

    private void PackRowRecheck_Tick(object? sender, EventArgs e)
    {
        _packRowSettle?.Stop();
        UpdateComputePackUi();
    }

    /// <summary>
    /// Fetches the pack this GPU needs. The work runs off the UI thread and the
    /// row reports bytes as they arrive; a failed or mismatched download leaves
    /// the folder untouched and says why in the row.
    /// </summary>
    private async void ComputePackDownload_Click(object sender, RoutedEventArgs e)
    {
        // The same button is the cancel while a download runs: a 1.6 GB fetch on a
        // dead line must not hold the row hostage until the app is restarted.
        if (_computePackBusy)
        {
            _computePackCancel?.Cancel();
            Sidebar.ComputePackButton.IsEnabled = false;
            Sidebar.ComputePackButton.Content = LocalizationService.T("Cancelling…");
            return;
        }

        var state = ComputePackService.Detect();
        if (!state.CanDownload || state.Asset is not { } asset)
            return;

        _computePackBusy = true;
        _computePackCancel = new CancellationTokenSource();
        var cancel = _computePackCancel;
        _computePackNotice = null;
        _computePackNoticeIsError = false;
        Sidebar.ComputePackButton.IsEnabled = true;
        Sidebar.ComputePackButton.Content = LocalizationService.T("Cancel download");
        Sidebar.ComputePackProgress.Value = 0;
        Sidebar.ComputePackProgress.Visibility = Visibility.Visible;
        Sidebar.ComputePackStatusText.Foreground = (Brush)FindResource("TextBrush");
        Sidebar.ComputePackStatusText.Text = $"Downloading · 0 MB of {asset.SizeLabel}";

        var progress = new Progress<(long Done, long Total)>(pair =>
        {
            if (pair.Total <= 0)
                return;
            var percent = Math.Clamp(pair.Done * 100.0 / pair.Total, 0, 100);
            Sidebar.ComputePackProgress.Value = percent;
            Sidebar.ComputePackStatusText.Text =
                $"Downloading · {ComputePackService.FormatBytes(pair.Done)} of " +
                $"{ComputePackService.FormatBytes(pair.Total)} · {percent:0} %";
        });

        try
        {
            var installed = await Task.Run(() => ComputePackService.DownloadAsync(
                asset, ComputePackService.PlayerFolder, progress, cancel.Token));
            AppLog.Write("compute pack: installed at " + installed);
            Sidebar.ComputePackStatusText.Text = LocalizationService.T("Installed · verified");
            // The pack is the faster engine the row offers, so it takes over the
            // moment it exists instead of waiting for a mode toggle: Auto follows
            // it, and a running Quality generator is reloaded onto it now (0.60.70).
            _engineFellBackToVulkan = false;
            UpdateFramegenUi();
            if (_settings.SmoothMotion == FrameGenerationMode.Advanced)
                QueueRifeRestart();
        }
        catch (OperationCanceledException)
        {
            AppLog.Write("compute pack: cancelled by the user; the partial archive was discarded");
            _computePackNotice = "Download cancelled · nothing was installed";
            _computePackNoticeIsError = false;
        }
        catch (Exception ex)
        {
            AppLog.Write("compute pack: download failed - " + ex.GetType().Name + ": " + ex.Message);
            _computePackNotice = "Download failed · " + ex.Message;
            _computePackNoticeIsError = true;
        }
        finally
        {
            _computePackBusy = false;
            _computePackCancel?.Dispose();
            _computePackCancel = null;
            Sidebar.ComputePackProgress.Visibility = Visibility.Collapsed;
            Sidebar.ComputePackButton.IsEnabled = true;
            ComputePackService.Refresh();
            UpdateComputePackUi();
        }
    }

    // ------------------------------------------------------------------
    // Automatic subtitles (speech recognition)
    // ------------------------------------------------------------------

    private CancellationTokenSource? _asrCts;
    private readonly List<AsrCue> _asrCues = new();
    private string? _asrCueFile;
    private string? _asrVideo;
    private bool _asrBusy;
    private bool _asrFlushRunning;
    private bool _asrAdded;
    private bool _asrDownloading;

    /// <summary>Cancels a pack download in flight; the service deletes its partial archive.</summary>
    private CancellationTokenSource? _packCts;
    private double _asrPercent;
    private DateTime _asrLastFlush = DateTime.MinValue;
    private string? _asrNotice;
    private bool _asrNoticeIsError;
    private bool _asrLanguagesBuilt;
    private bool _asrUpdatingLanguage;
    private readonly List<AsrCue> _asrPending = new();
    private TranslationSession? _translator;
    private string _asrTranslateTo = string.Empty;
    private string _asrDetected = "en";

    /// <summary>
    /// The subtitles card. Drawn from what is on disk and what is running, so it
    /// never claims a model that is not there or a pass that already stopped.
    /// </summary>
    private void UpdateAsrUi()
    {
        if (SubtitlesCard is null)
            return;

        var target = SubtitlesTranslateTarget;
        var state = AsrService.Detect(_currentFile, target);
        var model = AsrCatalog.Model;
        EnsureAsrLanguages(target);

        SetModeButtonState(SubtitlesCard.AsrOffButton, !_settings.AsrEnabled);
        SetModeButtonState(SubtitlesCard.AsrOnButton, _settings.AsrEnabled);

        // One archive carries every speech model and the translator, so the card
        // offers one download instead of a menu of them: someone trying tiers
        // does not want to fetch each one first.
        var packInstalled = SubtitlesPackService.Installed;

        // One button, two jobs: while the pack is arriving it is the cancel, the
        // same way the compute pack's row works, so a slow or mistaken download
        // never has to be waited out.
        SubtitlesCard.AsrDownloadButton.Content = _asrDownloading
            ? "Cancel download"
            : $"Download subtitles pack ({SubtitlesPackService.SizeLabel})";
        SubtitlesCard.AsrDownloadButton.Visibility = state.EnginePresent && !packInstalled &&
                                                     _settings.AsrEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;

        // One line, saying what the card is doing now rather than what it might
        // do: nothing in memory while Off, the model and its VRAM while it runs
        // (0.60.45).
        var status = _asrNotice;
        var warn = _asrNoticeIsError;
        var idle = !_settings.AsrEnabled && status is null;
        if (status is null)
        {
            if (!_settings.AsrEnabled)
                status = "Idle · No VRAM allocated";
            else if (!state.EnginePresent)
            {
                status = "Speech engine missing from this install · " + state.Detail;
                warn = true;
            }
            else if (_asrBusy)
                status = _asrPercent > 0
                    ? $"Transcribing · {model.Id} on the {AsrService.EngineLabel} · {_asrPercent:0} % · {_asrCues.Count} cues"
                    : $"Transcribing · {model.Id} on the {AsrService.EngineLabel} · {_asrCues.Count} cues";
            else if (!packInstalled)
                status = $"Pack not downloaded · one {SubtitlesPackService.SizeLabel} file holds the model " +
                         $"and the {TranslationLanguages.All.Count}-language translator";
            else
                status = $"Active · Whisper {model.Id} ({model.VramMb} MB VRAM) · " +
                         $"{TranslationLanguages.All.Count}-lang NMT · {AsrService.EngineLabel}";
        }

        SubtitlesCard.AsrStatusText.Text = status;
        SubtitlesCard.AsrStatusText.Foreground = (Brush)FindResource(
            warn ? "WarningBrush" : idle ? "TextDimBrush" : "TextBrush");
    }

    /// <summary>
    /// Starts the pass for a newly opened file when the card is On, re-uses a
    /// finished transcript instead of running the recogniser again, and does
    /// nothing at all - not one byte read, not one process - when it is Off.
    /// </summary>
    private async Task MaybeStartAsrAsync(string path, int version)
    {
        if (!_settings.AsrEnabled || version != _openVersion)
        {
            AppLog.Write($"asr: not started - on={_settings.AsrEnabled} version={version} " +
                         $"open={_openVersion}");
            return;
        }

        if (MediaFormats.IsNetworkUrl(path) || MediaFormats.IsImage(path))
            return;

        var model = AsrCatalog.Model;
        if (AsrService.EngineExe is null)
        {
            _asrNotice = "The speech engine is missing from this install";
            _asrNoticeIsError = true;
            UpdateAsrUi();
            return;
        }

        if (!AsrService.IsInstalled(model))
        {
            AppLog.Write($"asr: not started - the pack is not installed at {AsrService.ModelsFolder}");
            _asrNotice = $"Download the {SubtitlesPackService.SizeLabel} subtitles pack to transcribe this file";
            _asrNoticeIsError = false;
            UpdateAsrUi();
            return;
        }

        var cueFile = AsrService.CueFileFor(path, SubtitlesTranslateTarget);
        if (File.Exists(cueFile) && new FileInfo(cueFile).Length > 0)
        {
            AppLog.Write($"asr: reusing the saved transcript {Path.GetFileName(cueFile)}");
            _asrNotice = "Loaded the saved transcript for this file";
            _asrNoticeIsError = false;
            UpdateAsrUi();
            await AddSubtitleFileAsync(cueFile, AsrTrackTitle());
            return;
        }

        await RunAsrAsync(path, model);
    }

    /// <summary>
    /// Runs recognition in the background and shows cues as they arrive: the
    /// file grows on disk and the player re-reads it, so subtitles fill in while
    /// the film plays rather than after it ends.
    /// </summary>
    private async Task RunAsrAsync(string path, AsrModel model)
    {
        _asrCts?.Cancel();
        _asrCts?.Dispose();
        _asrCts = new CancellationTokenSource();
        var token = _asrCts.Token;

        _asrCues.Clear();
        lock (_asrPending) _asrPending.Clear();
        _asrTranslateTo = SubtitlesTranslateTarget;
        _asrCueFile = AsrService.CueFileFor(path, _asrTranslateTo);
        _asrVideo = path;
        _asrDetected = "en";
        _asrAdded = false;
        _asrFlushRunning = false;
        _asrLastFlush = DateTime.MinValue;
        _asrBusy = true;
        _asrPercent = 0;
        _asrNotice = null;
        _asrNoticeIsError = false;
        UpdateAsrUi();

        var cues = new Progress<AsrCue>(cue =>
        {
            if (token.IsCancellationRequested)
                return;

            // With a target language a cue waits for the translator and joins
            // the track once it is written in that language, so nobody reads the
            // recognised English first and the translation a moment later. This
            // queue is what TranslatePendingAsync drains, and leaving it empty
            // recognised every line of a film and never translated one.
            if (EffectiveTranslateTarget.Length > 0)
            {
                lock (_asrPending)
                    _asrPending.Add(cue);
            }
            else
            {
                AsrCueRules.Append(_asrCues, cue);
            }

            QueueAsrFlush();
        });
        var progress = new Progress<double>(percent =>
        {
            _asrPercent = percent;
            UpdateAsrUi();
        });

        try
        {
            var threads = AsrCatalog.ThreadsFor(Environment.ProcessorCount);
            var run = await AsrService.TranscribeAsync(
                path, model, threads, translateToEnglish: false, cues, progress, token);
            _asrDetected = run.Language;

            // The engine writes its word times when the pass ends, so the track
            // is built there and arrives final: timed from the words themselves
            // instead of from the segment windows that put a cue seconds before
            // the line it belonged to.
            ApplyAlignment(run.Aligned);
            await FlushAsrAsync(final: true);

            // Turning the card off cancels this pass and writes the Off line
            // itself: a result that arrives afterwards must not talk over it
            // with "stopped" or an error.
            if (!_settings.AsrEnabled)
                return;

            _asrNotice = run.Cancelled
                ? "Transcription stopped"
                                    : _asrCues.Count == 0
                        ? "No speech was found in this file"
                        : $"{_asrCues.Count} cues in {run.Elapsed.TotalSeconds:0.0} s on the " +
                      $"{AsrService.EngineLabel} · saved for this file";
        }
        catch (Exception ex)
        {
            AppLog.Write("asr: transcription failed - " + ex);
            if (_settings.AsrEnabled)
            {
                _asrNotice = "Subtitles failed · " + ex.Message;
                _asrNoticeIsError = true;
            }
        }
        finally
        {
            // Awaiting the shutdown means the worker is already stopped when the
            // card flips back to idle, and nothing is left racing it.
            var translator = _translator;
            _translator = null;
            if (translator is not null)
                await translator.DisposeAsync();
            _asrBusy = false;
            UpdateAsrUi();
        }
    }

    /// <summary>
    /// Fills the language picker once: Off first, then the 202 languages the
    /// model can produce, by name.
    /// </summary>
    private void EnsureAsrLanguages(string target)
    {
        if (SubtitlesCard is null)
            return;

        if (!_asrLanguagesBuilt)
        {
            _asrLanguagesBuilt = true;
            var items = SubtitlesCard.AsrLanguageCombo.Items;
            items.Clear();
            items.Add(OffLanguage);
            foreach (var language in TranslationLanguages.All)
                items.Add(language);
        }

        _asrUpdatingLanguage = true;
        try
        {
            SubtitlesCard.AsrLanguageCombo.SelectedItem = SubtitlesCard.AsrLanguageCombo.Items
                .Cast<TranslationLanguage>()
                .FirstOrDefault(language => string.Equals(
                    language.Code, target ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                ?? OffLanguage;
        }
        finally
        {
            _asrUpdatingLanguage = false;
        }
    }

    private static readonly TranslationLanguage OffLanguage = new("", "Off");

    /// <summary>
    /// The language automatic subtitles are written in. The user's own pick wins;
    /// until they make one it follows the interface, because a Chinese session
    /// reads Chinese subtitles and the tour already speaks Chinese there
    /// (2026-11-28). "none" is the user turning translation off on purpose, which
    /// is not the same as never having chosen.
    /// </summary>
    private string SubtitlesTranslateTarget => _settings.AsrTranslateTo switch
    {
        "none" => string.Empty,
        var picked when TranslationLanguages.IsKnown(picked) => picked!,
        _ => TranslationLanguages.ForPackId(LocalizationService.CurrentId)
    };

    /// <summary>
    /// What the track still has to be translated into, or empty when nothing
    /// does. A language the recogniser heard that is already the one asked for
    /// is no translation at all, and running the model anyway only rewrites the
    /// words the recogniser just wrote - it scored worse against a film's own
    /// subtitles than the raw transcript did. The cues exist either way, so a
    /// file with no subtitles still gets its automatic track.
    /// </summary>
    private string EffectiveTranslateTarget =>
        TranslationLanguages.IsSameLanguage(_asrDetected, _asrTranslateTo)
            ? string.Empty
            : _asrTranslateTo;

    /// <summary>
    /// A different language is a different transcript - the cue file is keyed by
    /// it - so the pass starts again for the file being watched.
    /// </summary>
    private void AsrLanguageCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_asrUpdatingLanguage || _sidebar is null)
            return;
        if (SubtitlesCard.AsrLanguageCombo.SelectedItem is not TranslationLanguage language)
            return;

        _settings.AsrTranslateTo = language.Code.Length == 0 ? "none" : language.Code;
        _settingsService.Save(_settings);
        _asrNotice = null;
        _asrNoticeIsError = false;
        UpdateAsrUi();

        if (!_settings.AsrEnabled || _asrBusy || _currentFile is null)
            return;
        if (MediaFormats.IsNetworkUrl(_currentFile) || MediaFormats.IsImage(_currentFile))
            return;

        _asrCts?.Cancel();
        _ = MaybeStartAsrAsync(_currentFile, _openVersion);
    }

    /// <summary>
    /// Cues translated per call. The worker answers a call with one line and
    /// <see cref="TranslationSession.TranslateAsync"/> waits 120 s for it, so a
    /// whole film in one call is a timeout waiting for a slower machine: the
    /// 2,643 cues of a 3 h 17 film took 80.5 s here, and a film twice as long
    /// would never have come back. 200 cues is 6 s at the 0.030 s per cue that
    /// film measured and 17 s at the 0.084 s the harness measured, so a machine
    /// several times slower than this one still answers inside the wait.
    /// </summary>
    private const int TranslateSlice = 200;

    /// <summary>
    /// Translates whatever the recogniser produced since the last flush and
    /// hands it to the cue list, in order. The batch goes through the worker a
    /// slice at a time, in order, so no single call can reach the reply timeout
    /// and a cue still lands where the recogniser put it. A failure falls back to
    /// the original words instead of dropping the cue, so a missing model never
    /// leaves a film silent and subtitle-free.
    /// </summary>
    private async Task TranslatePendingAsync(string target)
    {
        List<AsrCue> batch;
        lock (_asrPending)
        {
            if (_asrPending.Count == 0)
                return;
            batch = _asrPending.ToList();
            _asrPending.Clear();
        }

        // Cues already handed to the track, so a failure part way through adds
        // the rest untranslated rather than the whole batch twice.
        var done = 0;
        try
        {
            _translator ??= await StartTranslatorAsync();
            var calls = (batch.Count + TranslateSlice - 1) / TranslateSlice;
            if (calls > 1)
            {
                AppLog.Write($"translate: {batch.Count} cues in {calls} calls of up to " +
                             $"{TranslateSlice}");
            }

            for (var offset = 0; offset < batch.Count; offset += TranslateSlice)
            {
                var part = batch.GetRange(offset, Math.Min(TranslateSlice, batch.Count - offset));
                var raw = part.Select(cue => AsrCueRules.Normalize(cue.Text)).ToArray();
                var translated = await _translator.TranslateAsync(
                    TranslationLanguages.FromIso(_asrDetected), target, raw);
                for (var i = 0; i < part.Count; i++)
                {
                    var text = string.IsNullOrWhiteSpace(translated[i]) ? part[i].Text : translated[i];
                    AsrCueRules.Append(_asrCues, part[i] with { Text = AsrCueRules.Wrap(text) });
                }

                done = offset + part.Count;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("translate: " + ex.Message);
            for (var i = done; i < batch.Count; i++)
                AsrCueRules.Append(_asrCues, batch[i]);
            _asrNotice = "Translation failed · showing the original language";
            _asrNoticeIsError = true;
        }
    }

    private async Task<TranslationSession> StartTranslatorAsync()
    {
        var python = TranslationService.PythonExe
                     ?? throw new InvalidOperationException("the bundled Python was not found");
        if (!TranslationService.ModelInstalled)
            throw new InvalidOperationException("the translation model is not downloaded");

        AppLog.Write($"translate: starting the worker for {TranslationLanguages.NameOf(_asrTranslateTo)} " +
                     $"from {_asrDetected} on {TranslationService.ThreadsFor(Environment.ProcessorCount)} threads");
        return await TranslationSession.StartAsync(
            python, TranslationService.WorkerScript, TranslationService.ModelFolder,
            TranslationService.ThreadsFor(Environment.ProcessorCount));
    }

    /// <summary>
    /// Writes what has been recognised so far, no more than about once every
    /// two seconds: one subtitle track re-read is cheap, ten a second is not.
    /// </summary>
    private void QueueAsrFlush()
    {
        if (_asrCueFile is null || _asrFlushRunning)
            return;
        if (DateTime.UtcNow - _asrLastFlush < TimeSpan.FromMilliseconds(2000))
            return;
        _asrLastFlush = DateTime.UtcNow;
        _ = FlushAsrAsync(final: false);
    }

    /// <summary>
    /// Fills the track from the aligner's word times once the pass is done,
    /// replacing whatever the closed pass left behind. A track with a target
    /// language is queued for the translator instead, so it is written in the
    /// language the card asks for and never in English first.
    /// </summary>
    private bool ApplyAlignment(IReadOnlyList<IReadOnlyList<AsrWord>>? aligned)
    {
        if (aligned is null)
            return false;

        var built = new List<AsrCue>();
        foreach (var segment in aligned)
        {
            foreach (var cue in AsrCueRules.SplitAligned(segment))
                AsrCueRules.Append(built, cue);
        }

        if (built.Count == 0)
            return false;

        _asrCues.Clear();
        lock (_asrPending)
            _asrPending.Clear();

        if (EffectiveTranslateTarget.Length > 0)
        {
            lock (_asrPending)
                _asrPending.AddRange(built);
        }
        else
        {
            _asrCues.AddRange(built);
        }

        AppLog.Write($"asr: {built.Count} cues aligned to the engine's word times");
        return true;
    }

    private async Task FlushAsrAsync(bool final)
    {
        // Cues waiting for the translator count as work: with a target language
        // the track stays empty until the first batch comes back written, so
        // returning on an empty track would leave the translator waiting for a
        // flush that never comes.
        int waiting;
        lock (_asrPending)
            waiting = _asrPending.Count;

        if (_asrCueFile is null || (_asrCues.Count == 0 && waiting == 0) || _asrFlushRunning)
            return;

        _asrFlushRunning = true;
        try
        {
            var translate = EffectiveTranslateTarget;
            if (translate.Length > 0)
                await TranslatePendingAsync(translate);

            AsrService.WriteCueFile(_asrCueFile, _asrCues);
            if (!_mpvReady || !_asrAdded && final)
            {
                // Nothing to attach to yet: the file is written and the next
                // flush or the end of the pass will add it.
                if (!_mpvReady)
                    return;
            }

            if (!_asrAdded)
            {
                await _mpv.CommandAsync("sub-add", _asrCueFile, "select", AsrTrackTitle());
                _asrAdded = true;
                _subtitlesVisible = true;
                await _mpv.SetPropertyAsync("sub-visibility", true);
                await Task.Delay(120);
                _subtitleSid = 0;
                await UpdateSubtitleInfoAsync();
            }
            else
            {
                await _mpv.CommandAsync("sub-reload");
            }

            if (final)
            {
                UpdatePlaybackUi();
                await RefreshSubtitleTracksAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("asr: could not show the cues - " + ex.Message);
        }
        finally
        {
            _asrFlushRunning = false;
        }
    }

    private void StopAsr()
    {
        // Off means inert, and a running pack download is not inert: it is the
        // other thing the card started, so it stops with the pass.
        _packCts?.Cancel();
        _asrCts?.Cancel();
        _asrBusy = false;
        _asrPercent = 0;
        var removing = _asrAdded && _mpvReady;
        _asrAdded = false;
        _asrCues.Clear();
        lock (_asrPending) _asrPending.Clear();
        var translator = _translator;
        _translator = null;
        // Off the UI thread: the shutdown closes the worker and waits for any
        // translate still inside the gate, and this runs inside the click that
        // asked for Off.
        if (translator is not null)
            _ = Task.Run(translator.Dispose);
        _asrNotice = "Idle · No VRAM allocated";
        _asrNoticeIsError = false;
        UpdateAsrUi();

        if (removing)
            _ = RemoveAsrTrackAsync();
    }

    /// <summary>
    /// The name the automatic track carries in the subtitle menu: the language
    /// it was translated into, or that it is in the film's own language.
    /// </summary>
    private string AsrTrackTitle() => TranslationLanguages.IsKnown(SubtitlesTranslateTarget)
        ? "Automatic subtitles · " + TranslationLanguages.NameOf(SubtitlesTranslateTarget)
        : "Automatic subtitles";

    /// <summary>
    /// Rewrites the subtitle row of the info card from the tracks mpv actually
    /// has. Without this the row keeps saying "None" from the moment the file
    /// opened, while an automatic track is already drawn over the picture.
    /// </summary>
    private async Task UpdateSubtitleInfoAsync()
    {
        if (_media is null)
            return;

        var track = await GetTrackInfoAsync();
        _media.SubtitleCount = track.SubtitleCount;
        _media.SubtitleSummary = track.SubtitleSummary ?? string.Empty;
        UpdateMediaInfoUi();
    }

    /// <summary>
    /// Takes the automatic track back out and puts the card and the info row
    /// back to what the file itself has.
    /// </summary>
    private async Task RemoveAsrTrackAsync()
    {
        try
        {
            await _mpv.CommandAsync("sub-remove");
            await Task.Delay(80);
            await UpdateSubtitleInfoAsync();
            await RefreshSubtitleTracksAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("asr: could not remove the track - " + ex.Message);
        }
    }

    private async void Asr_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        var parameter = button.CommandParameter as string ?? string.Empty;
        switch (parameter)
        {
            case "off":
                _settings.AsrEnabled = false;
                StopAsr();
                break;
            case "on":
                _settings.AsrEnabled = true;
                _asrNotice = null;
                break;
            case "download":
                if (_asrDownloading)
                    _packCts?.Cancel();
                else
                    await DownloadSubtitlesPackAsync();
                return;
            default:
                return;
        }

        _settingsService.Save(_settings);
        UpdateAsrUi();

        if (!_settings.AsrEnabled)
            return;

        // Speech on is the one thing on this card that produces subtitles, so it
        // also unticks the reason nothing would be drawn: Show subtitles
        // (0.60.45).
        await ShowSubtitlesAsync();

        if (_currentFile is not null && !MediaFormats.IsNetworkUrl(_currentFile) && !_asrBusy)
            await MaybeStartAsrAsync(_currentFile, _openVersion);
    }

    /// <summary>
    /// Fetches the one pack automatic subtitles need: the speech model and the
    /// 202-language translator in a single archive. Ranged over several
    /// connections while the host allows it, verified against its published
    /// SHA-256 inside the service, so a tampered or truncated pack never lands.
    /// </summary>
    private async Task DownloadSubtitlesPackAsync()
    {
        // Nothing to fetch once the pack is in place; a stale click must not start
        // a second 758 MB transfer over an installed one.
        if (SubtitlesPackService.Installed && !_asrDownloading)
            return;

        if (AsrService.EngineExe is null)
        {
            _asrNotice = "The speech engine is missing from this install";
            _asrNoticeIsError = true;
            UpdateAsrUi();
            return;
        }

        _packCts?.Dispose();
        _packCts = new CancellationTokenSource();
        _asrDownloading = true;
        _asrNotice = null;
        _asrNoticeIsError = false;
        SubtitlesCard.AsrProgress.Value = 0;
        SubtitlesCard.AsrProgress.Visibility = Visibility.Visible;
        UpdateAsrUi();

        var startedAt = DateTime.UtcNow;
        var progress = new Progress<(long Done, long Total)>(pair =>
        {
            if (pair.Total <= 0)
                return;

            var percent = Math.Clamp(pair.Done * 100.0 / pair.Total, 0, 100);
            SubtitlesCard.AsrProgress.Value = percent;

            // Say how fast it is going, in MB/s: a long wait with only a percentage
            // cannot tell a slow line from a stuck one. This is the average over the
            // whole transfer - a windowed rate came out empty, because the UI thread
            // drains the reports in bursts shorter than the window.
            var elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;
            var speed = elapsed >= 0.4
                ? $" · {AsrCatalog.RateLabel(pair.Done / elapsed)}"
                : string.Empty;
            SubtitlesCard.AsrStatusText.Text =
                $"Downloading the subtitles pack · {ComputePackService.FormatBytes(pair.Done)} of " +
                $"{ComputePackService.FormatBytes(pair.Total)} · {percent:0} %{speed}";
        });

        var cancelled = false;
        try
        {
            await SubtitlesPackService.DownloadAsync(progress, _packCts.Token);
            _asrNotice = "Subtitles pack installed · the speech model and the translator are in place beside the player";
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            // Off already said its piece; a cancel from the button says this.
            _asrNotice = _settings.AsrEnabled
                ? "Download cancelled · nothing was installed"
                : null;
            _asrNoticeIsError = false;
            AppLog.Write("subtitles pack: download cancelled by the user");
        }
        catch (Exception ex)
        {
            AppLog.Write("subtitles pack: download failed - " + ex.Message);
            _asrNotice = "Download failed · " + ex.Message;
            _asrNoticeIsError = true;
        }
        finally
        {
            _asrDownloading = false;
            _packCts?.Dispose();
            _packCts = null;
            SubtitlesCard.AsrProgress.Visibility = Visibility.Collapsed;
            UpdateAsrUi();
        }

        // A cancelled or failed fetch must not fall through to the "download the
        // pack to transcribe this file" notice, which would hide the cancel.
        if (cancelled || _asrNoticeIsError || !_settings.AsrEnabled)
            return;

        if (_currentFile is not null && !MediaFormats.IsNetworkUrl(_currentFile) && !_asrBusy)
            await MaybeStartAsrAsync(_currentFile, _openVersion);
    }

    private static string ModeDisplayName(FrameGenerationMode mode) => mode switch
    {
        FrameGenerationMode.Advanced => "Quality",
        FrameGenerationMode.SvpFlow => "Performance",
        _ => "Off"
    };

    private void UpdateFrameGenSelectionVisuals()
    {
        // Low Power Mode gives frame generation up: the row says Off while it is
        // on, though the stored mode is still the one it comes back to (0.60.62).
        var mode = LowPowerPicture ? FrameGenerationMode.Off : DisplayedFrameMode;
        SetModeButtonState(Sidebar.FrameGenOffButton, mode == FrameGenerationMode.Off);
        SetModeButtonState(Sidebar.FrameGenAdvancedButton, mode == FrameGenerationMode.Advanced);
        SetModeButtonState(Sidebar.FrameGenSvpFlowButton, mode == FrameGenerationMode.SvpFlow);
        UpdateFrameGenModeText(mode);
        UpdateSvpFlowControls();
    }

    /// <summary>
    /// The two lines under the mode row: what the selected generator is, and
    /// what it does about scene cuts, occlusion and fast motion. Off says
    /// nothing, because there is no generator to describe (0.60.40).
    /// </summary>
    private void UpdateFrameGenModeText(FrameGenerationMode mode)
    {
        var (title, detail) = mode switch
        {
            FrameGenerationMode.SvpFlow => (
                "Open-SVPflow — Real-time optical-flow motion synthesis",
                "Scene-cut detection · Occlusion masking"),
            FrameGenerationMode.Advanced => (
                "RIFE 4.25 — Neural-network temporal frame synthesis",
                "Deep motion estimation · Artifact-free transitions"),
            _ => (string.Empty, string.Empty)
        };

        var changed = Sidebar.FrameGenModeTitleText.Text != title;
        Sidebar.FrameGenModeTitleText.Text = title;
        Sidebar.FrameGenModeDetailText.Text = detail;
        // Off has nothing to describe, but it is also where a failed filter's
        // line lives: the block stays only for that note (0.60.74).
        Sidebar.FrameGenModeText.Visibility =
            title.Length > 0 || _frameGenFailureNote is not null
                ? Visibility.Visible
                : Visibility.Collapsed;

        // Switching engine swaps the two lines in place, which read as a jump;
        // the block fades back in whenever it is a different engine (0.60.41).
        if (changed && title.Length > 0)
            UiFx.Reveal(Sidebar.FrameGenModeText, 180);
    }

    /// <summary>The selected look of a mode pill: its fill, its accent edge and its
    /// label crossfade together. <c>Tag</c> is only the memory of the last state, so
    /// a refresh that runs on every property change does not animate a selection
    /// nobody made (0.60.57).</summary>
    private static void SetModeButtonState(Button button, bool selected)
    {
        var was = button.Tag as string == "on";
        button.Tag = selected ? "on" : null;

        UiFx.Select(
            button,
            selected,
            animate: button.IsLoaded && was != selected,
            ModeFill,
            ModeOnText,
            ModeOffText,
            ModeEdge);
    }

    // Read from the palette on every paint rather than captured at startup, so a
    // theme change reaches a pill that is already on screen.
    private static Color ModeFill => ThemeService.Color("tabFill");
    private static Color ModeEdge => ThemeService.Color("accent");
    // The selected label is text, so it stays white; only surfaces took the gold.
    private static Color ModeOnText => Colors.White;
    private static Color ModeOffText => ThemeService.Color("textMuted");

    /// <summary>
    /// Which generator the shared Resolution/FPS row is editing. Both modes keep
    /// their own scale and rate, because their cost and their best settings
    /// differ - switching to SVPflow must not quietly retune Advanced.
    /// </summary>
    private bool SvpFlowActive => _settings.SmoothMotion == FrameGenerationMode.SvpFlow;

    private double TuningScale
    {
        get => RifeTuningService.ClampScale(
            SvpFlowActive ? _settings.SvpFlowScale : _settings.RifeScale);
        set
        {
            if (SvpFlowActive)
                _settings.SvpFlowScale = value;
            else
                _settings.RifeScale = value;
        }
    }

    private FrameRatePreset TuningPreset
    {
        get => SvpFlowActive ? _settings.SvpFlowRatePreset : _settings.RifeRatePreset;
        set
        {
            if (SvpFlowActive)
                _settings.SvpFlowRatePreset = value;
            else
                _settings.RifeRatePreset = value;
        }
    }

    /// <summary>
    /// Keeps the Resolution slider and the rate presets in sync with the active
    /// mode's settings, the current file and the current display refresh. A
    /// preset that cannot be presented here - 3× on a 60 Hz panel, or 4× on a
    /// 60 Hz panel - is disabled rather than hidden, so the row never reflows
    /// and the reason is one hover away. SVPflow additionally disables a rate its
    /// chosen path cannot hold at the chosen render scale.
    /// </summary>
    private void UpdateTuningControls()
    {
        var wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            Sidebar.TuningControls.Visibility = DisplayedFrameMode is
                FrameGenerationMode.Advanced or FrameGenerationMode.SvpFlow
                ? Visibility.Visible
                : Visibility.Collapsed;
            UiFx.RevealOnShow(Sidebar.TuningControls);

            var scale = TuningScale;
            Sidebar.TuningScaleSlider.Value = RifeTuningService.ScaleToSliderPosition(scale);
            UpdateTuningScaleReadout(scale);

            var options = RifePresets();
            var choice = FrameGenerationPlanner.ResolvePreset(
                options, TuningPreset, _sourceFps, RifeDisplayRefresh);

            SetRateButtons(options, choice);

            // With no source rate only Match Hz survives (it needs no multiple),
            // and claiming a fallback from 2× to it would describe a state the
            // plan is not in. Say the truth instead.
            if (_sourceFps <= 0.01)
            {
                Sidebar.TuningFpsValueText.Text = "—";
                Sidebar.TuningFpsHintText.Text = LocalizationService.T(
                    "The file's frame rate is read when playback starts · the rate is chosen then.");
                return;
            }

            if (options.Count == 0)
            {
                Sidebar.TuningFpsValueText.Text = "—";
                Sidebar.TuningFpsHintText.Text = SvpFlowActive
                    ? "No rate fits this panel · Performance plays source frames for this file."
                    : "No rate fits this panel · Quality plays source frames for this file.";
                return;
            }

            Sidebar.TuningFpsValueText.Text = choice.SourceMultiple > 0
                ? $"{choice.Rate:0.##} fps · {choice.SourceMultiple}×"
                : $"{choice.Rate:0.##} fps · display";

            var fellBack = choice.Preset != TuningPreset;
            Sidebar.TuningFpsHintText.Text = (fellBack
                ? $"{FrameGenerationPlanner.LabelOf(TuningPreset)} is not presentable on this " +
                  $"{RifeDisplayRefresh:0.##} Hz panel - using " +
                  $"{FrameGenerationPlanner.LabelOf(choice.Preset)}. "
                : string.Empty) +
                (choice.Preset == FrameRatePreset.MatchHz
                    ? "Every frame is synthesized against a fractional source rate; 2× is cheaper for the same picture."
                    : string.Empty);
        }
        finally
        {
            _suppressUiEvents = wasSuppressed;
        }
    }

    private double RifeDisplayRefresh
        => _displayModes.GetCurrent(GetDeviceName())?.RefreshHz ?? 60;

    private IReadOnlyList<RatePresetOption> RifePresets()
        => FrameGenerationPlanner.GetRatePresets(_sourceFps, RifeDisplayRefresh);

    /// <summary>
    /// Paints the four rate buttons: the chosen one carries the selected tag,
    /// the ones this panel cannot present are disabled, and each tooltip states
    /// the rate it would produce.
    /// </summary>
    private void SetRateButtons(
        IReadOnlyList<RatePresetOption> options,
        RatePresetOption choice)
    {
        SetRateButton(Sidebar.TuningRateDoubleButton, FrameRatePreset.Double, options, choice);
        SetRateButton(Sidebar.TuningRateTripleButton, FrameRatePreset.Triple, options, choice);
        SetRateButton(Sidebar.TuningRateQuadrupleButton, FrameRatePreset.Quadruple, options, choice);
        SetRateButton(Sidebar.TuningRateMatchButton, FrameRatePreset.MatchHz, options, choice);
    }

    private void SetRateButton(
        Button button,
        FrameRatePreset preset,
        IReadOnlyList<RatePresetOption> options,
        RatePresetOption choice)
    {
        var option = options.FirstOrDefault(candidate => candidate.Preset == preset);
        button.IsEnabled = option is not null;
        SetModeButtonState(button, option is not null && choice.Preset == preset);
        if (option is null)
        {
            button.ToolTip = $"{FrameGenerationPlanner.LabelOf(preset)} · not presentable on this " +
                             $"{RifeDisplayRefresh:0.##} Hz panel with this source";
            return;
        }

        button.ToolTip = preset == FrameRatePreset.MatchHz
            ? $"Exactly the display refresh · {option.Rate:0.##} fps · every frame synthesized"
            : $"{option.Multiple}× the source · {option.Rate:0.##} fps · source frames pass through";
    }

    /// <summary>
    /// Switches open-svpflow between its CPU and GPU path. Both run the same
    /// motion search; the GPU takes the rendering (and part of the search) onto
    /// the graphics card, which is what makes 4K hold its rate.
    /// </summary>
    private void SvpFlowPath_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents ||
            sender is not Button { CommandParameter: string path })
        {
            return;
        }

        var gpu = !string.Equals(path, "cpu", StringComparison.OrdinalIgnoreCase);
        if (_settings.SvpFlowUseGpu == gpu)
        {
            UpdateSvpFlowControls();
            return;
        }

        _settings.SvpFlowUseGpu = gpu;
        _settingsService.Save(_settings);
        AppLog.Write($"svpflow processor: {(gpu ? "GPU" : "CPU")}");
        UpdateSvpFlowControls();
        // The sustainable rate set changes with the path, so the shared row has
        // to be repainted as well.
        UpdateTuningControls();
        QueueRifeRestart();
    }

    /// <summary>
    /// Keeps the open-svpflow preset and processor buttons in step with the
    /// settings, and shows them only while that mode is selected.
    /// </summary>
    private void UpdateSvpFlowControls()
    {
        var wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            // The card shows the mode that is playing: after a failed start that
            // is Off, and a processor row under an Off chip would describe a
            // filter that is not running (0.60.74).
            var active = DisplayedFrameMode == FrameGenerationMode.SvpFlow;
            Sidebar.SvpFlowControls.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            UiFx.RevealOnShow(Sidebar.SvpFlowControls);
            if (!active)
                return;

            SetModeButtonState(Sidebar.FrameGenSvpGpuButton, _settings.SvpFlowUseGpu);
            SetModeButtonState(Sidebar.FrameGenSvpCpuButton, !_settings.SvpFlowUseGpu);
        }
        finally
        {
            _suppressUiEvents = wasSuppressed;
        }
    }

    /// <summary>The scale and, when the file is known, the internal frame size.</summary>
    private void UpdateTuningScaleReadout(double scale)
    {
        if (_media is { Width: >= 64, Height: >= 64 })
        {
            var (internalWidth, internalHeight) = RifeTuningService.InternalSize(
                _media.Width, _media.Height, scale);
            Sidebar.TuningScaleValueText.Text = $"{scale:0.##}× · {internalWidth}×{internalHeight}";
        }
        else
        {
            Sidebar.TuningScaleValueText.Text = $"{scale:0.##}×";
        }
    }

    private void TuningScaleSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        // While the thumb is held, only the readout follows the slider. Every
        // commit saves and restarts the generator (a new .vpy plus an mpv filter
        // reload), and a drag crosses several ticks - that was one restart per
        // tick. The release commits once, through DragCompleted.
        if (Sidebar.TuningScaleSlider.IsMouseCaptureWithin)
        {
            UpdateTuningScaleReadout(
                RifeTuningService.SliderPositionToScale(Sidebar.TuningScaleSlider.Value));
            return;
        }

        CommitTuningScale();
    }

    private void TuningScaleSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        CommitTuningScale();
    }

    private void CommitTuningScale()
    {
        TuningScale = RifeTuningService.SliderPositionToScale(Sidebar.TuningScaleSlider.Value);
        UpdateTuningControls();
        _settingsService.Save(_settings);
        QueueRifeRestart();
    }

    private void TuningRate_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents ||
            sender is not Button { CommandParameter: string preset })
        {
            return;
        }

        TuningPreset = preset switch
        {
            "triple" => FrameRatePreset.Triple,
            "quadruple" => FrameRatePreset.Quadruple,
            "match" => FrameRatePreset.MatchHz,
            _ => FrameRatePreset.Double
        };
        UpdateTuningControls();
        _settingsService.Save(_settings);
        QueueRifeRestart();
    }

    /// <summary>
    /// How a requested live filter change ended. <c>Applied</c> means mpv took
    /// the new filter, <c>Superseded</c> means a newer click owns the switch and
    /// this one must not touch the picture again, and <c>Restart</c> means the
    /// live path cannot carry this change (0.60.79).
    /// </summary>
    private enum FrameSwitchOutcome
    {
        Applied,
        Superseded,
        Restart
    }

    /// <summary>
    /// Applies a mode, scale, rate or engine change to the running generator
    /// without restarting playback. The filter is installed, replaced or
    /// removed against the frame mpv is showing, so there is no stop, no seek
    /// and no held poster: the restart path showed a frame from before the
    /// change for as long as the new instance took to warm up, which is the
    /// three-to-four second gap a mode chip used to cost (0.60.70, 0.60.71).
    ///
    /// Two limits came out of the 0.60.78 tester's log (0.60.79): a click made
    /// while a write is in flight cancels that request instead of queueing behind
    /// it, and the write itself runs off the UI thread so a playloop blocked
    /// inside the old filter cannot stall the window in one-second slices.
    /// </summary>
    private async Task<FrameSwitchOutcome> TryReloadFrameGenerationAsync()
    {
        _frameGenSwitchAbandoned = false;
        if (_plan is null || !_mpvReady)
            return FrameSwitchOutcome.Restart;

        var mode = LowPowerPicture ? FrameGenerationMode.Off : _settings.SmoothMotion;
        var plan = CreatePlan(_sourceFps, mode);
        var options = BuildMpvOptions(plan, paused: true);

        // Newest click wins. The previous request is cancelled rather than
        // queued: it is waiting on this lock and its plan is already obsolete.
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _frameGenApplyCancel, cts)?.Cancel();

        try
        {
            await _frameGenApplyLock.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return FrameSwitchOutcome.Superseded;
        }

        try
        {
            if (cts.Token.IsCancellationRequested)
                return FrameSwitchOutcome.Superseded;

            // Decided here, not before the lock: the process this is replacing is
            // the one the *previous* request just installed, so the question only
            // has an answer once that request is done. Leaving the PyTorch engine
            // is the direction the tester's log shows timing out - the `vf` write
            // that removes the filter is answered by a playloop still inside the
            // pack, so it never returns and the picture stands still. The restart
            // path costs 1.4 s there (15:16:37.485 -> 15:16:39.176) and cannot
            // wedge on the outgoing engine. Entering the pack stays live, because
            // mpv is responsive on that side of the write (0.60.79).
            if (LeavingTorchEngine(plan, options))
            {
                AppLog.Write(
                    $"frame engine: leaving {_runningFrameEngine?.Label ?? "torch"} - " +
                    "restarting mpv instead of rewriting the live filter");
                return FrameSwitchOutcome.Restart;
            }

            SetFrameGenBusy(true);

            // Silence the A/V watchdog before the filter is touched: a correction
            // it is about to apply would be measured against the chain being torn
            // down.
            _audioSyncSettleUntil = DateTime.UtcNow.AddSeconds(6);

            // Hold the clock while the filter is replaced. The old chain is torn
            // down and the new one spends up to two seconds filling its queues;
            // with the audio still running, mpv discarded the frames it had fallen
            // behind by (183 at the Torch switch) and the picture stuttered to
            // catch up. Paused, sound and picture stop together and start together
            // on the new filter, so nothing is dropped and no offset is introduced
            // (0.60.72).
            //
            // The pause state is written here, on the UI thread; only mpv I/O
            // moves to the pool below.
            var hold = !_isPaused;
            if (hold)
            {
                // Remembered before the hold overwrites it. A filter failure lands
                // while this pause is in force, and the restart that recovers from
                // it must not read it as the viewer's own pause (0.60.74).
                _pauseBeforeSwitchHold = false;
                _isPaused = true; // the watchdog's own pause check, not a UI pause
            }

            var held = DateTime.UtcNow;
            // Publish the plan before the filter is touched. A filter that cannot be
            // created is reported within milliseconds of the write, and the fallback
            // path ignores a failure when the plan says Off - publishing afterwards
            // meant the first failure of a switch was discarded (0.60.73).
            var previousPlan = _plan;
            _plan = plan;

            // Everything that talks to mpv runs on the pool. A `vf` set is only
            // answered once mpv's playloop is free, and with the continuation on
            // the dispatcher that wait became UI stalls of up to 6187 ms in the
            // tester's log. Only mpv I/O leaves the UI thread: `_plan`, `_isPaused`
            // and every field the card reads are still written here (0.60.79).
            var applyStarted = DateTime.UtcNow;
            var (result, holdLanded) = await Task.Run(async () =>
            {
                var landed = false;
                if (hold)
                {
                    var unreadable = 0;
                    for (var attempt = 0; attempt < 3; attempt++)
                    {
                        Exception? writeError = null;
                        try
                        {
                            await _mpv.SetPropertyAsync(
                                "pause", true, PlaybackResume.UnpauseWriteSeconds);
                        }
                        catch (Exception ex)
                        {
                            writeError = ex;
                        }

                        // A hold mpv never acknowledged is not a hold that raced
                        // the filter: the player is gone, and the three attempts
                        // plus their reads cost half a minute before the write
                        // that actually matters is even tried. That was measured
                        // with mpv suspended: 30 s of hold, then the apply's own
                        // timeout on top (0.60.79).
                        if (writeError is not null && PlaybackResume.IsUnresponsive(writeError))
                            return (FrameApplyResult.Unresponsive, false);

                        // Read directly rather than through the safe wrapper: a
                        // hold that never lands is worth a line, not a retry loop.
                        bool? paused;
                        try
                        {
                            paused = await _mpv.GetBoolAsync("pause");
                        }
                        catch
                        {
                            paused = null;
                        }

                        if (paused == true)
                        {
                            landed = true;
                            break;
                        }

                        if (paused is null && ++unreadable >= PlaybackResume.MaxUnreadableReads)
                            return (FrameApplyResult.Unresponsive, false);

                        await Task.Delay(40);
                    }
                }

                var apply = await _mpv.ApplyFrameGenerationAsync(options, cts.Token);
                return (apply, landed);
            });

            // The IPC write is not the whole wait: it splits "mpv took the
            // command" from "the picture is running again" in the resume line
            // below, and names the thread it ran on.
            AppLog.Write($"framegen apply: {plan.Mode} vf written in "
                + $"{(DateTime.UtcNow - applyStarted).TotalMilliseconds:0} ms · off the UI thread");

            if (hold && !holdLanded)
                AppLog.Write($"framegen hold: {plan.Mode} mpv did not confirm the pause; applying anyway");

            if (result == FrameApplyResult.Cancelled)
            {
                AppLog.Write($"framegen apply: {plan.Mode} superseded before it reached mpv");
                _plan = previousPlan;
                if (hold)
                {
                    _pauseBeforeSwitchHold = null;
                    _isPaused = false;
                    await EnsureRunningAsync(false);
                }

                return FrameSwitchOutcome.Superseded;
            }

            if (result != FrameApplyResult.Applied)
            {
                _plan = previousPlan;
                var unresponsive = result == FrameApplyResult.Unresponsive;
                if (hold)
                {
                    _pauseBeforeSwitchHold = null;
                    _isPaused = false;
                    // Nothing to resume on a player that stopped answering: the
                    // attempt would only pay another timeout before the restart
                    // that is already decided (0.60.79).
                    if (!unresponsive)
                    {
                        var resume = await EnsureRunningAsync(
                            false, "Playback did not resume \u00b7 restarting");
                        unresponsive |= resume == ResumeOutcome.Unresponsive;
                    }
                }

                if (unresponsive)
                {
                    // mpv stopped answering. Writing again only pays the same
                    // timeout: the caller's restart is the way back (0.60.79).
                    AppLog.Write(
                        $"framegen apply: {plan.Mode} never answered - restarting mpv");
                }

                return FrameSwitchOutcome.Restart;
            }

            _runningFrameMode = plan.Mode;
            _runningFrameEngine = plan.Mode == FrameGenerationMode.Advanced
                ? options.RifeEngine
                : null;

            // A newer click arrived while this write was in mpv. The filter did
            // land, so the running state above is the truth and the waiting
            // request decides against it; but this one must not publish the
            // switch as final, and it must not leave the clock held for a resume
            // it is no longer going to report.
            if (cts.Token.IsCancellationRequested)
            {
                AppLog.Write($"framegen apply: {plan.Mode} landed, superseded by a newer switch");
                if (hold)
                {
                    _pauseBeforeSwitchHold = null;
                    _isPaused = false;
                    await EnsureRunningAsync(false);
                }

                return FrameSwitchOutcome.Superseded;
            }

            // The timeline never moved, so any correction carried in from before
            // the rebuild no longer describes this playback - and the seconds the
            // new filter spends filling its queues read as a huge A/V offset. Drop
            // the correction, keep the watchdog quiet through the warm-up, and let
            // it judge a settled picture (0.60.71).
            _appliedAudioDelay = 0;
            _audioSyncSettleUntil = DateTime.UtcNow.AddSeconds(6);
            // Off the UI thread for the same reason as the apply: on the tester's
            // machine this write was where a five-second stall showed up (0.60.74,
            // 0.60.79).
            await Task.Run(async () =>
            {
                try
                {
                    await _mpv.SetPropertyAsync("audio-delay", AudioDelaySeconds);
                }
                catch
                {
                    // mpv is between commands; the next launch carries the value.
                }
            });

            var engine = plan.Mode switch
            {
                FrameGenerationMode.Advanced => options.RifeEngine.Label,
                FrameGenerationMode.SvpFlow => "open-SVPflow",
                _ => "off"
            };

            // mpv disables a filter it cannot create a few milliseconds after it
            // accepts the write, so the verdict is taken here rather than straight
            // after the write: a switch whose filter failed is recovered by the
            // fallback, and resuming into that restart is what produced the 0.60.73
            // "resume" and "live" lines after the failure had been reported. On a
            // 5 s stall the audio-delay write above is where the wait happens, so
            // nothing extra is added to a switch that works (0.60.74).
            if (_mpv.VapourSynthFilterFailed || _frameGenSwitchAbandoned)
            {
                _frameGenSwitchAbandoned = true;
                AppLog.Write($"framegen switch abandoned: {plan.Mode} failed on start");
                return FrameSwitchOutcome.Restart;
            }

            if (hold)
            {
                _pauseBeforeSwitchHold = null;
                _isPaused = false;
                var resume = await EnsureRunningAsync(
                    false, "Playback did not resume \u00b7 press Play to continue");
                AppLog.Write(
                    $"framegen resume: {plan.Mode} ready after " +
                    $"{(DateTime.UtcNow - held).TotalMilliseconds:0} ms" +
                    (resume == ResumeOutcome.Confirmed ? string.Empty : $" · {resume}"));

                // The filter is up but mpv never confirmed playback. Retrying the
                // write is what cost the tester 30 s; a restart reads the pause
                // state back from a process that answers (0.60.79).
                if (resume == ResumeOutcome.Unresponsive)
                    return FrameSwitchOutcome.Restart;
            }

            _frameGenFailureNote = null;
            AppLog.Write(
                $"framegen live: {plan.Mode} · target {plan.DisplayFps:0.##} fps · " +
                (plan.Mode == FrameGenerationMode.Advanced ? $"scale {plan.RifeScale:0.##} · " : string.Empty) +
                $"engine {engine}");
            UpdateMediaInfoUi();
            UpdateFramegenUi();
            return FrameSwitchOutcome.Applied;
        }
        finally
        {
            _frameGenApplyLock.Release();
        }
    }

    /// <summary>
    /// True when the process running now is on the PyTorch engine and the new
    /// plan is not. Only that direction restarts: entering the pack is answered
    /// by a responsive mpv, while the write that removes its filter is answered
    /// by a playloop that is still inside the pack - the 10-52 s the tester's
    /// 0.60.78 log spent on a frozen picture (0.60.79).
    /// </summary>
    private bool LeavingTorchEngine(FrameGenerationPlan plan, MpvOptions options)
    {
        var liveTorch = _runningFrameMode == FrameGenerationMode.Advanced &&
                        _runningFrameEngine is { IsTorch: true };
        if (!liveTorch)
            return false;

        return plan.Mode != FrameGenerationMode.Advanced || !options.RifeEngine.IsTorch;
    }

    private void QueueRifeRestart()
    {
        if (_currentFile is null)
        {
            UpdateFramegenUi();
            return;
        }

        _framegenDebounce.Stop();
        _framegenDebounce.Start();
    }

    private void FrameGenMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents ||
            sender is not Button { CommandParameter: string mode })
        {
            return;
        }

        SetFrameGenerationMode(mode switch
        {
            "advanced" => FrameGenerationMode.Advanced,
            "svpflow" => FrameGenerationMode.SvpFlow,
            _ => FrameGenerationMode.Off
        });
    }

    private void SetFrameGenerationMode(FrameGenerationMode mode)
    {
        // Choosing a generator Low Power Mode gives up turns the mode off, before the
        // equality check: the row already reads Off while it is held, so picking the
        // stored mode is still the user asking for it (0.60.62). A share viewer's own
        // picture setting holds the same chain and cannot be lifted from here, so that
        // click changes nothing and says why (0.60.65).
        if (mode != FrameGenerationMode.Off && !LeaveLowPower("frame generation"))
        {
            ExplainSharePictureHold();
            UpdateFramegenUi();
            return;
        }

        // The card showed Off after a filter failed on this film, so the mode
        // that is stored reads as a fresh choice: it clears the failure and
        // rebuilds, instead of the no-op the equality check would make it
        // (0.60.74).
        if (_frameGenFailureNote is not null)
        {
            _frameGenFailureNote = null;
            if (_settings.SmoothMotion == mode)
            {
                AppLog.Write($"frame generation retry: {mode}");
                UpdateFramegenUi();
                SetFrameGenBusy(true);
                _framegenDebounce.Stop();
                _framegenDebounce.Start();
                return;
            }
        }

        if (_settings.SmoothMotion == mode)
        {
            UpdateFramegenUi();
            return;
        }

        _settings.SmoothMotion = mode;
        // Engaging SVPflow starts on the 2× presentation rate - the rate a fresh
        // install (or a settings/cache reset) should land on the first time the
        // card is used.
        if (mode == FrameGenerationMode.SvpFlow)
            _settings.SvpFlowRatePreset = FrameRatePreset.Double;
        AppLog.Write($"frame generation mode: {mode}");

        // The whole card follows the chip at once, file or not. Only the picture
        // rebuild waits for the debounce; leaving the card to the restart meant
        // the compute-pack and engine rows appeared (or vanished) a second later
        // from an unrelated refresh, and on one switch they were drawn and taken
        // back again (0.60.44).
        UpdateFramegenUi();

        // The chips have already moved, so the wait needs a shape of its own: the
        // filter rebuild that follows is a second or two of frozen picture in
        // mpv, with nothing on the card to say so.
        SetFrameGenBusy(_currentFile is not null);
        _framegenDebounce.Stop();
        _framegenDebounce.Start();
    }

    /// <summary>
    /// The thin bar under the Frame Generation chips while a switch is in
    /// flight. The rebuild happens inside mpv - it starts the engine and fills
    /// its queues - so there is no fraction to report; it is up for as long as
    /// the switch is, the same indeterminate bar the shader compile uses.
    /// </summary>
    private void SetFrameGenBusy(bool busy)
    {
        if (_sidebar is null)
            return;

        Sidebar.FrameGenBusyProgress.Visibility = busy
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdatePlaybackUi()
    {
        UpdateCursorPoll();
        var hasMedia = _currentFile is not null;
        PlayPauseButton.IsEnabled = hasMedia;
        BackButton.IsEnabled = hasMedia;
        ForwardButton.IsEnabled = hasMedia;
        PreviousVideoButton.IsEnabled =
            hasMedia && FolderVideos.Sibling(_folderVideos, _currentFile, -1) is not null;
        NextVideoButton.IsEnabled =
            hasMedia && FolderVideos.Sibling(_folderVideos, _currentFile, 1) is not null;
        UpdateAutoplayUi();
        SubtitleButton.IsEnabled = hasMedia;
        TrimButton.IsEnabled = hasMedia && !_shareClientMode;
        TrimExportButton.IsEnabled = hasMedia && !_shareClientMode;
        // Sharing can also start a viewer with nothing loaded, so the button is
        // never gated on media; only photo mode has no share to offer.
        ShareButton.IsEnabled = !_photoMode;
        UpdateShareButtonUi();
        SeekSlider.IsEnabled = hasMedia;

        // Crossfaded, not swapped: the play triangle and the pause bars turn as
        // they trade places (0.60.53).
        if (_isPaused)
        {
            UiFx.ShowGlyph(PlayGlyph, PauseGlyph);
            UiFx.ShowGlyph(LookPlayGlyph, LookPauseGlyph);
        }
        else
        {
            UiFx.ShowGlyph(PauseGlyph, PlayGlyph);
            UiFx.ShowGlyph(LookPauseGlyph, LookPlayGlyph);
        }
        PlayPauseButton.ToolTip = _isPaused ? "Play (Space)" : "Pause (Space)";
        MuteButton.Content = _settings.Muted ? "\uE74F" : "\uE767";
        MuteButton.ToolTip = _settings.Muted
            ? $"Unmute ({GetShortcut("mute")})"
            : $"Mute ({GetShortcut("mute")})";
        SubtitleButton.ToolTip = $"Subtitles · {GetShortcut("subtitles")} toggles visibility";
        FullscreenButton.ToolTip = $"Fullscreen ({GetShortcut("fullscreen")})";
        UpdateHwdecButton();
        UpdatePlayhead();
        SubtitleButton.Foreground = _subtitlesVisible
            ? (Brush)FindResource("Accent2Brush")
            : (Brush)FindResource("TextMutedBrush");
    }

    /// <summary>
    /// The Autoplay switch is one label with two states, never a checkbox: on
    /// reads in the accent colour, off in the same muted grey as the transport
    /// icons it sits beside. It stays enabled without media so the preference
    /// can be set before a film is opened.
    /// </summary>
    private void UpdateAutoplayUi()
    {
        AutoplayButton.Foreground = _settings.AutoplayNext
            ? (Brush)FindResource("Accent2Brush")
            : (Brush)FindResource("TextMutedBrush");
        AutoplayButton.ToolTip = _settings.AutoplayNext
            ? "Autoplay on: the next video in this folder starts when this one ends"
            : "Autoplay off: the next video in this folder does not start by itself";
    }

    private void UpdateSharpnessText()
    {
        // On an upscaled title the box shows what the chain uses next to what the
        // slider asked for, because the two differ there.
        var sharpness = CurrentSharpness;
        Sidebar.SharpnessValueText.Text = sharpness != _settings.FsrSharpness
            ? string.Create(CultureInfo.InvariantCulture, $"{sharpness} of {_settings.FsrSharpness}")
            : sharpness.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatHwdec(string? hwdec)
    {
        if (string.IsNullOrWhiteSpace(hwdec) || hwdec.Equals("no", StringComparison.OrdinalIgnoreCase))
            return "Software";
        if (hwdec.Contains("d3d11", StringComparison.OrdinalIgnoreCase))
            return "D3D11VA";
        if (hwdec.Contains("dxva", StringComparison.OrdinalIgnoreCase))
            return "DXVA2";
        if (hwdec.Contains("nvdec", StringComparison.OrdinalIgnoreCase) ||
            hwdec.Contains("cuda", StringComparison.OrdinalIgnoreCase))
            return "NVDEC";
        if (hwdec.Contains("vaapi", StringComparison.OrdinalIgnoreCase))
            return "VAAPI";
        if (hwdec.Contains("videotoolbox", StringComparison.OrdinalIgnoreCase))
            return "VideoToolbox";
        return hwdec;
    }

    private void Mpv_EventReceived(object? sender, MpvEventEventArgs e)
    {
        switch (e.Name)
        {
            case "file-loaded":
                if (_fileLoadedTcs is { } loaded)
                {
                    loaded.TrySetResult(true);
                    return;
                }

                // file-loaded is raised on the IPC reader thread; all player
                // state below is owned by the UI thread.
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_shuttingDown || _expectingFileLoad || _externalOpenScheduled)
                        return;

                    // A playlist advancing to its next entry also raises
                    // file-loaded. Reopening that entry would end playlist
                    // playback, so only refresh the media info instead.
                    if (_currentFile is { } current && MediaFormats.IsPlaylist(current))
                    {
                        _ = RefreshPlaylistEntryAsync();
                        return;
                    }

                    _externalOpenScheduled = true;
                    _ = HandleExternalFileLoadedAsync();
                }));
                break;

            case "end-file":
                HandleEndFile(e.Data);
                break;

            case "client-message":
                HandleClientMessage(e.Data);
                break;
        }
    }

    private void HandleEndFile(JsonElement data)
    {
        var reason = GetString(data, "reason");
        if (reason == "error")
        {
            var error = GetString(data, "error") ?? "unknown error";
            _fileLoadedTcs?.TrySetException(new MpvException("mpv could not open the file: " + error));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_shuttingDown && !_isBusy)
                    ShowStatus("Playback error: " + error, isError: true);
            }));
        }
        else if (reason == "eof")
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _atEnd = true;
                AutoplayIfEnabled();
            }));
        }
    }

    /// <summary>
    /// Starts the folder's next video when one ends, but only while Autoplay is
    /// on and there is a neighbour to take. The checks mirror the Next button's
    /// own: no photo mode, no Trim Mode (its marks and export dialog belong to
    /// the clip that just ended), no playlist (mpv advances those itself) and no
    /// open in flight. Off is the resting state, so an ended film stays on its
    /// last frame exactly as before.
    /// </summary>
    private void AutoplayIfEnabled()
    {
        if (!_settings.AutoplayNext || _shuttingDown || _isBusy || _photoMode || _trimMode)
            return;
        if (_currentFile is not { } ended || MediaFormats.IsPlaylist(ended))
            return;
        if (FolderVideos.Sibling(_folderVideos, ended, 1) is not { } next)
            return;

        AppLog.Write("autoplay: next video is " + next);
        _ = OpenMediaAsync(next);
    }

    private void HandleClientMessage(JsonElement data)
    {
        if (!data.TryGetProperty("args", out var argsElement) ||
            argsElement.ValueKind != JsonValueKind.Array)
            return;

        var args = argsElement.EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();

        if (args.Length < 2 || args[0] != "savitar-key")
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_shuttingDown)
                HandleMpvKeyCommand(args[1]);
        }));
    }

    private void HandleMpvKeyCommand(string command)
    {
        switch (command)
        {
            case "fullscreen":
                ToggleFullscreen();
                break;
            case "escape":
                if (_isFullscreen)
                    ExitFullscreen();
                break;
            case "open":
                _ = PickAndOpenAsync();
                break;
            case "context-menu":
                ShowVideoMenu();
                break;
            default:
                ExecuteShortcut(command);
                break;
        }
    }

    private void Mpv_PropertyChanged(object? sender, MpvPropertyChangedEventArgs e)
    {
        if (!_mpvReady || _shuttingDown)
            return;

        Dispatcher.BeginInvoke(new Action(() => ApplyMpvProperty(e)));
    }

    private void ApplyMpvProperty(MpvPropertyChangedEventArgs e)
    {
        switch (e.Name)
        {
            case "time-pos":
                if (TryGetDouble(e.Data, out var position))
                {
                    _lastTimePos = position;
                    if (_trimMode && _trimOut is double trimEnd &&
                        position >= trimEnd - 0.001 && !_trimOutReached)
                    {
                        _trimOutReached = true;
                        _ = StopAtTrimOutAsync(trimEnd);
                    }
                    if (_duration <= 0.05 || position < _duration - 0.5)
                        _atEnd = false;
                    if (_userSeeking)
                        return;

                    var now = DateTime.UtcNow;
                    if (now - _lastTimeUiUpdate < TimeSpan.FromMilliseconds(50))
                        return;
                    _lastTimeUiUpdate = now;
                    UpdateTimeUi(position);
                }
                break;

            case "audio-params/channel-count":
                // The chain's own count, which is what the per-speaker EQ
                // addresses. It arrives once mpv has audio decoding, i.e. after
                // the open's probe has already asked for it and got nothing - so
                // without this the selector stayed a one-item list for every
                // film, and a saved speaker curve could never be edited again
                // (2026-12-01).
                if (TryGetInt(e.Data, out var chainChannels))
                    UpdateAudioChannels(chainChannels);
                break;

            case "duration":
                if (TryGetDouble(e.Data, out var duration))
                {
                    _duration = Math.Max(0, duration);
                    _seekMaximum = 0;
                    UpdateTimeUi(_lastTimePos);
                }
                break;

            case "pause":
                if (_ignorePauseEvents)
                    break;
                if (TryGetBool(e.Data, out var paused))
                {
                    _isPaused = paused;
                    UpdatePlaybackUi();
                    // Republish at once: a viewer waiting on this pause should
                    // stop now, not on the next quarter-second sample.
                    if (_shareServer is not null)
                        _ = SampleSharePositionAsync();
                }
                break;

            case "volume":
                if (TryGetDouble(e.Data, out var volume))
                {
                    // mpv is the authority here (wheel steps go through it), so a
                    // level that differs from ours is a change worth announcing.
                    var volumeChanged = Math.Abs(_settings.Volume - volume) >= 0.5;
                    _settings.Volume = Math.Clamp(volume, 0, 150);
                    _updatingVolumeSlider = true;
                    try
                    {
                        VolumeSlider.Value = _settings.Volume;
                    }
                    finally
                    {
                        _updatingVolumeSlider = false;
                    }
                    UpdateVolumeReadout();
                    if (volumeChanged)
                        ShowVolumeNotice();
                    UpdatePlaybackUi();
                }
                break;

            case "speed":
                if (TryGetDouble(e.Data, out var speed) && speed > 0.01)
                {
                    // A catch-up nudge is this app's own doing. Adopting it as
                    // the viewer's speed made each poll build on the previous
                    // nudge, so a shared film ran 0.77x one second and 1.37x the
                    // next while the rule allows 10 % - a permanent speed wobble,
                    // heard as continuous judder (0.60.19).
                    if (_shareClientMode && Math.Abs(speed - _shareAppliedSpeed) < 0.02)
                        break;

                    _settings.PlaybackSpeed = Math.Clamp(Math.Round(speed * 20) / 20, 0.25, 4.0);
                    UpdateSpeedButtonText();
                    UpdateSpeedFanSelection();
                }
                break;

            case "mute":
                if (TryGetBool(e.Data, out var muted))
                {
                    _settings.Muted = muted;
                    UpdatePlaybackUi();
                }
                break;

            case "sub-visibility":
                if (TryGetBool(e.Data, out var subtitlesVisible))
                {
                    _subtitlesVisible = subtitlesVisible;
                    UpdatePlaybackUi();
                }
                break;

            case "eof-reached":
                if (TryGetBool(e.Data, out var eof) && eof)
                    _atEnd = true;
                break;

            case "cache-buffering-state":
                // 100 means mpv is reading ahead of the source. A share that
                // falls under it is waiting on the network, which is a cause of
                // late frames no engine counter on this machine can show.
                if (TryGetDouble(e.Data, out var buffering))
                    _cacheBufferingPercent = Math.Clamp(buffering, 0, 100);
                break;

            case "hwdec-current":
                if (TryGetString(e.Data, out var hwdec) && _media is not null)
                {
                    _media.Hwdec = hwdec;
                    UpdateMediaInfoUi();
                }
                break;

            case "video-params":
                if (e.Data is { } videoParams &&
                    videoParams.ValueKind == JsonValueKind.Object &&
                    _media is not null)
                {
                    if (videoParams.TryGetProperty("w", out var widthElement) &&
                        widthElement.TryGetInt32(out var width))
                        _media.Width = width;
                    if (videoParams.TryGetProperty("h", out var heightElement) &&
                        heightElement.TryGetInt32(out var height))
                        _media.Height = height;

                    // The HDR card names Dolby Vision from this, and the media panel
                    // shows it, so it is taken from the live frames too: the matrix
                    // can arrive after the open has already drawn the card.
                    if (videoParams.TryGetProperty("colormatrix", out var matrixElement) &&
                        matrixElement.ValueKind == JsonValueKind.String)
                    {
                        var matrix = matrixElement.GetString() ?? string.Empty;
                        if (!string.Equals(_media.ColorMatrix, matrix, StringComparison.OrdinalIgnoreCase))
                            _media.ColorMatrix = matrix;
                    }

                    if (videoParams.TryGetProperty("primaries", out var primariesElement) &&
                        primariesElement.ValueKind == JsonValueKind.String)
                        _media.Primaries = primariesElement.GetString() ?? string.Empty;

                    if (videoParams.TryGetProperty("gamma", out var gammaElement) &&
                        gammaElement.ValueKind == JsonValueKind.String)
                    {
                        _media.Gamma = gammaElement.GetString() ?? string.Empty;
                        var hdr = HdrCorrectionService.IsHdrTransfer(gammaElement.GetString());
                        if (hdr != _hdrContent)
                        {
                            _hdrContent = hdr;
                            if (!_isBusy && _mpvReady)
                            {
                                _ = ApplyHdrAsync();
                                _ = ApplyUpscaleAsync();
                            }
                        }
                    }

                    UpdateMediaInfoUi();
                    UpdateHdrStatus();
                }
                break;
        }
    }

    private void Mpv_ProcessExited(object? sender, EventArgs e)
    {
        if (_shuttingDown)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_shuttingDown)
                return;

            // An abnormal exit is kept as a bug report rather than a line: the
            // exit code, the generation settings in force, the exact filter
            // script and mpv's last output, beside the WER dump it produced.
            // A video output that never opened is a backend failure, not a bug
            // report: switch to d3d11 and replay, and only report a dead player
            // when the second backend fails too. The message is mpv's own, so a
            // real crash (which never prints it) still gets the dump below.
            if (_mpv.RecentOutput.Contains("Error opening/initializing the selected video_out",
                    StringComparison.OrdinalIgnoreCase) &&
                TryGpuFallback("mpv could not open its video output"))
                return;

            var exitCode = _mpv.LastExitCode;
            var crashReport = exitCode != 0
                ? CrashDumpService.WriteCrashReport(
                    exitCode, _settings, AppLog.FilePath, _mpv.RecentOutput)
                : null;
            // Windows writes its mini dump after mpv is gone, so the report goes
            // out at once and names the dump when it lands.
            if (crashReport is not null)
                CrashDumpService.WatchForDump(crashReport);
            var reason = exitCode != 0
                ? $"mpv exited unexpectedly (0x{unchecked((uint)exitCode):X8})"
                : "mpv exited unexpectedly";
            AppLog.Write(reason +
                         (crashReport is null ? string.Empty : " · report " + crashReport.Path));
            DiagnosticsService.AppendEvent(reason, _settings, AppLog.FilePath);
            _mpvReady = false;
            VideoHost.DetachMpvChild();
            ShowVideoSurface(false);
            ShowStatus(reason, isError: true);
        }));
    }

    /// <summary>
    /// The GPU ran out of memory while the picture was being made. It is worth
    /// one line per playback even though mpv recovers: on the 2026-11-27 report
    /// another application on the same GPU kept restarting while Quality was on,
    /// which is what a lost device looks like from outside, and the only record
    /// of it lived in <c>mpv.log</c>'s rolling tail. The status line names the one
    /// lever the card already has.
    /// </summary>
    private void Mpv_DeviceMemoryExhausted(object? sender, EventArgs e)
    {
        if (_shuttingDown)
            return;

        AppLog.Write("gpu: Vulkan device memory exhausted - " + (_mpv.DeviceMemoryError ?? "vkAllocateMemory failed"));
        AppLog.Write("gpu: other applications rendering on this GPU can lose their device and restart while it lasts");

        Dispatcher.BeginInvoke(new Action(() =>
            ShowStatus("GPU is out of memory · lower Frame Generation resolution")));
    }

    private void Mpv_VapourSynthFilterCreationFailed(object? sender, EventArgs e)
    {
        if (_shuttingDown)
            return;

        // A live switch waiting on the filter it just applied reads this before
        // it resumes the clock: the failure it caused is the fallback's to
        // recover from (0.60.74).
        _frameGenSwitchAbandoned = true;

        // The failure can arrive while the initial load is still publishing its
        // plan, or later during playback. The lifecycle lock serializes both
        // cases, and the plan check prevents a stale event from interrupting a
        // newer Off session.
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await FallbackFromFilteredModeAsync();
            }
            catch (Exception ex)
            {
                AppLog.Write("frame-generation fallback failed: " + ex);
                HideVideoLoading();
                if (!_shuttingDown)
                    ShowStatus("Could not restart without frame generation: " + ex.Message, isError: true);
            }
        }));
    }

    private async Task FallbackFromFilteredModeAsync()
    {
        if (_shuttingDown)
            return;

        await _lifecycleLock.WaitAsync();
        try
        {
            if (_shuttingDown || _plan is null ||
                _plan.Mode is not (FrameGenerationMode.Advanced or
                                    FrameGenerationMode.SvpFlow) ||
                _currentFile is null)
            {
                return;
            }

            var file = _currentFile;
            var failedMode = _plan.Mode;
            _isBusy = true;
            // The same capture the settings restart uses: a filter failure can
            // arrive after the film has run out - mpv is paused on the last
            // frame then, not stopped by the viewer - and this restart used to
            // read that pause at face value and reopen the file frozen (0.60.4).
            var (position, paused) = await CaptureRestartStateAsync();

            // Read once, then forgotten: every later restart judges the viewer's
            // pause from mpv itself (0.60.74).
            _pauseBeforeSwitchHold = null;

            // A filter that fails to start is retried once on the bundled
            // Vulkan plugin before giving up on generation altogether: the
            // pack is optional, so a broken or mismatched one must cost the
            // faster engine, not frame generation.
            var failedEngine = ResolveFrameEngine();
            if (failedMode == FrameGenerationMode.Advanced &&
                failedEngine.IsTorch && !_engineFellBackToVulkan)
            {
                _engineFellBackToVulkan = true;
                AppLog.Write($"{failedEngine.Label} engine failed to start " +
                             $"({_mpv.VapourSynthError ?? "unknown"}); retrying Quality on Vulkan");
                ShowStatus(
                    $"{failedEngine.Label} could not start. Quality is retrying on Vulkan.",
                    isError: true);
                await CaptureRestartPosterAsync();
                await StartPlaybackAsync(file, _plan with
                {
                    Note = $"{failedEngine.Label} could not start · Quality is on Vulkan"
                }, position, paused);
                return;
            }

            AppLog.Write($"{failedMode} frame generation failed: " + (_mpv.VapourSynthError ?? "unknown"));
            // mpv prints the VapourSynth exception before it disables the filter
            // and reports nothing else, so without its own last lines a failure
            // report says "could not start" with no cause in it (0.60.19).
            AppLog.Write("mpv output at the failure:" + Environment.NewLine + _mpv.RecentOutput);
            // The toast is gone in four seconds; the card carries the same fact
            // until the viewer picks a mode again (0.60.74).
            _frameGenFailureNote =
                $"{ModeDisplayName(failedMode)} could not start · playing source frames";
            ShowStatus(
                $"{ModeDisplayName(failedMode)} frame generation could not start. Playing source frames.",
                isError: true);
            var fallback = CreatePlan(
                _plan.SourceFps,
                FrameGenerationMode.Off) with
            {
                Note = $"{ModeDisplayName(failedMode)} could not start · playing source frames"
            };
            await CaptureRestartPosterAsync();
            await StartPlaybackAsync(file, fallback, position, paused);
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    private async Task HandleExternalFileLoadedAsync()
    {
        try
        {
            await Task.Delay(120);
            var path = await GetStringSafeAsync("path");
            if (string.IsNullOrWhiteSpace(path))
                return;

            // mpv may already have loaded the dropped file on its own. Reopen it
            // through the normal path so upscaling and frame generation are applied.
            await OpenMediaAsync(path);
        }
        catch (Exception ex)
        {
            if (!_shuttingDown)
                ShowStatus("Could not open dropped file: " + ex.Message, isError: true);
        }
        finally
        {
            _externalOpenScheduled = false;
        }
    }

    private async Task RefreshPlaylistEntryAsync()
    {
        if (_currentFile is null || !MediaFormats.IsPlaylist(_currentFile))
            return;

        var version = _openVersion;
        try
        {
            await Task.Delay(150);
            if (_shuttingDown || version != _openVersion || _isBusy)
                return;

            var entry = await GetStringSafeAsync("path");
            if (string.IsNullOrWhiteSpace(entry))
                return;

            var info = await ReadMediaInfoAsync(entry);
            if (_shuttingDown || version != _openVersion)
                return;

            _media = info;
            _sourceFps = info.Fps;
            _duration = info.Duration;
            _seekMaximum = 0;
            UpdateMediaInfoUi();
            // The card's stream: line comes from these reads, so it is refreshed
            // here rather than waiting for the next video-params event, which the
            // probe-only path never raises.
            UpdateHdrStatus();
            UpdateTimeUi(_lastTimePos);
            UpdatePlaybackUi();
        }
        catch (Exception ex)
        {
            AppLog.Write("playlist entry refresh failed: " + ex.Message);
        }
    }

    private async Task<MediaInfo> ReadMediaInfoAsync(string path)
    {
        var info = new MediaInfo { Path = path };

        // One round of overlapping reads rather than a dozen serialised ones:
        // mpv answers each command as soon as its main thread is free, so the
        // whole set costs about as much as its slowest member. It matters here
        // because these reads happen right after the file loads, while the
        // filter chain is still producing its first frames.
        var widthTask = GetIntSafeAsync("video-params/w");
        var heightTask = GetIntSafeAsync("video-params/h");
        var fpsTask = GetDoubleSafeAsync("container-fps");
        var durationTask = GetDoubleSafeAsync("duration");
        var gammaTask = GetStringSafeAsync("video-params/gamma");
        var hwdecTask = GetStringSafeAsync("hwdec-current");
        var matrixTask = GetStringSafeAsync("video-params/colormatrix");
        var primariesTask = GetStringSafeAsync("video-params/primaries");
        var rangeTask = GetStringSafeAsync("video-params/colorlevels");
        var trackTask = GetTrackInfoAsync();
        var audioChannelsTask = GetIntSafeAsync("audio-params/channel-count");
        var pixelFormatTask = GetStringSafeAsync("video-params/pixelformat");

        await Task.WhenAll(widthTask, heightTask, fpsTask, durationTask,
                           gammaTask, hwdecTask, matrixTask, primariesTask, rangeTask,
                           trackTask, audioChannelsTask, pixelFormatTask);

        info.Width = widthTask.Result ?? 0;
        info.Height = heightTask.Result ?? 0;
        // container-fps only, never estimated-vf-fps: this read happens while the
        // frame-generation filter chain is already running, so the estimate is the
        // post-filter rate (2x the file, or the Match Hz rate). Taking it as the
        // source rate doubled it again and turned a 23.976 film into a 95.24 fps
        // target on a 144 Hz panel. When the container has no rate (matroska),
        // the probe's rate from the file's own timestamps is kept below.
        info.Duration = durationTask.Result ?? 0;
        info.IsHdr = HdrCorrectionService.IsHdrTransfer(gammaTask.Result);
        info.Hwdec = hwdecTask.Result ?? "no";
        info.ColorMatrix = matrixTask.Result ?? string.Empty;
        info.Gamma = gammaTask.Result ?? string.Empty;
        info.Primaries = primariesTask.Result ?? string.Empty;
        info.ColorRange = rangeTask.Result ?? string.Empty;
        info.BitDepth = DebandTuning.BitDepthOf(pixelFormatTask.Result);

        var track = trackTask.Result;
        if (info.Width <= 0 && track.Width > 0)
            info.Width = track.Width;
        if (info.Height <= 0 && track.Height > 0)
            info.Height = track.Height;
        if (info.Fps <= 0.01 && track.Fps > 0.01)
            info.Fps = track.Fps;
        if (!string.IsNullOrWhiteSpace(track.Codec))
            info.Codec = track.Codec!;
        if (!string.IsNullOrWhiteSpace(track.AudioCodec))
            info.AudioCodec = track.AudioCodec!;
        // mpv's audio-params/channel-count is the chain's own count and is the one
        // the EQ has to address, but at this point in an open the chain may not
        // exist yet and the property answers nothing. Fall back to the track's
        // demuxed count, then to a count mpv has already reported for this file
        // (the observation below fills that in when it arrives before this read).
        info.AudioChannels = audioChannelsTask.Result is int chainChannels && chainChannels > 0
            ? chainChannels
            : track.AudioChannels > 0
                ? track.AudioChannels
                : _chainChannels;
        info.SubtitleCount = track.SubtitleCount;
        info.SubtitleSummary = track.SubtitleSummary ?? string.Empty;

        var mode = _displayModes.GetCurrent(GetDeviceName());
        if (mode is { } current)
        {
            info.DisplayWidth = current.Width;
            info.DisplayHeight = current.Height;
            info.DisplayRefresh = current.RefreshHz;
        }

        return info;
    }

    private async Task<TrackInfo> GetTrackInfoAsync()
    {
        var json = await GetPropertySafeAsync("track-list");
        if (json is not { } root || root.ValueKind != JsonValueKind.Array)
            return default;

        JsonElement? video = null;
        JsonElement? audio = null;
        var subtitleLabels = new List<string>();
        foreach (var track in root.EnumerateArray())
        {
            var type = GetString(track, "type");
            if (type == "video" && video is null)
            {
                video = track.Clone();
            }
            else if (type == "audio" && audio is null)
            {
                audio = track.Clone();
            }
            else if (type == "sub")
            {
                var label = GetString(track, "title");
                if (string.IsNullOrWhiteSpace(label))
                    label = GetString(track, "lang");
                if (string.IsNullOrWhiteSpace(label))
                    label = GetString(track, "codec") ?? "Track";
                if (TryGetPropertyBool(track, "external"))
                    label += " (external)";
                subtitleLabels.Add(label);
            }
        }

        var summary = string.Join(" · ", subtitleLabels.Take(2));
        // The audio track's own channel count, read from the demuxer: available
        // at file-loaded, unlike audio-params/channel-count, which only exists
        // once mpv has built an audio chain (2026-12-01).
        var audioChannels = 0;
        if (audio is { } channelTrack &&
            channelTrack.TryGetProperty("demux-channel-count", out var channelElement))
            channelElement.TryGetInt32(out audioChannels);

        var chosen = video ?? audio;
        if (chosen is not { } selected)
            return new TrackInfo(null, 0, 0, 0, null, subtitleLabels.Count, audioChannels, summary);

        var codec = BuildCodecLabel(selected);
        var audioCodec = audio is { } audioTrack ? BuildCodecLabel(audioTrack) : null;
        if (video is null && !string.IsNullOrWhiteSpace(codec))
            codec = "Audio · " + codec;

        var fps = 0.0;
        if (selected.TryGetProperty("demux-fps", out var fpsElement) &&
            fpsElement.ValueKind == JsonValueKind.Number)
            fps = fpsElement.GetDouble();

        var width = 0;
        var height = 0;
        if (selected.TryGetProperty("demux-w", out var widthElement) &&
            widthElement.TryGetInt32(out var widthValue))
            width = widthValue;
        if (selected.TryGetProperty("demux-h", out var heightElement) &&
            heightElement.TryGetInt32(out var heightValue))
            height = heightValue;

        return new TrackInfo(codec, fps, width, height, audioCodec,
            subtitleLabels.Count, audioChannels, summary);
    }

    private static string? BuildCodecLabel(JsonElement track)
    {
        var codec = GetString(track, "codec-desc") ?? GetString(track, "codec");
        if (string.IsNullOrWhiteSpace(codec))
            return null;

        var profile = GetString(track, "codec-profile");
        if (!string.IsNullOrWhiteSpace(profile) &&
            !codec.Contains(profile, StringComparison.OrdinalIgnoreCase))
        {
            codec += " · " + profile;
        }

        if (track.TryGetProperty("demux-channel-count", out var channelElement) &&
            channelElement.TryGetInt32(out var channels) &&
            channels > 0)
        {
            codec += $" · {channels}ch";
        }

        return codec;
    }

    private static bool TryGetPropertyBool(JsonElement element, string name)
        => element.TryGetProperty(name, out var property) &&
           property.ValueKind == JsonValueKind.True;

    private async Task<JsonElement?> GetPropertySafeAsync(string name)
    {
        if (!_mpvReady)
            return null;
        try
        {
            return await _mpv.GetPropertyAsync(name);
        }
        catch
        {
            return null;
        }
    }

    private async Task<double?> GetDoubleSafeAsync(string name)
    {
        if (!_mpvReady)
            return null;
        try
        {
            return await _mpv.GetDoubleAsync(name);
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool?> GetBoolSafeAsync(string name)
    {
        if (!_mpvReady)
            return null;
        try
        {
            return await _mpv.GetBoolAsync(name);
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> GetIntSafeAsync(string name)
    {
        if (!_mpvReady)
            return null;
        try
        {
            return await _mpv.GetIntAsync(name);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// mpv publishes <c>video-params/gamma</c> once the frame is configured, and
    /// it answers on the first ask in the normal case. Polling it replaces a
    /// flat 120 ms sleep that every open and frame-generation restart used to
    /// pay before HDR, deband and upscaling could be applied.
    /// </summary>
    private async Task<string?> WaitForVideoGammaAsync(int timeoutMs = 400)
    {
        var started = Environment.TickCount64;
        var waited = 0;
        while (true)
        {
            var gamma = await GetStringSafeAsync("video-params/gamma");
            if (!string.IsNullOrWhiteSpace(gamma))
            {
                _hdrWaitTicks = Environment.TickCount64 - started;
                return gamma;
            }

            if (waited >= timeoutMs)
            {
                _hdrWaitTicks = Environment.TickCount64 - started;
                return gamma;
            }

            await Task.Delay(25);
            waited += 25;
        }
    }

    private long _hdrWaitTicks;

    private async Task<string?> GetStringSafeAsync(string name)
    {
        if (!_mpvReady)
            return null;
        try
        {
            return await _mpv.GetStringAsync(name);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetDouble(JsonElement? data, out double value)
    {
        value = 0;
        if (data is not { } element || element.ValueKind != JsonValueKind.Number)
            return false;
        value = element.GetDouble();
        return true;
    }

    private static bool TryGetBool(JsonElement? data, out bool value)
    {
        value = false;
        if (data is not { } element)
            return false;
        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        if (element.ValueKind == JsonValueKind.False)
            return true;
        return false;
    }

    private static bool TryGetInt(JsonElement? data, out int value)
    {
        value = 0;
        if (data is not { } element || element.ValueKind != JsonValueKind.Number)
            return false;
        return element.TryGetInt32(out value);
    }

    private static bool TryGetString(JsonElement? data, out string value)
    {
        value = string.Empty;
        if (data is not { } element || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private readonly record struct TrackInfo(
        string? Codec,
        double Fps,
        int Width,
        int Height,
        string? AudioCodec,
        int SubtitleCount,
        int AudioChannels,
        string? SubtitleSummary);

    private sealed record SubtitleTrack(
        int Id,
        string Title,
        string Detail,
        bool IsSelected);

    private sealed class MediaInfo
    {
        public string Path { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
        public double Duration { get; set; }
        public string Codec { get; set; } = string.Empty;
        public string AudioCodec { get; set; } = string.Empty;
        /// <summary>Decoded channel count, used to choose the centre-lift pan layout.</summary>
        public int AudioChannels { get; set; }
        public int SubtitleCount { get; set; }
        public string SubtitleSummary { get; set; } = string.Empty;
        public string Hwdec { get; set; } = "no";
        public string ColorMatrix { get; set; } = string.Empty;
        /// <summary>Transfer and primaries as mpv reports them, for the HDR card's
        /// stream: line (HDR10 / HLG / Dolby Vision, PQ, BT.2020).</summary>
        public string Gamma { get; set; } = string.Empty;
        public string Primaries { get; set; } = string.Empty;
        public string ColorRange { get; set; } = string.Empty;
        /// <summary>PQ/HLG transfer, detected from video-params/gamma.</summary>
        public bool IsHdr { get; set; }
        /// <summary>Source bit depth from video-params/pixelformat; 8 when unknown.</summary>
        public int BitDepth { get; set; } = 8;
        public int DisplayWidth { get; set; }
        public int DisplayHeight { get; set; }
        public double DisplayRefresh { get; set; }
    }

    // ------------------------------------------------------------------
    // Window chrome
    // ------------------------------------------------------------------

    private bool _titleBarDragging;
    private Point _titleBarPressPoint;
    // Dragging a just-restored maximized window: the grab offset is measured in
    // screen pixels and the window is placed natively on every move, so a fast
    // flick can never leave the window behind the pointer.
    private bool _manualWindowDrag;
    private NativeMethods.POINT _manualGrabOffset;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        // A plain click must only focus the window: restoring a maximized
        // window on every press is what turned a click into a "small window".
        // The restore + drag happen only once the pointer has moved past the
        // system drag threshold, so a click with a pixel or two of jitter still
        // just focuses the window.
        _titleBarDragging = true;
        _titleBarPressPoint = e.GetPosition(this);
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_manualWindowDrag)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !NativeMethods.GetCursorPos(out var cursor))
            {
                AppLog.Write($"manual-drag move: left not held (wpf={e.LeftButton}) - ending");
                EndManualWindowDrag();
                return;
            }

            AppLog.Write($"manual-drag move: cursor=({cursor.X},{cursor.Y}) -> ({cursor.X - _manualGrabOffset.X},{cursor.Y - _manualGrabOffset.Y})");

            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(handle, IntPtr.Zero,
                    cursor.X - _manualGrabOffset.X, cursor.Y - _manualGrabOffset.Y,
                    0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER |
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
            }

            e.Handled = true;
            return;
        }

        if (!_titleBarDragging || e.LeftButton != MouseButtonState.Pressed)
            return;

        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _titleBarPressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _titleBarPressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _titleBarDragging = false;

        if (WindowState == WindowState.Maximized && !_isFullscreen)
        {
            // Place the restored window so the pointer lands on the same spot
            // of it that it was on in the maximized window. The old code kept
            // the horizontal ratio but dropped the window back at its saved
            // Top, which left the window at the screen edge with the cursor
            // somewhere else entirely once the drag began.
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
            var screen = PointToScreen(now);
            var screenX = screen.X / scaleX;
            var screenY = screen.Y / scaleY;

            var ratioX = Math.Clamp(now.X / Math.Max(1.0, ActualWidth), 0, 1);
            var ratioY = Math.Clamp(now.Y / Math.Max(1.0, ActualHeight), 0, 1);
            var restore = RestoreBounds;

            WindowState = WindowState.Normal;
            if (restore.Width > 0 && restore.Height > 0)
            {
                var left = screenX - ratioX * restore.Width;
                var top = screenY - ratioY * restore.Height;
                ClampRestoredWindowToMonitor(ref left, ref top, restore.Width, restore.Height, scaleX, scaleY);
                Left = left;
                Top = top;
            }

            // DragMove cannot be used for this first drag: it grabs the cursor
            // against whatever window rectangle Windows has applied so far, and
            // a fast drag outruns the restore, which is why the window detached
            // from the pointer. Moving the window natively on every move has no
            // ordering to lose.
            BeginManualWindowDrag(Left, Top);
            return;
        }

        BeginWindowDrag();
    }

    private void BeginWindowDrag()
    {
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }

    /// <summary>Starts a drag that follows the cursor exactly: the grab offset is
    /// the cursor's distance from the restored window's top-left corner, and every
    /// mouse move places the window at the cursor minus that offset.</summary>
    // A mouse capture is only honoured while the capturing window is the
    // foreground window. The press that hands a fullscreen bar drag to the
    // window lands on the bar's Popup (a separate topmost HWND), so the main
    // window must be foreground before the native move loop takes the capture.
    private void EnsureMainWindowForeground()
    {
        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == hwnd)
            return;

        Activate();
        NativeMethods.SetForegroundWindow(hwnd);
        if (NativeMethods.GetForegroundWindow() == hwnd)
        {
            AppLog.Write($"bar drag: raised main window to foreground (was {foreground})");
            return;
        }

        var fgThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        var thisThread = NativeMethods.GetCurrentThreadId();
        if (fgThread != 0 && fgThread != thisThread)
        {
            NativeMethods.AttachThreadInput(thisThread, fgThread, true);
            try
            {
                NativeMethods.SetForegroundWindow(hwnd);
                NativeMethods.SetActiveWindow(hwnd);
                NativeMethods.BringWindowToTop(hwnd);
            }
            finally
            {
                NativeMethods.AttachThreadInput(thisThread, fgThread, false);
            }
        }

        AppLog.Write($"bar drag: foreground now {NativeMethods.GetForegroundWindow()} (target {hwnd}, was {foreground})");
    }

    private void BeginManualWindowDrag(double left, double top)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !NativeMethods.GetCursorPos(out var cursor))
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        _manualGrabOffset = new NativeMethods.POINT
        {
            X = cursor.X - (int)Math.Round(left * scaleX),
            Y = cursor.Y - (int)Math.Round(top * scaleY),
        };

        _manualWindowDrag = TitleBar.CaptureMouse();
        AppLog.Write($"manual-drag begin: left={left:F0} top={top:F0} grab=({_manualGrabOffset.X},{_manualGrabOffset.Y}) captured={_manualWindowDrag}");
    }

    private void EndManualWindowDrag()
    {
        if (!_manualWindowDrag)
            return;

        _manualWindowDrag = false;
        if (TitleBar.IsMouseCaptured)
            TitleBar.ReleaseMouseCapture();
        AppLog.Write("manual-drag end");
    }

    /// <summary>Keeps a restored window on the monitor it is being dragged on.
    /// Only matters near a screen edge, where placing the window under the
    /// pointer would otherwise push most of it off-screen.</summary>
    private void ClampRestoredWindowToMonitor(
        ref double left, ref double top, double width, double height, double scaleX, double scaleY)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        var monitor = NativeMethods.MonitorFromWindow(handle, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return;

        var info = new NativeMethods.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>(),
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            return;

        var workLeft = info.rcWork.Left / scaleX;
        var workTop = info.rcWork.Top / scaleY;
        var workRight = info.rcWork.Right / scaleX;
        var workBottom = info.rcWork.Bottom / scaleY;

        left = Math.Clamp(left, workLeft, Math.Max(workLeft, workRight - width));
        top = Math.Clamp(top, workTop, Math.Max(workTop, workBottom - height));
    }

    private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        AppLog.Write($"titlebar: left button up (manualDrag={_manualWindowDrag}, pos={e.GetPosition(TitleBar).X:F0},{e.GetPosition(TitleBar).Y:F0})");
        _titleBarDragging = false;
        EndManualWindowDrag();
    }

    // ------------------------------------------------------------------
    // Fullscreen top bar drag: a borderless fullscreen window cannot be moved
    // by a title-bar drag, so the bar owns the start of the drag. Once the
    // pointer passes the drag threshold the window is restored at its
    // pre-fullscreen size, placed under the pointer (the spot the pointer had
    // on the bar becomes the spot on the new title bar, exactly like dragging
    // a maximized window's title bar), and the rest of the drag runs in
    // Windows' own move loop. That loop owns the capture, the follow, snapping
    // and the release. The drag must never continue on the bar itself: the bar
    // lives in a Popup - a separate topmost window that does not follow the
    // main window while it moves - which is what left the bar floating
    // detached from the player.
    // ------------------------------------------------------------------

    private bool _fullscreenTopBarDragging;
    private Point _fullscreenTopBarPressPoint;
    private Point _fullscreenTopBarPressInBar;

    private void FullscreenTopBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        // A bar button owns its own click and capture; starting a window drag
        // from the same press would swallow it.
        if (IsWithinButton(e.OriginalSource))
            return;

        _fullscreenTopBarDragging = true;
        _fullscreenTopBarPressPoint = e.GetPosition(this);
        _fullscreenTopBarPressInBar = e.GetPosition(FullscreenTopBar);
        // The bar is only 34 DIP tall; a quick drag leaves it before the
        // threshold is crossed, and without capture WPF stops sending moves at
        // the popup's edge, so the gesture never starts. Capture on the bar
        // (not the main window) keeps the moves coming; the native move loop
        // takes over after the capture is released.
        FullscreenTopBar.CaptureMouse();
    }

    private void FullscreenTopBar_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullscreenTopBarDragging)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndFullscreenTopBarDrag();
            return;
        }

        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _fullscreenTopBarPressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _fullscreenTopBarPressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _fullscreenTopBarDragging = false;
        if (FullscreenTopBar.IsMouseCaptured)
            FullscreenTopBar.ReleaseMouseCapture();
        AppLog.Write("bar drag: threshold crossed");
        ActivateFullscreenTopBarDrag(e);
    }

    // Restores the windowed player at its pre-fullscreen size under the
    // pointer and starts the native window move loop (see the block comment
    // above).
    private async void ActivateFullscreenTopBarDrag(MouseEventArgs e)
    {
        if (_fullscreenTransitionActive)
            return;

        _fullscreenTransitionActive = true;
        await BeginFullscreenTransitionAsync();

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var width = _savedWindowRect.Width > 0 ? _savedWindowRect.Width / scaleX : ActualWidth;
        var height = _savedWindowRect.Height > 0 ? _savedWindowRect.Height / scaleY : ActualHeight;

        // The bar spans the whole screen while the restored window is narrower,
        // so an absolute grab offset put the window's left edge at left = 0 for
        // any press in the middle of the bar - the window landed at the screen
        // edge with the pointer near or past its right side, which read as the
        // window having jumped aside once the drag ended. Windows maps a
        // maximized title-bar grab by fraction (the pointer keeps the same
        // proportional spot across the restored title bar); the fullscreen bar
        // is that same case, so map it the same way. Vertically the bar is the
        // title bar (36 px), so the absolute offset is already exact.
        var grabRatioX = Math.Clamp(
            _fullscreenTopBarPressInBar.X / Math.Max(1.0, FullscreenTopBar.ActualWidth), 0, 1);

        var screen = PointToScreen(e.GetPosition(this));
        var left = screen.X / scaleX - grabRatioX * width;
        var top = screen.Y / scaleY - _fullscreenTopBarPressInBar.Y;
        ClampRestoredWindowToMonitor(ref left, ref top, width, height, scaleX, scaleY);

        TearDownFullscreenChrome();

        var hwnd = _mainHwnd != IntPtr.Zero ? _mainHwnd : new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                hwnd,
                _savedTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_NOTOPMOST,
                (int)Math.Round(left * scaleX),
                (int)Math.Round(top * scaleY),
                (int)Math.Round(width * scaleX),
                (int)Math.Round(height * scaleY),
                NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_FRAMECHANGED);
        }

        // The raw restore above is the one place WPF's layout cannot resize the
        // child for us; finish through the same hold/one-resize path as Enter
        // and Exit before the native move loop starts.
        UpdateLayout();
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FinishFullscreenTransition));

        WindowState = WindowState.Normal;
        EnsureMainWindowForeground();

        AppLog.Write($"fullscreen bar drag: restored window {left:F0},{top:F0} {width:F0}x{height:F0}");

        _titleBarDragging = false;

        // Hand the drag to Windows' own move loop - exactly what a title-bar
        // drag does (Window.DragMove sends the same message). WPF's mouse
        // state and capture cannot survive the bar Popup teardown, and a raw
        // SetCapture on the main window is ignored once the pointer leaves
        // it, which left the window stuck at its restore position. The native
        // loop owns capture, the follow, snapping and the release, so the
        // window stays glued to the pointer for the whole drag.
        var dragHandle = hwnd;
        var pressOffsetX = grabRatioX * width * scaleX;
        var pressOffsetY = _fullscreenTopBarPressInBar.Y * scaleY;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (dragHandle == IntPtr.Zero || !NativeMethods.GetCursorPos(out var dragStart))
                return;

            if (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) >= 0)
            {
                AppLog.Write("bar drag: native move loop skipped (button already released)");
                return;
            }

            // The pointer may have moved since the threshold crossed; place
            // the window so the press point is under the pointer right now,
            // then let Windows keep that offset for the rest of the drag.
            NativeMethods.SetWindowPos(dragHandle, IntPtr.Zero,
                dragStart.X - (int)Math.Round(pressOffsetX),
                dragStart.Y - (int)Math.Round(pressOffsetY),
                0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER |
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);

            NativeMethods.ReleaseCapture();
            var loopClock = Stopwatch.StartNew();
            AppLog.Write($"bar drag: entering native move loop at cursor=({dragStart.X},{dragStart.Y})");
            NativeMethods.SendMessage(dragHandle, NativeMethods.WM_NCLBUTTONDOWN,
                (IntPtr)NativeMethods.HTCAPTION, IntPtr.Zero);
            AppLog.Write($"bar drag: native move loop finished after {loopClock.ElapsedMilliseconds}ms");
        }));
    }

    private void FullscreenTopBar_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => EndFullscreenTopBarDrag();

    // A press without a drag leaves fullscreen alone; an activated drag runs
    // in the native move loop and releases itself.
    private void EndFullscreenTopBarDrag()
    {
        if (_fullscreenTopBarDragging)
            AppLog.Write("bar drag: released before threshold");
        _fullscreenTopBarDragging = false;
        if (FullscreenTopBar.IsMouseCaptured)
            FullscreenTopBar.ReleaseMouseCapture();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void FullscreenMinimize_Click(object sender, RoutedEventArgs e)
    {
        FullscreenTopBarPopup.IsOpen = false;
        WindowState = WindowState.Minimized;
    }

    private void FullscreenRestore_Click(object sender, RoutedEventArgs e)
        => ExitFullscreen();

    private void FullscreenExitButton_Click(object sender, RoutedEventArgs e)
        => ExitFullscreen();

    private void FullscreenClose_Click(object sender, RoutedEventArgs e)
        => Close();

    private void ToggleMaximize() => ToggleMaximizeSettled();

    /// <summary>Bumped by every hide, so a reveal left over from an earlier
    /// state change cannot show mpv's child while a later one is still
    /// settling.</summary>
    private int _videoRevealToken;

    /// <summary>
    /// Windowed and maximised, snapped with the content settling into it.
    ///
    /// This used to slide the window's own rectangle, and that cannot be made
    /// smooth: one frame of a WPF window resize costs 37-63 ms here (layout plus a
    /// native resize of a window this complex), so a 220 ms slide produced 6-8
    /// frames - measured, 2026-11-27 - which is exactly the choppiness it read
    /// as. The frame now changes in one native step and the content covers the
    /// step: back from 60 % opacity and a 1.5 % scale over 170 ms, as a render
    /// transform that costs no layout at all (see <see cref="UiFx.WindowStateSettle"/>).
    ///
    /// The picture is held across the snap the way a fullscreen toggle holds it,
    /// because mpv's child window would otherwise be resized under a stale frame.
    /// </summary>
    private void ToggleMaximizeSettled()
    {
        if (_isFullscreen || !IsLoaded)
            return;

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            HoldVideoForWindowStateChange();
            RevealVideoAfterWindowStateChange(UiFx.WindowStateSettle(this, SettlingFlyout));
            return;
        }

        if (WindowState != WindowState.Normal)
            return;

        HoldVideoForWindowStateChange();
        WindowState = WindowState.Maximized;
        RevealVideoAfterWindowStateChange(UiFx.WindowStateSettle(this, SettlingFlyout));
    }

    /// <summary>Pixels per DIP on the monitor a handle sits on, with the window's
    /// own DPI as the fallback for a system without the shcore export.</summary>
    private (double X, double Y) MonitorScale(IntPtr monitor)
    {
        try
        {
            if (NativeMethods.GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
                return (dpiX / 96.0, dpiY / 96.0);
        }
        catch
        {
            // Fall through to the window's own DPI below.
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        return (dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0, dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0);
    }

    /// <summary>The open flyout, so a state change settles it with the window it
    /// belongs to. It lives in a popup, which the window's own transform and
    /// opacity cannot reach (2026-11-27).</summary>
    private FrameworkElement? SettlingFlyout => SidebarPopup.IsOpen ? Sidebar.Root : null;

    /// <summary>Hides mpv's child across a state change, the way a fullscreen
    /// toggle does: the child is a separate HWND, so a window resized under it
    /// shows its last frame stretched, and the hold keeps it from being resized
    /// on every intermediate frame (see MpvVideoHost.BeginResizeHold).</summary>
    private void HoldVideoForWindowStateChange()
    {
        _videoRevealToken++;
        VideoHost.BeginResizeHold();
        VideoHost.SetChildVisible(false);
    }

    /// <summary>
    /// Ends a state change's hold: the child takes the settled size once, and is
    /// shown only after the content's own settle has finished - the picture is
    /// another process's window and no transform or opacity in
    /// <see cref="UiFx.WindowStateSettle"/> reaches it, so showing it early put a
    /// full-strength picture back into a content tree that was still fading in.
    /// A couple of frames of margin then let mpv paint at the new size before it
    /// is seen (2026-11-27).
    /// </summary>
    private async void RevealVideoAfterWindowStateChange(Task settle)
    {
        var token = ++_videoRevealToken;
        UpdateLayout();
        VideoHost.EndResizeHold();
        try { await VideoHost.WhenResizedAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
        await settle;
        await Task.Delay(40);
        if (_shuttingDown || token != _videoRevealToken)
            return;

        VideoHost.SetChildVisible(true);
    }

    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e)
        => ToggleSidebar();

    private void ToggleSidebar()
    {
        // The flyout is StaysOpen=True so this click always toggles it; the
        // window closes it explicitly when another control is used.
        if (SidebarPopup.IsOpen)
        {
            CloseSidebarAnimated();
            return;
        }

        _sidebarClickAt = DateTime.UtcNow;

        // Build (or reuse) the tree before it is laid out.
        _ = Sidebar;
        SetSidebarHeight();
        Sidebar.VideoScroll.ScrollToTop();
        Sidebar.AudioScroll.ScrollToTop();
        // Open from a closed column, so the first frame is the window's left edge
        // rather than a full-width panel that then jumps to it.
        _sidebarRamp?.Dispose();
        _sidebarRamp = null;
        ApplySidebarColumnWidth(0);
        SidebarPopup.IsOpen = true;
        UpdateSidebarToggleVisual();
        // Where the click time goes: build, popup show, or the window still
        // being busy with the open. A popup that arrives after the click has
        // queued behind the UI thread shows up here as a large "resolved" or
        // "opened" figure (2026-11-26).
        AppLog.Write($"sidebar toggle: resolved in {(DateTime.UtcNow - _sidebarClickAt).TotalMilliseconds:0} ms");
    }

    private DateTime _sidebarClickAt;

    /// <summary>A WPF popup is created as a topmost window, so the sidebar used to
    /// float above other applications even when the player itself was behind them.
    /// Dropping the flag leaves it above the player's own video (it is an owned
    /// window) without covering anything else; switching away closes it too.</summary>
    private void SidebarPopup_Opened(object? sender, EventArgs e)
    {
        if (_sidebarClickAt != default)
            AppLog.Write($"sidebar popup: opened {(DateTime.UtcNow - _sidebarClickAt).TotalMilliseconds:0} ms after the click");

        if (PresentationSource.FromVisual(Sidebar.Root) is not HwndSource source
            || source.Handle == IntPtr.Zero)
            return;

        SetPopupNotTopmost(Sidebar.Root);
        AnimateSidebarColumn(true);

        // The flyout spawns between the bars in fullscreen, not over them.
        SetSidebarHeight();
        if (_isFullscreen)
            UpdateFullscreenChromeLayout();
    }

    // A tab swap snaps. The lists are one layer, so a fade can only start from an
    // empty column, and 140 ms of watching a blank column fill in reads as a flash,
    // not as motion - measured frame by frame in 0.60.43. The tour picks a tab the
    // same way, through SidebarView.SelectTab (0.60.52).
    private void SidebarTab_Click(object sender, RoutedEventArgs e)
        => Sidebar.SelectTab(ReferenceEquals(sender, Sidebar.AudioTabButton));

    private void SidebarCloseButton_Click(object sender, RoutedEventArgs e)
        => CloseSidebarAnimated();

    private void SidebarPopup_Closed(object? sender, EventArgs e)
    {
        AppLog.Write("sidebar popup: closed");

        // Whatever closed it - the button, Escape, a click on the picture - the
        // picture slides back out instead of jumping. A close that already ran the
        // ramp arrives here at zero, so this is then a no-op (0.60.47).
        AnimateSidebarColumn(false);
        UpdateSidebarToggleVisual();
        if (_isFullscreen)
            UpdateFullscreenChromeLayout();
    }

    private void SidebarPopup_PreviewKeyDown(object sender, KeyEventArgs e)
        => HandlePreviewKey(e);

    // ------------------------------------------------------------------
    // Video
    // ------------------------------------------------------------------

    private async void OpenFileButton_Click(object sender, RoutedEventArgs e)
        => await PickAndOpenAsync();

    private async void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            await OpenMediaAsync(path);
    }

    private async Task PickAndOpenAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.T("Open media"),
            Filter = MediaFormats.OpenVideoFilter,
            CheckFileExists = true,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
            dialog.InitialDirectory = _settings.LastFolder;

        if (dialog.ShowDialog(this) == true)
            await OpenMediaAsync(dialog.FileName);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            e.Handled = true;
            await OpenDroppedAsync(files[0]);
        }
    }

    private async void VideoHost_FilesDropped(object? sender, FilesDroppedEventArgs e)
    {
        if (e.Files.Count > 0)
            await OpenDroppedAsync(e.Files[0]);
    }

    /// <summary>
    /// A drop is a request for the file to join what is playing when it is a
    /// track rather than a video: a subtitle or an audio file dropped onto a
    /// running film attaches to it instead of replacing it.
    /// </summary>
    private async Task OpenDroppedAsync(string path)
    {
        if (_currentFile is not null && _mpvReady && MediaFormats.IsAudio(path))
        {
            await AddAudioFileAsync(path);
            return;
        }

        await OpenMediaAsync(path);
    }

    private void VideoHost_LeftClick(object? sender, EventArgs e)
    {
        // The same animated close as the toggle button. Closing the popup here
        // instead threw the panel away in one frame and left the picture to slide
        // back on its own, with the popup's teardown competing with that slide -
        // the close from the picture was the one that read as choppy
        // (2026-11-27).
        CloseSidebarAnimated();
        if (SubtitlePopup.IsOpen)
            SubtitlePopup.IsOpen = false;
    }

    private async void VideoHost_DoubleClick(object? sender, EventArgs e)
        => await TogglePauseAsync();

    private async void VideoHost_MouseWheel(object? sender, VideoMouseWheelEventArgs e)
    {
        if (!_mpvReady || e.Delta == 0)
            return;

        try
        {
            await _mpv.CommandAsync("add", "volume", e.Delta / 120.0 * VolumeWheelStep);
        }
        catch
        {
            // Volume changes are best effort.
        }
    }

    // ------------------------------------------------------------------
    // Transport and volume
    // ------------------------------------------------------------------

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        => await TogglePauseAsync();

    private async void BackButton_Click(object sender, RoutedEventArgs e)
        => await SeekRelativeAsync(-10);

    private async void ForwardButton_Click(object sender, RoutedEventArgs e)
        => await SeekRelativeAsync(10);

    private async void PreviousVideoButton_Click(object sender, RoutedEventArgs e)
        => await OpenFolderVideoAsync(-1);

    private async void NextVideoButton_Click(object sender, RoutedEventArgs e)
        => await OpenFolderVideoAsync(1);

    private async Task OpenFolderVideoAsync(int delta)
    {
        if (FolderVideos.Sibling(_folderVideos, _currentFile, delta) is { } path)
            await OpenMediaAsync(path);
    }

    private void AutoplayButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoplayNext = !_settings.AutoplayNext;
        UpdatePlaybackUi();
        SaveSettings();
        ShowStatus(_settings.AutoplayNext
            ? "Autoplay on · the next video in this folder starts when this one ends"
            : "Autoplay off");
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
        => ToggleFullscreen();

    /// <summary>
    /// Shows which decoder is in use. Both leave the picture identical; hardware
    /// decoding keeps the GPU's video engine busy and the CPU idle.
    /// </summary>
    private void UpdateHwdecButton()
    {
        var hardware = _settings.HardwareDecoding;
        HwdecButton.Content = hardware ? "HW" : "SW";
        HwdecButton.Foreground = (Brush)FindResource(
            hardware ? "Accent2Brush" : "TextDimBrush");
        HwdecButton.ToolTip = hardware
            ? "Hardware decoding (D3D11VA) · click to decode on the CPU instead"
            : "Software decoding (CPU) · click to use the GPU decoder";
    }

    private async void HwdecButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _isBusy)
            return;

        _settings.HardwareDecoding = !_settings.HardwareDecoding;
        _settingsService.Save(_settings);
        UpdateHwdecButton();

        // The decoder is chosen when mpv starts, so the file has to be reopened.
        if (_currentFile is not null)
            await RestartForSettingsAsync();
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
        => await ToggleMuteAsync();

    private async void SubtitleButton_Click(object sender, RoutedEventArgs e)
        => await ToggleSubtitlePopupAsync();

    /// <summary>
    /// The wheel over the volume bar moves it like the wheel over the picture does:
    /// one notch is the same 2 % the video surface adds through mpv, so the two
    /// gestures cannot disagree about what a notch is worth (2026-11-30). A WPF
    /// slider ignores the wheel on its own, which is why this is a preview handler
    /// rather than the window's; it is attached to `VolumeHost` and not to the
    /// slider, because the readout pill is a sibling drawn over the track and a
    /// wheel over the pill would otherwise be lost the moment the level carried the
    /// pill under the pointer (2026-11-30).
    /// </summary>
    private void VolumeSlider_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // A notch is 120; a precision touchpad sends fractions of one, and those
        // are left alone rather than rounded up to a jump.
        var notches = e.Delta / 120.0;
        if (Math.Abs(notches) < 0.1)
            return;

        VolumeSlider.Value = Math.Clamp(
            VolumeSlider.Value + notches * VolumeWheelStep,
            VolumeSlider.Minimum,
            VolumeSlider.Maximum);

        // Handled, or the wheel also scrolls whatever stands behind the bar.
        e.Handled = true;
    }

    /// <summary>What one wheel notch is worth on the volume bar, in percent - the
    /// same step <see cref="VideoHost_MouseWheel"/> asks mpv for.</summary>
    private const double VolumeWheelStep = 2;

    private async void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // This fires while InitializeComponent creates the slider, before the
        // persisted settings have been loaded; the readout is valid either way.
        UpdateVolumeReadout();
        if (!_ready || _suppressUiEvents || _updatingVolumeSlider)
            return;

        ShowVolumeNotice();
        _settings.Volume = Math.Clamp(VolumeSlider.Value, 0, 150);

        if (!_mpvReady)
            return;

        var work = Stopwatch.StartNew();
        try
        {
            await _mpv.SetPropertyAsync("volume", _settings.Volume);
        }
        catch
        {
            // The observed volume property corrects the UI if this fails.
        }

        // One property write per value change, each a round trip to mpv: a volume
        // drag is as many of those as the pointer makes (2026-11-27).
        _volumeTrace.Step(work.Elapsed.TotalMilliseconds);
        RestartVolumeTraceIdle();
    }

    /// <summary>
    /// Reports a volume drag once the value has stopped changing. The slider has
    /// no release handler of its own - it commits on every change - so the end of
    /// the drag is the absence of the next one (2026-11-27).
    /// </summary>
    private void RestartVolumeTraceIdle()
    {
        if (_volumeTraceIdle is null)
        {
            _volumeTraceIdle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _volumeTraceIdle.Tick += (_, _) =>
            {
                _volumeTraceIdle!.Stop();
                _volumeTrace.Report();
            };
        }

        _volumeTraceIdle.Stop();
        _volumeTraceIdle.Start();
    }

    /// <summary>The speeds the bottom-bar fan offers, slowest first.</summary>
    private static readonly double[] SpeedChoices =
        { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 2.5, 3.0, 4.0 };

    private static string SpeedLabel(double speed)
        => (speed == 1.0 ? "1" : speed.ToString("0.##", CultureInfo.InvariantCulture)) + "×";

    /// <summary>Snaps a speed onto the fan's own steps, so the button and the
    /// list can never disagree about what the player is running at.</summary>
    private static double SnapSpeed(double speed)
    {
        var best = SpeedChoices[0];
        foreach (var choice in SpeedChoices)
        {
            if (Math.Abs(choice - speed) < Math.Abs(best - speed))
                best = choice;
        }

        return best;
    }

    private void SpeedButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready)
            return;

        // Rebuilt on every open: the current speed is the chip that carries the
        // accent, and the speed can change while the fan is closed.
        BuildSpeedFan();
        SpeedFanPopup.IsOpen = !SpeedFanPopup.IsOpen;
    }

    private void BuildSpeedFan()
    {
        SpeedFanPanel.Children.Clear();
        foreach (var choice in SpeedChoices)
        {
            var chip = new Button
            {
                Content = SpeedLabel(choice),
                Width = 74,
                Height = 26,
                Margin = new Thickness(0, 1, 0, 1),
                Style = (Style)FindResource("ModeOptionStyle"),
                ToolTip = choice == 1.0 ? "Normal speed" : SpeedLabel(choice) + " playback",
            };
            var speed = choice;
            chip.Click += (_, _) =>
            {
                SpeedFanPopup.IsOpen = false;
                _ = SetPlaybackSpeedAsync(speed);
            };
            SpeedFanPanel.Children.Add(chip);
        }

        UpdateSpeedFanSelection();
    }

    private void UpdateSpeedFanSelection()
    {
        var current = SpeedLabel(SnapSpeed(_settings.PlaybackSpeed));
        foreach (var child in SpeedFanPanel.Children)
        {
            if (child is Button chip && chip.Content is string label)
                chip.Tag = label == current ? "on" : null;
        }
    }

    private async Task SetPlaybackSpeedAsync(double speed)
    {
        speed = SnapSpeed(speed);
        _settings.PlaybackSpeed = speed;
        UpdateSpeedButtonText();
        UpdateSpeedFanSelection();
        _settingsService.Save(_settings);
        await ApplySpeedAsync(speed);
    }

    private async Task ApplySpeedAsync(double speed)
    {
        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("speed", speed);
        }
        catch
        {
            // The observed speed property corrects the UI if this fails.
        }
    }

    /// <summary>
    /// What mpv should be using: the generator's own picture lead plus any
    /// automatic correction. Positive delays the audio.
    /// </summary>
    private double TotalAudioDelaySeconds
        => Math.Round(AudioDelaySeconds + _appliedAudioDelay, 3);

    /// <summary>
    /// Picture lead the active generator adds, in seconds, and the only thing
    /// that is ever written to mpv as an audio delay. Measured rather than
    /// assumed: the VapourSynth wrapper buffers frames while the filter runs,
    /// but every buffered frame keeps its own media timestamp and is presented
    /// at that time, so the lookahead adds latency, not offset, and both
    /// generating modes now measure within a few milliseconds of Off. Off
    /// generates no frames and adds nothing either.
    /// </summary>
    private double FrameGenerationDelaySeconds
        => _plan is { } plan ? PictureLeadFor(plan.Mode) : 0;

    /// <summary>
    /// Picture lead for one mode: what this machine measured the first time the
    /// mode ran, falling back to the shared constant until then. Off generates
    /// no frames and adds nothing either, so the fallback for generating modes
    /// is the planner's measured zero.
    /// </summary>
    private double PictureLeadFor(FrameGenerationMode mode)
    {
        if (mode is not (FrameGenerationMode.Advanced or FrameGenerationMode.SvpFlow))
            return 0;

        return _settings.PictureLeadByMode.TryGetValue(mode.ToString(), out var measured) &&
               measured > 0.02 && measured < PictureLeadCalibration.MaxLeadSeconds
            ? measured
            : FrameGenerationPlanner.GeneratedPictureLeadSeconds;
    }

    /// <summary>
    /// The only delay the player applies: the active generator's picture lead,
    /// pulled back out of the audio so both leave the pipeline together.
    /// Nothing here is a setting and nothing is meant to be adjusted by hand.
    /// </summary>
    private double AudioDelaySeconds => Math.Round(
        _settings.AudioDelayMs / 1000.0 - FrameGenerationDelaySeconds + _shareAudioDelay, 3);

    private void UpdateSpeedText()
    {
        UpdateSpeedButtonText();
    }

    private void UpdateSpeedButtonText()
    {
        var speed = Math.Clamp(_settings.PlaybackSpeed, 0.25, 4.0);
        SpeedButton.Content = SpeedLabel(speed);
        SpeedButton.ToolTip = "Playback speed · " + SpeedLabel(speed) + " (click for 0.25×–4×)";
    }

    // ------------------------------------------------------------------
    // Timeline
    // ------------------------------------------------------------------

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_ready)
            return;

        // Flyouts stay open until explicitly toggled; any other click in the
        // window dismisses them. Clicks inside a flyout (toggles, sliders,
        // scrollbars) are contained so changing a setting never closes it.
        // Routed events from Popup content reach the window, and hit-testing
        // can lag the event, so check the event source ancestry as well.
        var origin = e.OriginalSource as DependencyObject;
        var sidebarHit = Sidebar.Root.IsMouseOver || IsWithin(origin, Sidebar.Root);
        var subtitleHit = SubtitlePopup.Child is UIElement subtitleContent &&
                          (subtitleContent.IsMouseOver || IsWithin(origin, subtitleContent));

        if (SidebarPopup.IsOpen && !sidebarHit &&
            !SidebarToggleButton.IsMouseOver &&
            !FullscreenSidebarToggleButton.IsMouseOver)
        {
            CloseSidebarAnimated();
        }
        if (SubtitlePopup.IsOpen && !subtitleHit && !SubtitleButton.IsMouseOver)
            SubtitlePopup.IsOpen = false;

    }

    private static bool IsWithinButton(object? source)
    {
        var current = source as DependencyObject;
        for (var depth = 0; current is not null && depth < 256; depth++)
        {
            if (current is Button)
                return true;

            current = current is Visual
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsWithin(DependencyObject? source, DependencyObject ancestor)
    {
        var current = source;
        for (var depth = 0; current is not null && depth < 256; depth++)
        {
            if (ReferenceEquals(current, ancestor))
                return true;

            current = current is Visual
                ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    /// <summary>
    /// Seeks on a click anywhere on the timeline, not just on the thumb. It has
    /// to hang off the bar rather than the slider: Slider's own class handler
    /// for PreviewMouseLeftButtonDown (which implements IsMoveToPointEnabled)
    /// marks the event handled, so an instance handler on the slider never runs.
    /// The bar also travels with the fullscreen popup, so clicks work there too;
    /// TimelineBar_MouseLeftButtonDown stays as a fallback for a press that
    /// misses the slider itself.
    /// </summary>
    private void ControlsBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!SeekSlider.IsEnabled)
            return;

        // A press on a marked-zone border belongs to the handle, not the
        // timeline: leaving it unhandled here lets the handle capture the mouse
        // and drag while Trim Mode is active.
        if (IsTrimHandleSource(e.OriginalSource))
            return;

        // GetPosition reports values outside the slider for presses on the
        // transport buttons, which keeps this to the timeline row alone.
        var point = e.GetPosition(SeekSlider);

        // The caret is grabbed whole, host included, so a press on it never
        // reaches the slider's move-to-point jump. Checked before the slider
        // bounds because the caret can stand a little taller than the bar.
        if (IsWithin(e.OriginalSource as DependencyObject, PlayheadHost))
        {
            BeginPlayheadDrag(point.X);
            e.Handled = true;
            return;
        }

        if (point.X < 0 || point.X > SeekSlider.ActualWidth ||
            point.Y < 0 || point.Y > SeekSlider.ActualHeight)
        {
            return;
        }

        if (IsThumbSource(e.OriginalSource))
        {
            // A press on the dot keeps the Slider's own drag behavior.
            _userSeeking = true;
            return;
        }

        // Any other press on the bar is the start of a scrub rather than one
        // placement: the pill lands under the pointer and keeps following it
        // while the button is held, so a press that begins away from the caret
        // joins the drag instead of ending it at that frame.
        BeginTimelineDrag(point.X);
        e.Handled = true;
    }

    /// <summary>
    /// True when the press landed on the drag dot itself. The hit-test result is
    /// used rather than the thumb's bounds because the Track arranges the thumb
    /// across the whole track, so its render size says nothing about where the
    /// dot visually is — which made every press look like a grab of the dot.
    /// </summary>
    private bool IsThumbSource(object? source)
        => source is DependencyObject hit &&
           SeekSlider.Template?.FindName("PART_Track", SeekSlider) is Track { Thumb: { } thumb } &&
           IsWithin(hit, thumb);

    private void TimelineBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || !SeekSlider.IsEnabled || IsTrimHandleSource(e.OriginalSource))
            return;

        var point = e.GetPosition(SeekSlider);
        if (point.X < 0 || point.X > SeekSlider.ActualWidth ||
            point.Y < 0 || point.Y > SeekSlider.ActualHeight ||
            IsThumbSource(e.OriginalSource))
        {
            return;
        }

        SeekToTimelineOffset(point.X);
    }

    /// <summary>Time at a horizontal offset inside the seek slider, shared by
    /// clicks, the hover badge and the draggable trim borders.</summary>
    private double TimelineValueAt(double x)
    {
        if (SeekSlider.Maximum <= SeekSlider.Minimum || !TryGetTimelineSpan(out var left, out var right))
            return 0;
        return SeekSlider.Minimum +
               Math.Clamp((x - left) / (right - left), 0, 1) * (SeekSlider.Maximum - SeekSlider.Minimum);
    }

    /// <summary>The timeline's time-to-x span, in slider coordinates. The
    /// timeline thumb is zero-width, so this is the full track; everything that
    /// converts between time and x (the accent fill, clicks, the hover badge,
    /// the trim marks and both handles) goes through this span, so they agree.</summary>
    private bool TryGetTimelineSpan(out double left, out double right)
    {
        left = 0;
        right = SeekSlider.ActualWidth;
        if (right <= 0.5)
            return false;

        if (SeekSlider.Template?.FindName("PART_Track", SeekSlider) is Track track &&
            track.ActualWidth > 0.5)
        {
            var half = track.Thumb is { ActualWidth: > 0 } thumb ? thumb.ActualWidth / 2.0 : 0.0;
            if (track.ActualWidth - half * 2 > 0.5)
            {
                left = half;
                right = track.ActualWidth - half;
            }
        }

        return right - left > 0.5;
    }

    /// <summary>The x position of a time on the timeline, the inverse of
    /// <see cref="TimelineValueAt"/>.</summary>
    private double TimelineXFor(double seconds)
    {
        if (!TryGetTimelineSpan(out var left, out var right))
            return 0;
        var span = SeekSlider.Maximum - SeekSlider.Minimum;
        if (span <= 0)
            return left;
        var fraction = Math.Clamp((seconds - SeekSlider.Minimum) / span, 0, 1);
        return left + fraction * (right - left);
    }

    /// <summary>Time-to-x inside the drawn waveform. The waveform keeps the whole
    /// timeline's scale even while a border is dragged; the magnified detail
    /// lives in the thumbnail above it, so a mark and the pointer never part.</summary>
    private double WaveXFor(double seconds) => TimelineXFor(seconds);

    /// <summary>The inverse of <see cref="WaveXFor"/>: the time under a waveform x.</summary>
    private double WaveValueAt(double x) => TimelineValueAt(x);

    /// <summary>The handle's centre sits on the mark: the border is 12 px wide
    /// with a 3 px bar centred in it.</summary>
    private double TimelineMarkX(double seconds)
    {
        // The border's left edge is mark - 6 (the 3 px bar centred in the 12 px
        // border). The bounds are the border's own extent - a border may hang a
        // hair past the ends and still centre its mark on the edge - not the
        // mark's, so a mark at the very start or end of the timeline keeps its
        // mark on the edge instead of being pushed six pixels inward.
        var markX = WaveXFor(seconds) - 6;
        var maxLeft = Math.Max(-6, TrimWaveformCanvas.ActualWidth - 6);
        return Math.Clamp(markX, -6, maxLeft);
    }

    private void SeekToTimelineOffset(double x)
    {
        var width = SeekSlider.ActualWidth;
        if (width <= 0.5 || SeekSlider.Maximum <= SeekSlider.Minimum)
            return;

        var value = ClampToTrimRange(TimelineValueAt(x));
        _userSeeking = false;
        SeekSlider.Value = value;
        CurrentTimeText.Text = FormatTime(value);
        AppLog.Write($"timeline click x={x:0.#}/{width:0.#} -> {value:0.###}s");
        _ = SeekAsync(value);
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => CommitSeek();

    private void SeekSlider_LostMouseCapture(object sender, MouseEventArgs e)
        => CommitSeek();

    private void Window_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndManualWindowDrag();

        // A scrub is ended by the release wherever it lands: the bar holds the
        // capture, so this is the one path that always sees the button come up.
        if (_playheadDragging)
        {
            EndPlayheadDrag();
            return;
        }

        // A release outside the slider can skip its own mouse-up handler. The
        // caret's own handler ends its drag, and must not be pre-empted here: for
        // a press that never moved there is nothing to commit.
        if (_userSeeking && !SeekSlider.IsMouseCaptureWithin)
            CommitSeek();
    }

    private void CommitSeek()
    {
        if (!_userSeeking)
            return;

        _userSeeking = false;
        _seekTrace.Report();
        _ = SeekAsync(SeekSlider.Value);
    }

    // ------------------------------------------------------------------
    // Network sharing (LAN)
    // ------------------------------------------------------------------

    private void ShareButton_Click(object sender, RoutedEventArgs e) => ShowShareWindow();

    private void ShowShareWindow()
    {
        if (_shareWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var window = new ShareWindow { Owner = this };
        window.StartHostRequested += (_, _) => _ = StartShareHostAsync();
        window.StopHostRequested += (_, _) => StopShareHost("The party ended.");
        window.RefreshRequested += (_, _) => _ = RefreshSharesAsync(window);
        window.LeaveRequested += (_, _) => _ = LeaveShareAsync(quiet: false);
        window.JoinRequested += (_, share) => _ = JoinShareAsync(share);
        window.OptionsChanged += (_, _) => ShareOptionsChanged();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_shareWindow, window))
                _shareWindow = null;
            // Stops the discovery loop from holding the port after the window is
            // gone; it would otherwise finish its current two-second listen.
            _shareWatch?.Cancel();
        };

        _shareWindow = window;
        UpdateShareWindow();
        window.Show();
        _ = RefreshSharesAsync(window);
    }

    /// <summary>
    /// The Share button doubles as the share indicator: a red LIVE chip while
    /// this PC serves the film, a blue WATCHING chip while it plays someone
    /// else's share. Without it the only sign of an active share was the panel
    /// behind the button, which is easy to close and then forget.
    /// </summary>
    /// <summary>
    /// The cheapest picture this PC can draw: Low Power Mode, or a share whose
    /// viewer turned its own picture chain off. Always the user's choice — the
    /// player never decides it from playback going badly.
    /// </summary>
    private bool LowPowerPicture => _settings.LowPowerMode ||
                               (_shareClientMode && !_settings.ShareUsePlayerSettings);

    /// <summary>
    /// The deband tier this file gets: its own bit depth picks the iteration
    /// count (see <see cref="DebandTuning"/>), and Low Power Mode leaves the
    /// pass out entirely.
    /// </summary>
    private DebandSettings CurrentDeband =>
        DebandTuning.Resolve(_media?.BitDepth ?? 0, _settings.DebandingEnabled && !LowPowerPicture);

    private void UpdateShareButtonUi()
    {
        if (_shareServer is { } server)
        {
            var viewers = server.Viewers;
            var live = (Brush)FindResource("DangerBrush");
            ShareBadge.Background = (Brush)FindResource("LiveSurfaceBrush");
            ShareLiveDot.Visibility = Visibility.Visible;
            ShareLiveDot.Background = live;
            ShareLabel.Text = viewers > 0
                ? string.Create(CultureInfo.InvariantCulture, $"LIVE · {viewers}")
                : "LIVE";
            ShareLabel.Visibility = Visibility.Visible;
            ShareLabel.Foreground = live;
            ShareIcon.Foreground = live;
            ShareLabel.FontWeight = FontWeights.Bold;
            ShareButton.ToolTip = viewers > 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"Watch party · this video to {viewers} viewer{(viewers == 1 ? string.Empty : "s")} at {server.Address}")
                : $"Watch party at {server.Address} · no viewer joined yet";
            return;
        }

        if (_shareClientMode)
        {
            var watch = (Brush)FindResource("Accent2Brush");
            ShareBadge.Background = (Brush)FindResource("WatchSurfaceBrush");
            ShareLiveDot.Visibility = Visibility.Visible;
            ShareLiveDot.Background = watch;
            ShareLabel.Text = "WATCHING";
            ShareLabel.Visibility = Visibility.Visible;
            ShareLabel.Foreground = watch;
            ShareIcon.Foreground = watch;
            ShareLabel.FontWeight = FontWeights.Bold;
            ShareButton.ToolTip = $"Watching {_shareClientName}'s party · play and pause go to the host";
            return;
        }

        var muted = (Brush)FindResource("TextMutedBrush");
        ShareBadge.Background = Brushes.Transparent;
        ShareLiveDot.Visibility = Visibility.Collapsed;
        ShareLabel.Visibility = Visibility.Collapsed;
        ShareLabel.Text = "PARTY";
        ShareLabel.Foreground = muted;
        ShareIcon.Foreground = muted;
        ShareLabel.FontWeight = FontWeights.SemiBold;
        ShareButton.ToolTip = "Start a watch party · this video to the other PCs on the local network";
    }

    // ------------------------------------------------------------------
    // Themes
    // ------------------------------------------------------------------

    /// <summary>
    /// Opens the Appearance window. It is a real window rather than a popup: the
    /// theme list is now a grid of previews, and a popup would be clamped to the
    /// control bar and covered by the mpv child window while fullscreen. One
    /// instance at a time - a second click brings the open one forward.
    /// </summary>
    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appearanceWindow is { IsVisible: true })
        {
            _appearanceWindow.Activate();
            return;
        }

        var window = new AppearanceWindow(ThemeService.Current.Id, ApplyTheme) { Owner = this };
        _appearanceWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_appearanceWindow, window))
                _appearanceWindow = null;
        };
        // Modeless, like the calibration card and the watch party: a modal dialog
        // disables its owner, so a click on the player could not reach it and the
        // card would not close the way the other two do.
        window.Show();
    }

    /// <summary>
    /// Swaps the palette in place (the XAML looks its brushes up dynamically),
    /// remembers the choice, and repaints the few colours this window holds as
    /// local values: the diagnosis brushes, the party chip and the tab pair.
    /// </summary>
    private void ApplyTheme(string id)
    {
        if (!ThemeService.Apply(id))
            return;

        _settings.ThemeId = ThemeService.Current.Id;
        _settingsService.Save(_settings);
        RefreshThemeBrushes();
        ApplyLookChrome();
        UpdateShareButtonUi();
        Sidebar.RefreshThemePaint();
        ShowStatus($"Theme · {ThemeService.Current.Name}");
    }

    /// <summary>
    /// Wears what a theme's look brings besides colours: a media mark of its own
    /// in the play button and poster art in the two bars. Read from the resource
    /// table rather than bound, because the look is a resource lookup and not a
    /// bindable state, and re-run on every apply so a theme switch never leaves
    /// the previous theme's mark on the button (0.60.79).
    /// </summary>
    private void ApplyLookChrome()
    {
        var look = TryFindResource("ThemeLookName") as string ?? LookCatalog.DefaultName;
        var marked = string.Equals(look, LookCatalog.Grand.Name, StringComparison.OrdinalIgnoreCase);

        IconPlayGlyphs.Visibility = marked ? Visibility.Collapsed : Visibility.Visible;
        LookPlayGlyphs.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
        // The mark pair keeps its own state, so it lands on the right half of the
        // crossfade without animating a change nobody asked for.
        LookPlayGlyph.Opacity = _isPaused ? 1 : 0;
        LookPauseGlyph.Opacity = _isPaused ? 0 : 1;

        // Artwork only if the look also brought an image to hang.
        var art = marked && TryFindResource("ThemeBackdropSource") is ImageSource
            ? Visibility.Visible
            : Visibility.Collapsed;
        TitleBarArt.Visibility = art;
        ControlsBarArt.Visibility = art;

        var glass = TryFindResource("ThemeGlass") is true;
        AppLog.Write($"theme: look {look}, {(glass ? "glass" : "not glass")}");
        // The backdrop only appears once there is a picture to show. Revealing it
        // with an empty Source put a 55 % black veil over a dark window for the
        // length of the first capture - a black player for a moment on every
        // switch into the glass look (0.60.80).
        WindowBackdrop.Visibility = glass && GlassBackdropImage.Source is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (glass)
        {
            // Two more flat layers of the theme's own colour over the snapshot
            // would stack into an opaque window (0.45 then 0.55 leaves 25 % of
            // the blur); the glass shows through these two, and it is the video
            // area's own surface that stays translucent instead (0.60.79).
            RootBorder.Background = Brushes.Transparent;
            IdleOverlay.Background = Brushes.Transparent;
            // The picture's own frame is a literal black, and it is the whole
            // reason the empty window stayed black while the bars were glass: the
            // frame is the body of the window when nothing is playing (0.60.79).
            VideoFrame.Background = Brushes.Transparent;

            RefreshGlassBackdrop();
            UpdateGlassTimer();
        }
        else
        {
            RootBorder.Background = (Brush)FindResource("AppBackgroundBrush");
            IdleOverlay.Background = (Brush)FindResource("VideoBackgroundBrush");
            VideoFrame.Background = Brushes.Black;
            // A snapshot belongs to the look that asked for it: keeping it left the
            // last picture of a glass theme in memory and, worse, showed it for a
            // frame the next time a glass theme was picked (0.60.80).
            GlassBackdropImage.Source = null;
            UpdateGlassTimer();
        }
    }

    /// <summary>How often the glass re-grabs what is behind the window while the
    /// look is on. The snapshot is the whole reason the glass follows the
    /// desktop, so it runs on a timer instead of only when the window is
    /// activated or moved; one BitBlt of the window's rectangle sampled 1/24 is
    /// cheap enough for this rate, and its cost is logged rather than assumed
    /// (0.60.80). Thirty a second since 2026-11-29: at five the snapshot still
    /// trailed the desktop, and the pool cost of a capture is what pays for it -
    /// the log reports both, so the rate stays a measurement (see
    /// <see cref="GlassTimer_Tick"/>).</summary>
    private const int GlassRefreshMs = 33;

    /// <summary>How long after the last move or resize the glass keeps
    /// re-capturing. Long enough to bridge the gap between two drag events,
    /// short enough that letting go ends the cost at once.</summary>
    private const int GlassDragHoldMs = 250;

    /// <summary>How long one line of capture cost covers.</summary>
    private const int GlassCostWindowMs = 10000;

    private DispatcherTimer? _glassTimer;

    /// <summary>When the window last moved or resized; the glass timer runs only
    /// inside <see cref="GlassDragHoldMs"/> of it.</summary>
    private long _glassMovedAt;
    private long _glassCapturedAt;
    private bool _glassLogged;
    private bool _glassNullLogged;
    private bool _glassInFlight;
    private long _glassWindowStart;
    private int _glassCaptures;
    private double _glassWorkMs;
    private double _glassWorstMs;
    private double _glassUiMs;
    private double _glassMeanSum;

    /// <summary>
    /// Re-grabs what is behind the window for the glass look. Cheap by design (one
    /// BitBlt of the window's rectangle, sampled down), and the only work it does
    /// is measured: <see cref="GlassTimer_Tick"/> logs what a window of captures
    /// cost, so the refresh rate stays a measurement and not a guess (0.60.80).
    /// </summary>
    private void RefreshGlassBackdrop() => _ = CaptureGlassAsync();

    /// <summary>
    /// One refresh, with the blit on the pool: the window's thread does the
    /// exclusion toggle and the assignment, nothing else. Single flight, so a
    /// capture that outlived its interval cannot stack a second one on top.
    /// </summary>
    private async Task CaptureGlassAsync()
    {
        if (_glassInFlight)
            return;

        // Keyed on the look, not on the backdrop's visibility: the backdrop stays
        // hidden until the first picture exists, so a visibility test here would
        // wait forever for the capture that reveals it (0.60.80).
        if (TryFindResource("ThemeGlass") is not true || !IsLoaded)
            return;

        var now = Environment.TickCount64;
        // The floor stops an activation, a move and a timer tick from stacking
        // three captures in the same moment; it sits under the interval so the
        // timer's own rate is the one the log reports.
        if (now - _glassCapturedAt < 20)
            return;

        _glassInFlight = true;
        GlassCapture shot;
        try
        {
            shot = await GlassBackdrop.CaptureAsync(this);
        }
        catch (Exception ex)
        {
            AppLog.Write($"theme glass: capture threw ({ex.GetType().Name})");
            return;
        }
        finally
        {
            _glassInFlight = false;
        }

        _glassCaptures++;
        _glassWorkMs += shot.WorkMs;
        _glassWorstMs = Math.Max(_glassWorstMs, shot.WorkMs);
        _glassUiMs += shot.UiMs;
        _glassMeanSum += shot.Mean;

        if (shot.Image is null)
        {
            if (!_glassNullLogged)
            {
                _glassNullLogged = true;
                AppLog.Write(
                    $"theme glass: no capture (visible={IsVisible}, state={WindowState}, " +
                    $"work {shot.WorkMs:0.0} ms)");
            }

            return;
        }

        // A switch may have landed while the blit was running: only the look that
        // asked for this picture may show it.
        if (TryFindResource("ThemeGlass") is not true)
            return;

        GlassBackdropImage.Source = shot.Image;
        // Now there is something to look through, reveal it.
        if (WindowBackdrop.Visibility != Visibility.Visible)
            WindowBackdrop.Visibility = Visibility.Visible;
        _glassCapturedAt = now;
        if (!_glassLogged)
        {
            _glassLogged = true;
            AppLog.Write(
                $"theme glass: backdrop {shot.Image.PixelWidth}x{shot.Image.PixelHeight} captured behind the window " +
                $"(mean {shot.Mean:0.0}, alpha was {shot.Alpha})");
        }
    }

    private void GlassTimer_Tick(object? sender, EventArgs e)
    {
        RefreshGlassBackdrop();

        // The drag may have ended between two ticks: this is what stops the
        // timer, so the window is not re-capturing a still desktop.
        UpdateGlassTimer();

        var span = Environment.TickCount64 - _glassWindowStart;
        if (span < GlassCostWindowMs)
            return;

        LogGlassCost(span);
        _glassWindowStart = Environment.TickCount64;
    }

    /// <summary>
    /// The price of the live glass, in the log: how often the capture ran, what
    /// one cost on average and at worst, and what share of one core the lot took.
    /// Written once per <see cref="GlassCostWindowMs"/> while the look is on, and
    /// once more when it is turned off or the window leaves the screen.
    /// </summary>
    private void LogGlassCost(long spanMs = 0)
    {
        if (_glassCaptures == 0)
            return;

        if (spanMs <= 0)
            spanMs = Math.Max(1, Environment.TickCount64 - _glassWindowStart);

        var perSecond = _glassCaptures * 1000.0 / spanMs;
        var average = _glassWorkMs / _glassCaptures;
        var uiAverage = _glassUiMs / _glassCaptures;
        var meanAverage = _glassMeanSum / _glassCaptures;
        var uiLoad = _glassUiMs * 100.0 / spanMs;
        AppLog.Write(
            $"theme glass: {_glassCaptures} captures in {spanMs / 1000.0:0.0} s " +
            $"({perSecond:0.0}/s) · {average:0.0} ms each on the pool, worst {_glassWorstMs:0.0} ms · " +
            $"{uiAverage:0.0} ms on the UI thread · {uiLoad:0.00} % of one core · " +
            $"snapshot mean {meanAverage:0.0}");

        _glassCaptures = 0;
        _glassWorkMs = 0;
        _glassWorstMs = 0;
        _glassUiMs = 0;
        _glassMeanSum = 0;
    }

    /// <summary>The window moved or resized: capture now, and keep the timer
    /// awake for the length of the drag.</summary>
    private void GlassMoved()
    {
        _glassMovedAt = Environment.TickCount64;
        RefreshGlassBackdrop();
        UpdateGlassTimer();
    }

    /// <summary>Runs the capture timer exactly while the glass look is on screen.</summary>

    private void UpdateGlassTimer()
    {
        if (_glassTimer is null)
            return;

        var onScreen = TryFindResource("ThemeGlass") is true &&
                       IsLoaded &&
                       WindowState != WindowState.Minimized &&
                       Environment.TickCount64 - _glassMovedAt <= GlassDragHoldMs;

        if (onScreen)
        {
            if (!_glassTimer.IsEnabled)
            {
                _glassWindowStart = Environment.TickCount64;
                _glassTimer.Start();
            }

            return;
        }

        if (!_glassTimer.IsEnabled)
            return;

        _glassTimer.Stop();
        if (Environment.TickCount64 - _glassWindowStart >= GlassCostWindowMs)
            LogGlassCost();
        _glassWindowStart = Environment.TickCount64;
    }

    private void RefreshThemeBrushes()
    {
        LoadDiagnosisBrushes();
        // A DropShadowEffect holds a Color, so it cannot follow a brush lookup.
        DropDiagnosisGlow.Color = ThemeService.Color("warning");
    }

    private void UpdateShareWindow()
    {
        UpdateShareButtonUi();

        var window = _shareWindow;
        if (window is null)
            return;

        window.SetFile(_currentFile is null || _shareClientMode ? null : Path.GetFileName(_currentFile));
        window.SetHost(_shareServer is { } server
            ? new ShareHostInfo(server.Address, Path.GetFileName(_currentFile) ?? "video",
                                server.Viewers, server.RequiredDelay)
            : null);
        window.SetClientMode(_shareClientMode ? _shareClientName : null);
        window.SetOptions(_settings.ShareBufferSeconds, _settings.ShareUsePlayerSettings);
    }

    /// <summary>A buffer or picture-setting change applies to the next join and,
    /// while this PC is watching a share, to the delay it asks the host for on
    /// its next registration (every four seconds).</summary>
    private void ShareOptionsChanged()
    {
        if (_shareWindow is not { } window)
            return;

        _settings.ShareBufferSeconds = window.BufferSeconds;
        _settings.ShareUsePlayerSettings = window.UsePlayerSettings;
        _settingsService.Save(_settings);

        if (_shareClientMode && _shareRoundTrip > 0)
        {
            _shareDelay = ShareRules.CompensatedDelay(_shareRoundTrip, _settings.ShareBufferSeconds);
            _shareWindow?.SetStatus(string.Create(CultureInfo.InvariantCulture,
                $"Buffer {_settings.ShareBufferSeconds:0.00} s · the viewer re-syncs within a few seconds."));
        }
    }

    private async Task StartShareHostAsync()
    {
        if (_currentFile is null || _duration <= 0.05)
        {
            ShowStatus("Load a video before starting a watch party.", isError: true);
            return;
        }

        if (_shareClientMode)
        {
            ShowStatus("Leave the party you are watching before starting your own.", isError: true);
            return;
        }

        if (_shareServer is not null)
            return;

        try
        {
            var meta = new ShareMeta(
                Path.GetFileName(_currentFile) ?? "video",
                _duration,
                _media?.Width ?? 0,
                _media?.Height ?? 0,
                _media?.Fps ?? _sourceFps,
                _media?.IsHdr ?? false,
                BitrateMbps(_currentFile, _duration));
            var server = ShareServer.Start(_currentFile, Environment.MachineName, meta);
            server.DelayChanged += ShareServer_DelayChanged;
            server.ControlRequested += ShareServer_ControlRequested;
            _shareServer = server;

            _shareSampleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _shareSampleTimer.Tick += ShareSampleTimer_Tick;
            _shareSampleTimer.Start();
            await SampleSharePositionAsync();

            UpdateShareWindow();
            _shareWindow?.SetStatus($"Watch party at {server.Address}. On the other PC, open Savitar Player and press Party.");
            ShowStatus($"Watch party started at {server.Address}", duration: TimeSpan.FromSeconds(6));
            AppLog.Write($"share host: {server.Address} file={_currentFile}");
        }
        catch (Exception ex)
        {
            ShowStatus("Could not start the party: " + ex.Message, isError: true);
            _shareWindow?.SetStatus("Could not start sharing: " + ex.Message, true);
            AppLog.Write("share host failed: " + ex);
        }
    }

    /// <summary>Average bitrate of the shared file, so the viewer's list can tell
    /// a 4K remux from a 1080p download before joining it.</summary>
    private static double BitrateMbps(string path, double duration)
    {
        try
        {
            if (duration <= 0.05 || path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return 0;
            var bytes = new FileInfo(path).Length;
            return Math.Round(bytes * 8 / duration / 1_000_000, 1);
        }
        catch
        {
            return 0;
        }
    }

    private void StopShareHost(string? message = null)
    {
        _shareSampleTimer?.Stop();
        _shareSampleTimer = null;

        var server = _shareServer;
        _shareServer = null;
        if (server is not null)
        {
            server.DelayChanged -= ShareServer_DelayChanged;
            server.ControlRequested -= ShareServer_ControlRequested;
            _ = server.DisposeAsync();
        }

        if (_shareAudioDelay != 0)
        {
            _shareAudioDelay = 0;
            _ = ApplyShareAudioDelayAsync();
        }

        UpdateShareWindow();
        if (message is not null)
        {
            _shareWindow?.SetStatus(message);
            ShowStatus(message);
        }
    }

    /// <summary>
    /// The host doubles as the speaker for every viewer: its own picture is
    /// ahead of theirs by the viewer's delay, so the host delays its audio by
    /// exactly that much. The value is folded into <see cref="AudioDelaySeconds"/>,
    /// which keeps the A/V-sync guard from treating it as a regression.
    /// </summary>
    private void ShareServer_DelayChanged(double delay)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_shuttingDown)
                return;

            // The host's own sound takes the compensation only while it is too
            // small to be heard as a lip-sync error (ShareRules
            // .HostAudioCompensationMaxSeconds). At the wide buffer the viewer
            // simply sits 0.6 s behind and each room keeps its own sync (0.60.31).
            var compensation = ShareRules.HostAudioCompensation(delay);
            _shareAudioDelay = compensation;
            UpdateShareWindow();
            _ = ApplyShareAudioDelayAsync();
            if (compensation > 0.01)
            {
                _shareWindow?.SetStatus(string.Create(CultureInfo.InvariantCulture,
                    $"Host sound delayed {compensation:0.00} s so both rooms hear the same moment."));
                AppLog.Write($"share: host audio delay {compensation:0.###}s");
            }
            else if (delay > ShareRules.HostAudioCompensationMaxSeconds)
            {
                _shareWindow?.SetStatus(string.Create(CultureInfo.InvariantCulture,
                    $"Wide buffer: the viewer is {delay:0.00} s behind and each room keeps its own lip sync."));
                AppLog.Write($"share: host audio left alone, viewer {delay:0.###}s behind");
            }
        }));
    }

    private async Task ApplyShareAudioDelayAsync()
    {
        if (!_mpvReady)
            return;
        try
        {
            await _mpv.SetPropertyAsync("audio-delay", TotalAudioDelaySeconds);
        }
        catch
        {
            // mpv is between starts; the next launch carries the summed delay.
        }
    }

    private async void ShareSampleTimer_Tick(object? sender, EventArgs e)
    {
        if (_shareServer is null)
            return;
        await SampleSharePositionAsync();
        UpdateShareWindow();
    }

    private async Task SampleSharePositionAsync()
    {
        var server = _shareServer;
        if (server is null || !_mpvReady)
            return;

        // Published on every tick whatever the state: mpv reports time-pos as
        // unavailable for a moment around a pause, and skipping the anchor then
        // left the server extrapolating an older *playing* clock, which is why
        // a paused host still looked like a playing one to every viewer.
        var paused = await GetBoolSafeAsync("pause") ?? _isPaused;
        var position = await GetDoubleSafeAsync("time-pos") ?? _lastTimePos;
        server.Anchor(position, paused, Math.Clamp(_settings.PlaybackSpeed, 0.25, 4.0));
    }

    /// <summary>
    /// A viewer pressed play or pause. The host is the reference clock, so the
    /// host moves and every viewer follows its published state; that is what
    /// makes one room's pause stop the film in every room on the same frame.
    /// </summary>
    private void ShareServer_ControlRequested(string action)
        => Dispatcher.BeginInvoke(new Action(() => _ = ApplyShareControlAsync(action)));

    private async Task ApplyShareControlAsync(string action)
    {
        if (_shareServer is null || !_mpvReady)
            return;

        var paused = action switch
        {
            "pause" => true,
            "play" => false,
            _ => !_isPaused
        };
        if (paused == _isPaused)
        {
            await SampleSharePositionAsync();
            return;
        }

        try
        {
            await _mpv.SetPropertyAsync("pause", paused);
            _isPaused = paused;
            UpdatePlaybackUi();
            // Answer at once instead of waiting for the 250 ms sampler, so the
            // viewer that asked stops within a few milliseconds of this PC.
            await SampleSharePositionAsync();
            _shareWindow?.SetStatus(paused
                ? "Paused from another PC · the party is stopped."
                : "Playing again · someone else pressed play.");
            AppLog.Write($"share host: viewer asked for {action} -> paused={paused}");
        }
        catch
        {
            // mpv is between starts; the next sample republishes reality.
        }
    }

    /// <summary>
    /// Fills the share list and keeps listening while the window is open.
    ///
    /// A host announces on its own schedule, so one two-second listen can land
    /// between two announcements and report an empty network - which is why the
    /// list needed a manual Refresh the first time. The loop only replaces the
    /// list when it finds something, so nothing the viewer selected is lost.
    /// </summary>
    private async Task RefreshSharesAsync(ShareWindow window)
    {
        _shareWatch?.Cancel();
        var watch = new CancellationTokenSource();
        _shareWatch = watch;

        window.SetBusy(true);
        var first = true;
        try
        {
            while (!watch.IsCancellationRequested && ReferenceEquals(_shareWindow, window))
            {
                var shares = await ShareClient.DiscoverAsync(TimeSpan.FromSeconds(2), watch.Token);
                if (!ReferenceEquals(_shareWindow, window) || watch.IsCancellationRequested)
                    return;

                if (shares.Count > 0)
                {
                    window.SetBusy(false);
                    window.SetShares(shares);
                    window.SetStatus(string.Empty);
                    return;
                }

                window.SetBusy(false);
                window.SetStatus(first
                    ? "No other PC is hosting a party right now."
                    : "No other PC is hosting a party right now · still looking…");
                first = false;

                await Task.Delay(400, watch.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed or Refresh was pressed again.
        }
        catch (Exception ex)
        {
            window.SetStatus("Could not search the network: " + ex.Message, true);
        }
        finally
        {
            if (ReferenceEquals(_shareWatch, watch))
                window.SetBusy(false);
        }
    }

    private async Task JoinShareAsync(DiscoveredShare share)
    {
        // The window is about to say "Connecting…"; a still-running watch would
        // overwrite that line with its own every two seconds.
        _shareWatch?.Cancel();

        if (_shareClientMode)
            await LeaveShareAsync(quiet: true);
        StopShareHost();

        ShareClient? client = null;
        try
        {
            _shareWindow?.SetStatus($"Connecting to {share.Name}…");
            client = new ShareClient(share);
            var roundTrip = await client.PingAsync();
            _shareRoundTrip = roundTrip;
            _shareDelay = ShareRules.CompensatedDelay(roundTrip, _settings.ShareBufferSeconds);
            var applied = await client.RegisterAsync(_shareClientId, _shareDelay);
            _shareDelay = applied;
            var state = await client.FetchAsync();

            _shareClient = client;
            _shareClientName = share.Name;

            // Connected is what Watch promises, and it is reached here - the
            // registration and the first state are done. The window used to stay
            // open until the film was playing, which on a 4K generator chain is
            // several seconds of a panel that had already done its job (0.60.27).
            _shareWindow?.Close();

            await OpenSharedAsync(client, state, applied);
        }
        catch (Exception ex)
        {
            if (client is not null)
            {
                await client.LeaveAsync(_shareClientId);
                client.Dispose();
            }

            _shareClient = null;
            _shareClientName = null;
            _shareClientMode = false;
            _shareWindow?.SetStatus("Could not join the party: " + ex.Message, true);
            ShowStatus("Could not join the party: " + ex.Message, isError: true);
            AppLog.Write("share join failed: " + ex);
            UpdateShareWindow();
        }
    }

    private async Task OpenSharedAsync(ShareClient client, ShareState state, double delay)
    {
        var version = Interlocked.Increment(ref _openVersion);
        await _lifecycleLock.WaitAsync();
        try
        {
            if (version != _openVersion)
                return;

            _isBusy = true;
            if (_trimMode || _trimExportDialog is not null)
                CancelTrimMode();
            if (_photoMode)
                ExitPhotoMode();

            _shareClientMode = true;
            _currentFile = client.MediaUrl;
            _folderVideos = Array.Empty<string>();
            _media = new MediaInfo
            {
                Path = _currentFile,
                Width = state.Width,
                Height = state.Height,
                Fps = state.Fps,
                Duration = state.Duration,
                IsHdr = state.IsHdr
            };
            _sourceFps = state.Fps;
            _duration = state.Duration;
            _isPaused = state.Paused;
            _atEnd = false;
            _subtitleSid = 0;
            _subtitleDelay = 0;
            _subtitlesVisible = _settings.SubtitlesVisible;
            _subtitleTracks.Clear();
            ResetFrameStats();
            _lastDropCount = -1;
            _dropWarningShown = false;
            ResetTimelineUi();
            UpdateMediaInfoUi();
            UpdateFramegenUi();
            UpdatePlaybackUi();

            ShowVideoLoading(_currentFile);
            ShowVideoSurface(true);
            await EnsureHostReadyAsync();
            if (version != _openVersion)
                return;
            await StopMpvAsync();
            _displayModes.RestoreAll();

            // The viewer's own picture chain is its own choice: unmapped it
            // plays source frames, otherwise the shared video runs through the
            // same upscaling, debanding and frame generation this PC uses for
            // every local file (the host only ever sends the raw file).
            var plan = CreatePlan(state.Fps,
                _settings.ShareUsePlayerSettings ? null : FrameGenerationMode.Off);
            _shareAppliedSpeed = Math.Clamp(_settings.PlaybackSpeed, 0.25, 2.0);
            _shareSeekLead = 0;
            _shareResyncing = false;
            _sharePauseApplying = false;
            _shareResyncCount = 0;
            _shareResyncSince = DateTime.MinValue;
            _shareResyncLast = DateTime.MinValue;
            _shareStarvedWarningAt = DateTime.MinValue;
            _sharePauseRequestUntil = DateTime.MinValue;
            _lightPictureWarnedAt = DateTime.MinValue;
            var now = DateTime.UtcNow;
            var target = ShareRules.SyncTarget(state.ToTimeline(now), now, _shareDelay);
            await StartPlaybackAsync(_currentFile, plan, target, paused: state.Paused);

            StartShareSync();
            UpdateShareWindow();
            _shareWindow?.SetStatus(string.Create(CultureInfo.InvariantCulture,
                $"Watching {client.Name} · buffer {_shareDelay:0.00} s · sound plays on this PC too."));
            ShowStatus(string.Create(CultureInfo.InvariantCulture,
                    $"Watching {client.Name}'s party · sound plays here too, {_shareDelay:0.00} s behind the host"),
                duration: TimeSpan.FromSeconds(8));
            AppLog.Write($"share client: joined {client.Name} at {target:0.###}s delay={_shareDelay:0.###}s mode={plan.Mode}");

            // The Share window closed when the join was confirmed; this only
            // covers a window opened again while the stream was still opening.
            _shareWindow?.Close();
        }
        catch (Exception ex)
        {
            _shareClientMode = false;
            _currentFile = null;
            _duration = 0;
            _media = null;
            _plan = null;
            _folderVideos = Array.Empty<string>();
            ResetTimelineUi();
            UpdateMediaInfoUi();
            UpdatePlaybackUi();
            ShowVideoSurface(false);
            ShowStatus("Could not open the party's video: " + ex.Message, isError: true);
            AppLog.Write("share open failed: " + ex);
        }
        finally
        {
            _isBusy = false;
            _lifecycleLock.Release();
        }
    }

    private void StartShareSync()
    {
        _shareSyncCts?.Cancel();
        var cts = new CancellationTokenSource();
        _shareSyncCts = cts;
        _ = ShareSyncLoopAsync(cts.Token);
    }

    /// <summary>
    /// Keeps the viewer's picture on the host's clock. Pause and play follow the
    /// host; a drift under half a second is walked out with a small playback
    /// speed change instead of a seek, so timing noise never jumps the picture,
    /// and only a drift past half a second is corrected exactly. The host's own
    /// audio delay is re-read on every registration because a second viewer can
    /// raise it.
    /// </summary>
    private async Task ShareSyncLoopAsync(CancellationToken cancellationToken)
    {
        var sinceRegister = DateTime.UtcNow;
        var first = true;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!first)
                    // Fast enough that a pause started on either PC reaches the
                    // other while it still feels like the same moment.
                    await Task.Delay(TimeSpan.FromSeconds(0.6), cancellationToken);
                first = false;

                var client = _shareClient;
                if (client is null || !_mpvReady)
                    continue;

                try
                {
                    if ((DateTime.UtcNow - sinceRegister).TotalSeconds >= 4)
                    {
                        sinceRegister = DateTime.UtcNow;
                        _shareDelay = await client.RegisterAsync(_shareClientId, _shareDelay, cancellationToken);
                    }

                    var state = await client.FetchAsync(cancellationToken);
                    _shareHostPaused = state.Paused;

                    // Pause and play are the host's. A viewer's button sends a
                    // command (ToggleSharePauseAsync) and the host publishes the
                    // result; a request still travelling gets two seconds before
                    // the published state may overrule it.
                    if (state.Paused == _isPaused)
                    {
                        _sharePauseRequestUntil = DateTime.MinValue;
                    }
                    else if (DateTime.UtcNow >= _sharePauseRequestUntil && !_sharePauseApplying)
                    {
                        // A property write waits on mpv's player thread while a
                        // filter rebuild holds it, up to the client's two-second
                        // lock - so the write is started here and left to finish.
                        // Awaiting it held the whole poll, and the host's next
                        // command (or its next pause) waited with it (0.60.23).
                        _sharePauseApplying = true;
                        _ = ApplySharePauseAsync(state.Paused);
                    }

                    // While the two disagree, either the pause is being applied
                    // or this PC is waiting for the host to confirm its own
                    // request; correcting the clock against a state that is one
                    // command behind would undo it and drag a stopped picture.
                    if (state.Paused != _isPaused)
                        continue;

                    var baseSpeed = Math.Clamp(_settings.PlaybackSpeed, 0.25, 4.0);
                    var now = DateTime.UtcNow;
                    var target = ShareRules.SyncTarget(state.ToTimeline(now), now, _shareDelay);
                    var position = await GetDoubleSafeAsync("time-pos");
                    if (position is { } local && !_shareResyncing)
                    {
                        if (ShareRules.NeedsResync(local, target, state.Paused))
                        {
                            // Off the clock, the seek has to be aimed where the
                            // host will be when it lands, and no second seek may
                            // start while one is in flight: the log of 0.60.18's
                            // share read `490.656 -> 492.144`, `492.144 -> 493.707`
                            // and so on once a second, because each seek was
                            // cancelled by the next (see ResyncShareAsync).
                            //
                            // It runs beside the poll rather than inside it. A
                            // seek rebuilds the whole filter chain, and a property
                            // write that lands during that rebuild waits on mpv's
                            // player thread - so awaiting it here would hold the
                            // host's pause for the length of the seek (0.60.21).
                            _shareResyncing = true;
                            _ = RunShareResyncAsync(target, baseSpeed, local);
                        }
                        else if (!state.Paused)
                        {
                            var wanted = ShareRules.CatchUpSpeed(local - target, baseSpeed);
                            if (Math.Abs(wanted - _shareAppliedSpeed) > 0.004)
                            {
                                AppLog.Write(string.Create(CultureInfo.InvariantCulture,
                                    $"share catch-up: drift {local - target:+0.000;-0.000;0.000}s speed {wanted:0.###}x"));
                                // Written optimistically and pushed beside the
                                // poll: this is the same two-second lock as the
                                // pause, and a rebuild must not freeze the clock
                                // checks behind it.
                                _shareAppliedSpeed = wanted;
                                _ = PushShareSpeedAsync(wanted);
                            }
                        }
                    }

                    await WarnIfShareStarvedAsync(now, state.Paused);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // A dropped poll is expected; the next one catches up.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Leaving the share.
        }
    }

    private async Task SetShareSpeedAsync(double speed)
    {
        try
        {
            await _mpv.SetPropertyAsync("speed", Math.Round(speed, 3));
            _shareAppliedSpeed = speed;
        }
        catch
        {
            // The next poll retries.
        }
    }

    /// <summary>
    /// Puts the viewer back on the host's clock in one seek, aimed at where the
    /// host will be when the seek lands.
    ///
    /// An exact seek is not instant: at 4K with a generator in the chain it
    /// rebuilds the filter and takes a second or more. Seeking to the clock as
    /// it stands therefore arrives that far behind, the next poll measures the
    /// same lag and seeks again, and the picture never stops jumping. The offset
    /// is the measured time the last seeks took, averaged so one slow seek does
    /// not overshoot every later one. Waiting for `seeking` to clear is the other
    /// half: until mpv has landed, `time-pos` still reports the old position.
    /// </summary>
    /// <summary>
    /// Pushes a catch-up speed beside the poll. A write that fails marks the
    /// applied speed unknown (-1, outside any real rate) so the next poll issues
    /// it again instead of believing a nudge that never landed.
    /// </summary>
    private async Task PushShareSpeedAsync(double speed)
    {
        try
        {
            await _mpv.SetPropertyAsync("speed", Math.Round(speed, 3));
        }
        catch
        {
            _shareAppliedSpeed = -1;
        }
    }

    /// <summary>
    /// Applies the host's pause or play beside the share poll, never inside it.
    /// `_isPaused` follows only once mpv has accepted the write, so a write that
    /// fails leaves the next poll free to try again, and one that is merely slow
    /// does not stop the poll from reading the host.
    /// </summary>
    private async Task ApplySharePauseAsync(bool paused)
    {
        try
        {
            await _mpv.SetPropertyAsync("pause", paused);
            _isPaused = paused;
            UpdatePlaybackUi();
        }
        catch
        {
            // The next poll retries.
        }
        finally
        {
            _sharePauseApplying = false;
        }
    }

    /// <summary>
    /// One resync, run beside the poll that asked for it. The flag that keeps a
    /// second seek from starting is cleared here, in every case.
    /// </summary>
    private async Task RunShareResyncAsync(double target, double baseSpeed, double from)
    {
        try
        {
            await ResyncShareAsync(target, baseSpeed, from);
        }
        catch (Exception ex)
        {
            AppLog.Write("share resync failed: " + ex.Message);
        }
        finally
        {
            _shareResyncing = false;
        }
    }

    private async Task ResyncShareAsync(double target, double baseSpeed, double from)
    {
        var started = DateTime.UtcNow;
        var destination = ShareRules.SeekDestination(target, _shareSeekLead, _duration);

        await _mpv.CommandAsync("seek", destination, "absolute+exact");

        var deadline = started.AddSeconds(4);
        while (DateTime.UtcNow < deadline &&
               (await GetBoolSafeAsync("seeking")) is true)
        {
            await Task.Delay(20);
        }

        // The seek has landed but the position only means something once a frame
        // from it has been painted; the same short settle a manual seek uses.
        await Task.Delay(120);
        await SetShareSpeedAsync(baseSpeed);

        _shareSeekLead = ShareRules.NextSeekLead(
            _shareSeekLead, (DateTime.UtcNow - started).TotalSeconds);

        // The window runs from the *previous* resync, not from the first of a
        // burst: resyncs four seconds apart (a 4K generator's seek takes that
        // long) reset their own window before reaching four, so the box kept
        // saying "Playback is smooth" over a picture that jumped every four
        // seconds - six in a row in the 0.60.26 two-instance test. Twenty quiet
        // seconds is what starts a new burst.
        if (_shareResyncCount == 0 || (DateTime.UtcNow - _shareResyncLast).TotalSeconds > 20)
        {
            _shareResyncCount = 0;
            _shareResyncSince = DateTime.UtcNow;
        }
        _shareResyncCount++;
        _shareResyncLast = DateTime.UtcNow;

        AppLog.Write(string.Create(CultureInfo.InvariantCulture,
            $"share sync: {from:0.###}s -> {destination:0.###}s (lead {_shareSeekLead:0.00}s)"));
    }

    /// <summary>mpv pauses on its own when the demuxer cache runs dry, which is
    /// the honest signal that the network cannot feed the file: say so instead
    /// of leaving a viewer looking at a frozen picture with no explanation.</summary>
    private async Task WarnIfShareStarvedAsync(DateTime now, bool paused)
    {
        if (paused || (now - _shareStarvedWarningAt).TotalSeconds < 20)
            return;

        var buffering = await GetIntSafeAsync("cache-buffering-state");
        if (buffering is not { } level || level >= 60)
            return;

        _shareStarvedWarningAt = now;
        _shareWindow?.SetStatus(string.Create(CultureInfo.InvariantCulture,
            $"This PC is not keeping up with the file ({level} % buffered). Raise Buffer in Watch Party, or use a wired network."), true);
        AppLog.Write($"share: buffering at {level}%");
    }

    private async Task LeaveShareAsync(bool quiet)
    {
        _shareSyncCts?.Cancel();
        _shareSyncCts = null;
        _shareDelay = 0;
        _shareRoundTrip = 0;
        _shareAppliedSpeed = Math.Clamp(_settings.PlaybackSpeed, 0.25, 2.0);
        _sharePauseRequestUntil = DateTime.MinValue;
        _lightPictureWarnedAt = DateTime.MinValue;

        var client = _shareClient;
        _shareClient = null;
        var wasClient = _shareClientMode;
        _shareClientMode = false;
        _shareClientName = null;

        if (client is not null)
        {
            await client.LeaveAsync(_shareClientId);
            client.Dispose();
        }

        UpdateShareWindow();
        if (!wasClient || quiet)
            return;

        Interlocked.Increment(ref _openVersion);
        await StopMpvAsync();
        _mpvReady = false;
        _currentFile = null;
        _duration = 0;
        _sourceFps = 0;
        _media = null;
        _plan = null;
        _isPaused = true;
        _folderVideos = Array.Empty<string>();
        ResetTimelineUi();
        UpdateMediaInfoUi();
        UpdateFramegenUi();
        UpdatePlaybackUi();
        ShowVideoSurface(false);
        ShowStatus("Left the party.");
        AppLog.Write("share client: left");
    }

    // ------------------------------------------------------------------
    // Trim / clip
    // ------------------------------------------------------------------

    private void TrimButton_Click(object sender, RoutedEventArgs e)
    {
        if (_shareClientMode)
        {
            ShowStatus("Trimming is not available during a watch party.", isError: true);
            return;
        }

        if (_trimMode)
            CancelTrimMode();
        else
            EnterTrimMode();
    }

    /// <summary>
    /// The one door every surface that could be sold asks before it opens, and it
    /// now answers yes to everyone: Export is free (release plan, section 1,
    /// 2026-11-29), so nothing is locked and nothing can reach the unlock card
    /// from here. The helper stays because the call sites are the thing worth
    /// having - the Trim Mode button and <see cref="OpenTrimExportDialog"/> both
    /// go through it, so the day a feature is sold again there is one place to
    /// ask instead of several to remember.
    ///
    /// Nothing else in the player consults a licence at all: trimming, the tour,
    /// the watch party and sharing with one other person never did.
    /// </summary>
    private bool ExportAllowed() => true;

    /// <summary>Opens the export window for the current trim range. This is the
    /// only entry point now: the window no longer opens when a mark is placed.</summary>
    private void TrimExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentFile is null)
        {
            ShowStatus("Load a video before exporting.", isError: true);
            return;
        }

        // Export is the paid add-on. The button says so here, before a dialog
        // opens or an encode starts, instead of failing halfway through.
        if (!ExportAllowed())
            return;

        if (!_trimMode)
            EnterTrimMode();

        if (_trimIn is not null && _trimOut is not null)
            OpenTrimExportDialog();
    }

    private void TrimStartJumpButton_Click(object sender, RoutedEventArgs e) => SeekToTrimMark(atEnd: false);

    private void TrimEndJumpButton_Click(object sender, RoutedEventArgs e) => SeekToTrimMark(atEnd: true);

    /// <summary>Jumps the picture to one of the two marks. The marked zone can
    /// span a whole feature, so the frames a clip will start and end on are not
    /// reachable by dragging a handle - this lands on them directly, and Home /
    /// End do the same from the keyboard.</summary>
    private void SeekToTrimMark(bool atEnd)
    {
        if (!_trimMode)
            return;

        if ((atEnd ? _trimOut : _trimIn) is not double position)
            return;

        // The timeline's own readout would otherwise stay frozen over the video.
        HideTimelineHover();
        // Playing from the end mark has to stop there again.
        _trimOutReached = false;
        // The bar and clock move before the seek lands, exactly as a dragged
        // handle does; setting the slider raises no seek of its own.
        SeekSlider.Value = position;
        CurrentTimeText.Text = FormatTime(position);
        _ = SeekAsync(position);
    }

    private void EnterTrimMode()
    {
        if (_currentFile is null)
        {
            ShowStatus("Load a video before trimming.", isError: true);
            return;
        }

        // A clip is a window between two marks, so a source with no duration has
        // nothing to mark: mpv reports no `duration` for a live stream, and the
        // range it left behind was 0 to 0 - the export dialog opened on it and
        // the encode failed on "the clip end must be after its start". The mode is
        // refused where it is asked for, with the reason, instead (2026-11-30).
        if (_duration <= 0.05)
        {
            ShowStatus(MediaFormats.IsNetworkUrl(_currentFile)
                    ? "This stream has no end, so there is nothing to trim - a live stream cannot be exported."
                    : "This video has no duration yet, so there is nothing to trim.",
                isError: true);
            return;
        }

        _trimMode = true;
        _trimOutReached = false;
        // The clip being trimmed does not need frame generation: every seek
        // in trim mode rebuilds the generating chain anyway, so keeping RIFE /
        // SVPflow warm only added GPU work to the seek. The mode is put back on
        // exit (CancelTrimMode), not saved into the settings.
        _trimSavedSmoothMotion = _settings.SmoothMotion;
        SetFrameGenerationMode(FrameGenerationMode.Off);
        // The labelled Export Clip button belongs to Trim Mode only; outside it
        // the scissors is the single, unambiguous entry point. The two mark chips
        // share that rule: they mean nothing while there are no marks.
        TrimExportButton.Visibility = Visibility.Visible;
        HideTrimJumpChip();
        // The scissors keep a glow and turn the accent blue for as long as Trim
        // Mode is on - the same treatment the HW badge uses when hardware
        // decoding is active - so the mode is readable from the bar itself and
        // not only from the shaded timeline.
        UiFx.SetPersistentGlow(TrimButton, true);
        TrimIcon.Foreground = (Brush)FindResource("Accent2Brush");
        AppLog.Write("trim mode: entered");
        // The whole film is the initial clip; the two handles mark its ends.
        // C toggles the mode, it does not place marks any more.
        _trimIn = 0;
        _trimOut = _duration > 0.05 ? _duration : null;
        ClearWaveZoom();
        _trimFrameSeconds = _sourceFps > 0 ? 1.0 / _sourceFps : (1.0 / 24.0);
        // The waveform starts on media open; this is only a nudge for a file
        // whose pass failed or is still running (the service joins an in-flight
        // pass instead of decoding the same film twice).
        if (_trimPeaks is null)
            _ = LoadWaveformAsync(_currentFile, _duration, _openVersion);
        // Trim Mode holds a marked zone rather than a playing timeline: the
        // movie pauses under the mark, and the handles' release-seek moves it.
        if (!_isPaused)
            _ = TogglePauseAsync();
        RedrawTrimOverlay();
        ShowStatus("Trim Mode: drag the start/end handles · left/right arrow steps one frame · hover a mark to jump to it · Export opens the clip window · C or Esc leaves trim",
                    duration: TimeSpan.FromSeconds(6));
    }

    private void CancelTrimMode()
    {
        _trimMode = false;
        _trimOutReached = false;
        TrimExportButton.Visibility = Visibility.Collapsed;
        HideTrimJumpChip();
        UiFx.SetPersistentGlow(TrimButton, false);
        // Back to the toned-down white the row rests at, not pure white.
        TrimIcon.Foreground = (Brush)FindResource("TextMutedBrush");
        _trimIn = null;
        _trimOut = null;
        _dragTrimHandle = 0;
        ClearWaveZoom();
        TrimInHandle.Visibility = Visibility.Collapsed;
        TrimOutHandle.Visibility = Visibility.Collapsed;

        // Detach before closing: the dialog's Closed handler ends Trim Mode
        // itself, and clearing the field first makes that handler a no-op
        // instead of re-entering this method.
        var dialog = _trimExportDialog;
        _trimExportDialog = null;
        if (dialog is not null)
        {
            try { _trimExportCts?.Cancel(); } catch { /* best effort */ }
            try { dialog.Close(); } catch { /* already closing */ }
        }

        // Leaving Trim Mode hands frame generation back to the saved mode so the
        // next seek plays with the interpolation the user had chosen.
        if (_trimSavedSmoothMotion is FrameGenerationMode saved && saved != FrameGenerationMode.Off)
            SetFrameGenerationMode(saved);
        _trimSavedSmoothMotion = null;
        // The waveform stays: it is a normal part of the timeline now and only
        // dims while Trim Mode is off.
        RedrawTrimOverlay();
    }

    /// <summary>Starts the always-on timeline waveform a few seconds after a
    /// file begins playing, so decoding the first frames never shares the disk
    /// with ffmpeg. Long files are sampled and drawn as windows complete, which
    /// is what makes a 23 GB film safe to graph while it plays.</summary>
    private async Task LoadWaveformAfterPlaybackAsync(string path, double duration, int version)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5));
        }
        catch
        {
            return;
        }

        if (version != _openVersion ||
            !string.Equals(_currentFile, path, StringComparison.OrdinalIgnoreCase) ||
            duration <= 0.5)
            return;

        await LoadWaveformAsync(path, duration, version);
    }

    /// <summary>Generates the audio waveform once per opened file and keeps the
    /// timeline overlay in sync. The open-version and path checks discard a
    /// pass that finishes after the user has switched to another file.</summary>
    private async Task LoadWaveformAsync(string path, double duration, int version)
    {
        if (duration <= 0.5)
            return;

        var sw = Stopwatch.StartNew();
        try
        {
            // Partial profiles arrive as sampled windows complete, so the bars
            // grow left to right while the pass runs. A feature film is sampled
            // rather than decoded in full (see VideoTrimService.GeneratePeaksAsync),
            // and the first samples land in well under a second.
            var lastRedraw = Stopwatch.StartNew();
            var progress = new Progress<double[]>(partial =>
            {
                // Marshal everything to the UI thread: the pass can be started
                // on a worker thread (Task.Run wrapper), and touching _trimPeaks
                // or the canvas there throws "different thread owns it".
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (version != _openVersion ||
                        !string.Equals(_currentFile, path, StringComparison.OrdinalIgnoreCase))
                        return;
                    _trimPeaks = partial;
                    if (lastRedraw.ElapsedMilliseconds >= 150)
                    {
                        lastRedraw.Restart();
                        RedrawTrimOverlay();
                    }
                });
            });

            var peaks = await WaveformService.GeneratePeaksAsync(path, duration, progress);
            if (version != _openVersion ||
                !string.Equals(_currentFile, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _trimPeaks = peaks;
            var nonZero = 0;
            var peakMax = 0.0;
            foreach (var p in peaks)
            {
                if (p > peakMax) peakMax = p;
                if (p > 0.005) nonZero++;
            }
            AppLog.Write($"waveform: {peaks.Length} buckets in {sw.ElapsedMilliseconds} ms · max={peakMax:0.###} nonzero={nonZero}");
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, RedrawTrimOverlay);
        }
        catch (Exception ex)
        {
            if (version != _openVersion)
                return;

            // ffmpeg's own stderr stays in the log: the toast is a line the
            // user can read, not a pipe dump. A file with no audio never
            // reaches here - that pass returns a silent profile.
            AppLog.Write("waveform failed: " + ex);
            if (_trimMode)
                ShowStatus("The waveform can't be drawn for this file.", isError: true, duration: TimeSpan.FromSeconds(4));
        }
    }

    // The waveform's baseline and bar geometry are kept as two persistent
    // canvas children, rebuilt only when the peaks or the canvas size change.
    // Marking and dragging then only replace the few selection shapes on top,
    // instead of rebuilding two thousand bars on every mouse move.
    private System.Windows.Shapes.Rectangle? _waveBaseline;
    private Image? _waveImage;
    private double[]? _wavePathPeaks;
    private double _wavePathWidth;
    private double _wavePathHeight;
    private byte _waveAlpha;

    /// <summary>Draws the always-on waveform, the trim selection and the two
    /// draggable borders. Cheap enough to call on every drag move: the bars are
    /// one frozen geometry, not two thousand shapes, and the geometry is reused
    /// until the peaks or the canvas size actually change.</summary>
    private void RedrawTrimOverlay()
    {
        // The caret hides as soon as Trim Mode holds a mark, and comes back when
        // the marks are cleared. Every mark change runs through here.
        UpdatePlayhead();

        var width = TrimWaveformCanvas.ActualWidth;
        var height = TrimWaveformCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        var mid = height * 0.5;
        var peaks = _trimPeaks;
        // Brightness is baked into the bars' brush: an Image below full opacity
        // is composited into a layer whose bounding rectangle showed as a faint
        // box across the strip, so a state change rebuilds the bitmap instead.
        var waveAlpha = (byte)(_trimMode ? 230 : 102);

        var rebuild = _waveBaseline is null ||
                      _wavePathWidth != width ||
                      _wavePathHeight != height ||
                      _waveAlpha != waveAlpha ||
                      !ReferenceEquals(_wavePathPeaks, peaks);

        if (rebuild)
        {
            TrimWaveformCanvas.Children.Clear();
            _waveBaseline = null;
            _waveImage = null;
            _wavePathPeaks = peaks;
            _wavePathWidth = width;
            _wavePathHeight = height;
            _waveAlpha = waveAlpha;

            // A baseline keeps the timeline readable through silence, and gives
            // a no-audio file something to show instead of an empty strip. A
            // Rectangle is used rather than a horizontal Line: a zero-height
            // Line collapses to nothing in a Canvas at some DPI settings.
            var baseline = new System.Windows.Shapes.Rectangle
            {
                Width = width,
                Height = 1,
                Fill = new SolidColorBrush(WaveColour(_trimMode ? (byte)110 : (byte)60)),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(baseline, 0);
            Canvas.SetTop(baseline, Math.Max(0, mid - 0.5));
            TrimWaveformCanvas.Children.Add(baseline);
            _waveBaseline = baseline;

            if (peaks is not null && peaks.Length > 0)
            {
                _waveImage = BuildWaveImage(peaks, width, height, waveAlpha);
                if (_waveImage is not null)
                    TrimWaveformCanvas.Children.Add(_waveImage);
            }
        }
        else
        {
            // Drop only the selection shapes drawn by the previous call; the
            // baseline and the waveform bitmap stay exactly where they are.
            var keep = _waveImage is null ? 1 : 2;
            while (TrimWaveformCanvas.Children.Count > keep)
                TrimWaveformCanvas.Children.RemoveAt(TrimWaveformCanvas.Children.Count - 1);
        }


        if (_trimMode && _trimIn is double inPoint && _trimOut is double outPoint)
        {
            // Same mapping as the playhead under the thumb, or the selection
            // looks a few seconds away from the frame being previewed.
            var inX = WaveXFor(inPoint);
            var outX = WaveXFor(outPoint);
            var selection = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(2, outX - inX),
                Height = height,
                // Accent2, not the waveform's AccentBrush: the marked zone and its
                // handles have to read as a different thing from the waveform bars.
                Fill = new SolidColorBrush(TrimMarkColour(70)),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(selection, inX);
            Canvas.SetTop(selection, 0);
            TrimWaveformCanvas.Children.Add(selection);
            TrimWaveformCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = inX, Y1 = 0, X2 = inX, Y2 = height,
                Stroke = new SolidColorBrush(TrimMarkColour(255)),
                IsHitTestVisible = false,
            });
            TrimWaveformCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = outX, Y1 = 0, X2 = outX, Y2 = height,
                Stroke = new SolidColorBrush(TrimMarkColour(255)),
                IsHitTestVisible = false,
            });
        }

        UpdateTrimHandlePlacement();
    }

    /// <summary>The waveform bars are the theme's accent at the alpha the strip
    /// needs, so the timeline is not the one place a violet survives a theme.</summary>
    private static Color WaveColour(byte alpha)
    {
        var accent = ThemeService.Color("accent");
        return Color.FromArgb(alpha, accent.R, accent.G, accent.B);
    }

    /// <summary>The marked zone and its two handles are gold - the second colour,
    /// not the waveform's accent - so the selection reads as another thing.</summary>
    private static Color TrimMarkColour(byte alpha)
    {
        var gold = ThemeService.Color("gold");
        return Color.FromArgb(alpha, gold.R, gold.G, gold.B);
    }

    // A thumbnail cannot be measured before it is created.
    private const double TrimZoomThumbWidth = 360.0;
    private const double TrimZoomThumbHeight = 72.0;

    /// <summary>Shows the magnified readout for the border being dragged: a
    /// window of clamp(duration/4, 2, 12) seconds centred on that mark, drawn
    /// into a thumbnail above the timeline. The bar keeps its whole-film scale,
    /// so the border stays under the pointer while the thumbnail gives the
    /// fraction-of-a-second detail the bar cannot.</summary>
    private void ShowTrimZoom(double markSeconds)
    {
        if (_duration <= 0)
            return;

        var span = Math.Min(_duration, Math.Clamp(_duration / 4.0, 2.0, TrimZoomMaxSeconds));
        if (span <= 0.1)
            return;

        var start = Math.Clamp(markSeconds - span / 2.0, 0, Math.Max(0, _duration - span));
        if (Math.Abs(start - _zoomViewStart) > 0.0001 || Math.Abs(span - _zoomViewSpan) > 0.0001)
        {
            _zoomViewStart = start;
            _zoomViewSpan = span;
            RequestZoomPeaks();
        }

        _zoomMark = markSeconds;
        RedrawTrimZoom();
        PlaceTrimZoomPopup();
        if (!TrimZoomPopup.IsOpen)
            TrimZoomPopup.IsOpen = true;
    }

    private void EndTrimZoom()
    {
        ClearWaveZoom();
    }

    /// <summary>Drops the magnified readout, its popup and everything fetched for
    /// it; the next drag decodes its own window.</summary>
    private void ClearWaveZoom()
    {
        try { _zoomCts?.Cancel(); } catch { /* best effort */ }
        _zoomCts?.Dispose();
        _zoomCts = null;
        _zoomKey = string.Empty;
        _zoomPeaks = null;
        _zoomViewStart = 0;
        _zoomViewSpan = 0;
        _zoomMark = 0;
        _zoomRequestedAt = long.MinValue / 2;
        if (TrimZoomPopup is { IsOpen: true })
            TrimZoomPopup.IsOpen = false;
    }

    /// <summary>Draws the magnified window into the thumbnail: its detailed bars,
    /// a line on the mark being dragged, and the window's two ends.</summary>
    private void RedrawTrimZoom()
    {
        if (TrimZoomCanvas is null || _zoomViewSpan <= 0.0)
            return;

        var width = TrimZoomThumbWidth;
        var height = TrimZoomThumbHeight;
        TrimZoomCanvas.Children.Clear();

        var mid = height * 0.5;
        var baseline = new System.Windows.Shapes.Rectangle
        {
            Width = width,
            Height = 1,
            Fill = new SolidColorBrush(WaveColour(110)),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(baseline, 0);
        Canvas.SetTop(baseline, mid - 0.5);
        TrimZoomCanvas.Children.Add(baseline);

        // The bars are drawn in the window they were decoded for, so the picture
        // slides smoothly while the next, re-centred window is being decoded
        // instead of vanishing between requests.
        if (_zoomPeaks is { Length: > 0 } peaks && _zoomPeaksSpan > 0.0)
        {
            var left = (_zoomPeaksStart - _zoomViewStart) / _zoomViewSpan * width;
            var drawWidth = _zoomPeaksSpan / _zoomViewSpan * width;
            if (drawWidth > 1 && left < width && left + drawWidth > 0)
            {
                var image = BuildWaveImage(peaks, drawWidth, height, 255);
                if (image is not null)
                {
                    Canvas.SetLeft(image, left);
                    Canvas.SetTop(image, 0);
                    TrimZoomCanvas.Children.Add(image);
                }
            }
        }

        var markX = Math.Clamp((_zoomMark - _zoomViewStart) / _zoomViewSpan * width, 0, width);
        var line = new System.Windows.Shapes.Line
        {
            X1 = markX,
            Y1 = 0,
            X2 = markX,
            Y2 = height,
            Stroke = new SolidColorBrush(TrimMarkColour(255)),
            StrokeThickness = 2,
            IsHitTestVisible = false,
        };
        TrimZoomCanvas.Children.Add(line);

        TrimZoomLeftText.Text = FormatTime(_zoomViewStart);
        TrimZoomRightText.Text = FormatTime(_zoomViewStart + _zoomViewSpan);
        TrimZoomMarkText.Text = (_dragTrimHandle == 1 ? "IN " : "OUT ") + FormatPrecise(_zoomMark);
    }

    /// <summary>Keeps the thumbnail over the dragged border without covering the
    /// timeline it belongs to.</summary>
    private void PlaceTrimZoomPopup()
    {
        TrimZoomBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = TrimZoomBorder.DesiredSize.Width;
        var height = TrimZoomBorder.DesiredSize.Height;
        var max = Math.Max(0, TrimWaveformCanvas.ActualWidth - width);
        TrimZoomPopup.HorizontalOffset = Math.Clamp(TimelineXFor(_zoomMark) - width / 2.0, 0, max);
        TrimZoomPopup.VerticalOffset = -(height + 10);
    }

    /// <summary>Asks for the detailed profile of the current zoom window. A drag
    /// fires a mouse move per pixel, so requests are throttled and deduplicated
    /// by window; the previous request is cancelled as soon as a new window is
    /// worth decoding.</summary>
    private void RequestZoomPeaks()
    {
        if (_zoomViewSpan <= 0.0 || _currentFile is not { } path)
            return;

        var key = FormattableString.Invariant($"{_zoomViewStart:0.###}|{_zoomViewSpan:0.###}");
        if (key == _zoomKey)
            return;

        var now = _zoomClock.ElapsedMilliseconds;
        if (now - _zoomRequestedAt < 180)
            return;

        _zoomKey = key;
        _zoomRequestedAt = now;

        try { _zoomCts?.Cancel(); } catch { /* best effort */ }
        _zoomCts?.Dispose();
        var cts = new CancellationTokenSource();
        _zoomCts = cts;

        _ = LoadZoomPeaksAsync(path, _zoomViewStart, _zoomViewSpan, _openVersion, cts);
    }

    private async Task LoadZoomPeaksAsync(
        string path, double start, double span, int version, CancellationTokenSource cts)
    {
        try
        {
            var peaks = await WaveformService.GenerateRangePeaksAsync(
                path, start, span, VideoTrimService.WaveformBucketCount, cts.Token);
            if (cts.IsCancellationRequested || version != _openVersion ||
                !string.Equals(_currentFile, path, StringComparison.OrdinalIgnoreCase))
                return;

            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (cts.IsCancellationRequested || version != _openVersion)
                    return;
                if (Math.Abs(start - _zoomViewStart) > 0.001 || Math.Abs(span - _zoomViewSpan) > 0.001)
                    return;
                _zoomPeaks = peaks;
                _zoomPeaksStart = start;
                _zoomPeaksSpan = span;
                RedrawTrimZoom();
            });
        }
        catch (OperationCanceledException)
        {
            // The view moved on before this window finished decoding.
        }
        catch (Exception ex)
        {
            AppLog.Write("waveform zoom failed: " + ex.Message);
        }
    }

    /// <summary>Rasterizes every bar once into a frozen bitmap and shows it as a
    /// single image. The same bars as live geometry made every repaint of the
    /// window roughly four times slower (80 fps down to 21 fps measured), which
    /// is what made the whole UI crawl once the graph appeared; one textured
    /// quad costs the same as an empty panel.</summary>
    private Image? BuildWaveImage(double[] peaks, double width, double height, byte alpha)
    {
        // Rasterize at device resolution and stretch to the canvas size, so the
        // bars stay crisp on scaled displays instead of being resampled.
        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelWidth = Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX));
        var pixelHeight = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY));
        if (pixelWidth < 2 || pixelHeight < 2)
            return null;

        var slot = pixelWidth / (double)peaks.Length;
        var barWidth = Math.Max(1.0, slot * 0.6);
        var mid = pixelHeight * 0.5;
        var brush = new SolidColorBrush(WaveColour(alpha));
        brush.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            for (var i = 0; i < peaks.Length; i++)
            {
                if (peaks[i] <= 0.005)
                    continue;
                var barHeight = Math.Max(2.0, peaks[i] * (pixelHeight * 0.8));
                var x = i * slot + (slot - barWidth) / 2;
                dc.DrawRectangle(brush, null, new Rect(x, mid - barHeight / 2, barWidth, barHeight));
            }
        }

        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        return new Image
        {
            Source = bitmap,
            Width = width,
            Height = height,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
        };
    }

    private void TrimWaveformCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawTrimOverlay();

    /// <summary>Positions the two border handles and hides the ones that have no
    /// mark yet. The handles are persistent elements so mouse capture survives
    /// a redraw during a drag.</summary>
    private void UpdateTrimHandlePlacement()
    {
        var width = TrimWaveformCanvas.ActualWidth;
        var height = TrimWaveformCanvas.ActualHeight;
        var show = _trimMode && width > 0.5 && height > 0.5;

        UpdateHandle(TrimInHandle, _trimIn, show, width, height);
        UpdateHandle(TrimOutHandle, _trimOut, show, width, height);
        // The chip rides on its mark: a drag, a nudge or a resize re-places it.
        if (_trimJumpMark != 0 && TrimJumpPopup.IsOpen)
            PlaceTrimJumpPopup();
    }

    /// <summary>How far the chip floats above the timeline strip, so it reads as
    /// a label on the mark rather than a piece of the bar.</summary>
    private const double TrimJumpChipLift = 9.0;

    /// <summary>How long a chip lingers once the pointer has left the mark and
    /// the chip, so it can still be reached and pressed.</summary>
    private static readonly TimeSpan TrimJumpChipGrace = TimeSpan.FromMilliseconds(900);

    /// <summary>Which mark the chip belongs to: 0 none, 1 the clip start, 2 the
    /// clip end. The chip is one popup because only one can be up at a time.</summary>
    private int _trimJumpMark;

    private DispatcherTimer? _trimJumpHideTimer;

    /// <summary>Bumped whenever the chip is shown again, so a fade that was
    /// already running cannot close the chip the pointer has just brought back.</summary>
    private int _trimJumpFadeToken;

    /// <summary>Hovering a mark floats its chip above that mark. The popup is a
    /// window of its own because the strip is a few pixels tall and WPF cannot
    /// draw over the video's child window.</summary>
    private void TrimHandle_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_trimMode || _dragTrimHandle != 0)
            return;

        ShowTrimJumpChip(ReferenceEquals(sender, TrimOutHandle) ? 2 : 1);
    }

    private void TrimHandle_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_dragTrimHandle != 0)
            return;

        HideTrimJumpChipSoon();
    }

    private void TrimJumpButton_MouseEnter(object sender, MouseEventArgs e) => _trimJumpHideTimer?.Stop();

    private void TrimJumpButton_MouseLeave(object sender, MouseEventArgs e) => HideTrimJumpChipSoon();

    private void ShowTrimJumpChip(int mark)
    {
        if (!_trimMode)
            return;

        if ((mark == 2 ? _trimOut : _trimIn) is not double)
            return;

        // The frame badge and the chip want the same patch of picture above the
        // bar; the chip is the one the pointer asked for, so the badge goes.
        HideTimelineHover();
        _trimJumpHideTimer?.Stop();
        _trimJumpFadeToken++;
        _trimJumpMark = mark;
        TrimStartJumpButton.Visibility = mark == 1 ? Visibility.Visible : Visibility.Collapsed;
        TrimEndJumpButton.Visibility = mark == 2 ? Visibility.Visible : Visibility.Collapsed;
        PlaceTrimJumpPopup();
        // A chip that was fading out comes back at full strength, from wherever
        // its fade had reached.
        TrimJumpPanel.BeginAnimation(UIElement.OpacityProperty, null);
        TrimJumpPanel.Opacity = 1;
        if (!TrimJumpPopup.IsOpen)
        {
            TrimJumpPopup.IsOpen = true;
            AppLog.Write($"trim: jump chip over {(mark == 1 ? "start" : "end")}");
        }
    }

    /// <summary>Puts the chip directly above the mark it belongs to, centred on
    /// it and clamped inside the bar's own width at either extreme.</summary>
    private void PlaceTrimJumpPopup()
    {
        if (_trimJumpMark == 0 || !_trimMode)
            return;

        if ((_trimJumpMark == 2 ? _trimOut : _trimIn) is not double mark)
            return;

        TrimJumpPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = TrimJumpPanel.DesiredSize.Width;
        var height = TrimJumpPanel.DesiredSize.Height;
        // TimelineMarkX is the handle's left edge; the mark itself is the middle
        // of that 12 px border, so the chip is centred on the mark, not on the
        // handle's box.
        var markCentre = TimelineMarkX(mark) + 6.0;
        var max = Math.Max(0, TrimWaveformCanvas.ActualWidth - width);
        TrimJumpPopup.HorizontalOffset = Math.Clamp(markCentre - width / 2.0, 0, max);
        TrimJumpPopup.VerticalOffset = -(height + TrimJumpChipLift);
    }

    /// <summary>
    /// The chip outlives the pointer's departure by a grace period: it floats a
    /// little away from the mark and the pointer has to travel to it, and a chip
    /// that vanished on the way could never be pressed. While the pointer is on
    /// the chip the timer is stopped, so the 900 ms only starts once both are
    /// left behind.
    /// </summary>
    private void HideTrimJumpChipSoon()
    {
        if (_trimJumpMark == 0)
            return;

        if (_trimJumpHideTimer is null)
        {
            _trimJumpHideTimer = new DispatcherTimer { Interval = TrimJumpChipGrace };
            _trimJumpHideTimer.Tick += (_, _) =>
            {
                _trimJumpHideTimer!.Stop();
                FadeOutTrimJumpChip();
            };
        }

        _trimJumpHideTimer.Stop();
        _trimJumpHideTimer.Start();
    }

    private void FadeOutTrimJumpChip()
    {
        if (!TrimJumpPopup.IsOpen || _trimJumpMark == 0)
        {
            ResetTrimJumpChip();
            return;
        }

        // The pointer being on the chip is the authority, not the enter/leave
        // pair: a popup is its own window and its leave can arrive late or not
        // at all, and a chip that disappeared under a resting pointer could
        // never be pressed.
        if (TrimJumpPanel.IsMouseOver)
        {
            TrimJumpPanel.BeginAnimation(UIElement.OpacityProperty, null);
            TrimJumpPanel.Opacity = 1;
            // Ask again rather than trust a leave that may never come: a chip
            // left up over an empty bar would sit on the picture for good.
            HideTrimJumpChipSoon();
            return;
        }

        var token = ++_trimJumpFadeToken;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (token != _trimJumpFadeToken)
                return;
            TrimJumpPopup.IsOpen = false;
            ResetTrimJumpChip();
            AppLog.Write("trim: jump chip hidden");
        };
        TrimJumpPanel.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Drops the chip at once - the pointer is needed for something
    /// else (a drag, leaving Trim Mode), so no grace and no fade.</summary>
    private void HideTrimJumpChip()
    {
        _trimJumpHideTimer?.Stop();
        _trimJumpHideTimer = null;
        if (TrimJumpPopup.IsOpen)
            TrimJumpPopup.IsOpen = false;
        ResetTrimJumpChip();
    }

    private void ResetTrimJumpChip()
    {
        _trimJumpMark = 0;
        TrimJumpPanel.BeginAnimation(UIElement.OpacityProperty, null);
        TrimJumpPanel.Opacity = 1;
        TrimStartJumpButton.Visibility = Visibility.Collapsed;
        TrimEndJumpButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateHandle(Border handle, double? mark, bool show, double width, double height)
    {
        if (!show || mark is not double value)
        {
            handle.Visibility = Visibility.Collapsed;
            return;
        }

        handle.Height = height;
        handle.Visibility = Visibility.Visible;
        Canvas.SetTop(handle, 0);
        Canvas.SetLeft(handle, TimelineMarkX(value));
    }

    private bool IsTrimHandleSource(object? source)
    {
        if (!_trimMode || source is not DependencyObject hit)
            return false;
        return (TrimInHandle.Visibility == Visibility.Visible && IsWithin(hit, TrimInHandle)) ||
               (TrimOutHandle.Visibility == Visibility.Visible && IsWithin(hit, TrimOutHandle));
    }

    private void TrimHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_trimMode)
            return;

        // The handle takes mouse capture, so the timeline stops sending move
        // events; leaving the readout up would freeze it over the video.
        HideTimelineHover();
        // A chip under the pointer would take the drag's own mouse events.
        HideTrimJumpChip();
        _dragTrimHandle = ReferenceEquals(sender, TrimInHandle) ? 1 : 2;
        _trimDragLastSeek = -1;
        ShowTrimZoom((_dragTrimHandle == 1 ? _trimIn : _trimOut) ?? 0.0);
        if (sender is UIElement element)
            element.CaptureMouse();
        e.Handled = true;
    }

    private void TrimHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTrimHandle == 0)
            return;

        DragTrimHandleTo(e.GetPosition(TrimWaveformCanvas).X, commit: false);
        e.Handled = true;
    }

    private void TrimHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragTrimHandle == 0)
            return;

        DragTrimHandleTo(e.GetPosition(TrimWaveformCanvas).X, commit: true);
        EndTrimZoom();
        _trimDragLastSeek = -1;
        if (sender is UIElement element && element.IsMouseCaptured)
            element.ReleaseMouseCapture();
        _dragTrimHandle = 0;
        // The chip was put away for the drag; a mark still under the pointer
        // gets it back, now over the mark's new position.
        if (sender is Border handle && handle.IsMouseOver)
            ShowTrimJumpChip(ReferenceEquals(handle, TrimOutHandle) ? 2 : 1);
        e.Handled = true;
    }

    private void TrimHandle_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Capture can be lost to another window or a system action; end the
        // drag where the mark currently is instead of leaving it latched.
        _dragTrimHandle = 0;
        _trimDragLastSeek = -1;
        EndTrimZoom();
    }

    /// <summary>Moves the border being dragged, keeping at least one frame
    /// between the marks. A release previews the frame under the new mark so
    /// the user can see what the clip will start or end on.</summary>
    private void DragTrimHandleTo(double x, bool commit)
    {
        var width = TrimWaveformCanvas.ActualWidth;
        if (width <= 0.5 || _duration <= 0)
            return;

        var value = WaveValueAt(x);
        var frame = _trimFrameSeconds > 0 ? _trimFrameSeconds : (1.0 / 24.0);

        if (_dragTrimHandle == 1)
        {
            var upper = _trimOut is double outPoint
                ? Math.Max(0, outPoint - frame)
                : _duration;
            _trimIn = Math.Clamp(value, 0, upper);
        }
        else if (_dragTrimHandle == 2)
        {
            var lower = _trimIn is double inPoint
                ? Math.Min(_duration, inPoint + frame)
                : 0;
            _trimOut = Math.Clamp(value, lower, _duration);
            _trimOutReached = false;
        }

        var shown = _dragTrimHandle == 1 ? _trimIn : _trimOut;
        if (shown is double mark)
            ShowTrimZoom(mark);

        RedrawTrimOverlay();
        if (_trimIn is double newIn && _trimOut is double newOut)
            _trimExportDialog?.UpdateMarks(newIn, newOut);

        // The marker is the position: moving it moves playback, so seek while
        // the drag is held rather than only committing on release.
        var target = _dragTrimHandle == 1 ? _trimIn : _trimOut;
        if (target is double seekTo && Math.Abs(seekTo - _trimDragLastSeek) > 0.0001)
        {
            _trimDragLastSeek = seekTo;
            SeekSlider.Value = seekTo;
            CurrentTimeText.Text = FormatTime(seekTo);
            _ = SeekAsync(seekTo);
        }

        if (!commit)
            return;

        if (target is double seekToFinal)
        {
            SeekSlider.Value = seekToFinal;
            CurrentTimeText.Text = FormatTime(seekToFinal);
            _ = SeekAsync(seekToFinal);
        }
    }

    private void TimelineBar_MouseMove(object sender, MouseEventArgs e)
    {
        // A scrub holds the bar: the pill follows the pointer and the badge is
        // not wanted over it.
        if (_playheadDragging && _playheadDragAbsolute)
        {
            PreviewTimelineDrag(e.GetPosition(SeekSlider).X);
            return;
        }

        if (_duration <= 0.05 || !SeekSlider.IsEnabled)
        {
            HideTimelineHover();
            return;
        }

        // A mark owns the pointer - and so does a chip that is still up over
        // one: the badge and the chip would occupy the same patch of picture
        // above the bar, and the chip is the one being aimed at.
        if (_trimJumpMark != 0 || IsTrimHandleSource(e.OriginalSource))
        {
            HideTimelineHover();
            return;
        }

        var x = e.GetPosition(SeekSlider).X;
        if (x < 0 || x > SeekSlider.ActualWidth)
        {
            HideTimelineHover();
            return;
        }

        var hoverTime = TimelineValueAt(x);
        var text = FormatHoverTime(hoverTime);
        var chapter = ChapterTitleAt(hoverTime);
        if (chapter.Length > 0)
            text += " · " + chapter;
        if (!string.Equals(TimelineHoverText.Text, text, StringComparison.Ordinal))
            TimelineHoverText.Text = text;

        // The frame under the pointer, decoded once per second and cached; a
        // failure leaves the badge as the plain readout it was before.
        _ = UpdateHoverThumbnailAsync(hoverTime);

        // Follow the pointer. A MousePoint popup is anchored once, when it
        // opens, and never tracks afterwards, which is why the badge used to
        // stay behind while the readout kept updating. Positioning it relative
        // to the slider on each move makes the offsets the pointer's own
        // coordinates, so the badge is under the cursor at every mouse event.
        TimelineHoverBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = TimelineHoverBorder.DesiredSize.Width;
        var height = TimelineHoverBorder.DesiredSize.Height;
        var max = Math.Max(0, SeekSlider.ActualWidth - width);
        TimelineHoverPopup.HorizontalOffset = Math.Clamp(x - width / 2.0, 0, max);
        TimelineHoverPopup.VerticalOffset = -(height + 6);
        if (!TimelineHoverPopup.IsOpen)
            TimelineHoverPopup.IsOpen = true;
    }

    private void TimelineBar_MouseLeave(object sender, MouseEventArgs e) => HideTimelineHover();

    private void HideTimelineHover()
    {
        if (TimelineHoverPopup.IsOpen)
            TimelineHoverPopup.IsOpen = false;
        _hoverThumbWanted = -1;

        if (_hoverThumbDecodes == 0)
            return;

        AppLog.Write($"hover thumbs: {_hoverThumbDecodes} decode(s) in {_hoverThumbTotalMs:0} ms" +
                     $" (worst {_hoverThumbWorstMs:0} ms) · {(uint)_hoverThumbs.Count} cached");
        _hoverThumbDecodes = 0;
        _hoverThumbTotalMs = 0;
        _hoverThumbWorstMs = 0;
    }

    /// <summary>Compact readout for the hover badge, e.g. `1:37` rather than
    /// the padded clock used by the transport labels.</summary>
    private static string FormatHoverTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }

    /// <summary>A time with tenths of a second, for the magnified trim readout:
    /// a frame-level cut cannot be read off a whole-second clock.</summary>
    private static string FormatPrecise(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var span = TimeSpan.FromSeconds(seconds);
        var tenths = span.Milliseconds / 100;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}.{tenths}"
            : $"{span.Minutes}:{span.Seconds:00}.{tenths}";
    }

    private void HandleTrimNudge(bool backward)
    {
        if (!_trimMode || _trimIn is not double inPoint || _trimOut is not double outPoint)
            return;

        var frame = _trimFrameSeconds > 0 ? _trimFrameSeconds : (1.0 / 24.0);
        if (backward)
        {
            // In moves one frame earlier, but never past the start or past
            // the Out.
            _trimIn = Math.Clamp(inPoint - frame, 0.0, Math.Max(0.0, outPoint - frame));
        }
        else
        {
            // Out moves one frame later, but never before the In or past the
            // end of the file.
            var max = _duration > 0 ? _duration : double.MaxValue;
            _trimOut = Math.Clamp(outPoint + frame, inPoint + frame, max);
            _trimOutReached = false;
        }

        RedrawTrimOverlay();
        _trimExportDialog?.UpdateMarks(_trimIn.Value, _trimOut.Value);
    }

    /// <summary>One frame per arrow press in Trim Mode. Aiming at exactly ±1
    /// frame is ambiguous: an exact seek to the current frame's own timestamp can
    /// resolve back onto the frame already shown. Aiming 2% of a frame past the
    /// neighbouring frame's edge crosses the boundary in the intended direction
    /// and no further, at any frame rate.</summary>
    private async Task SeekTrimFrameAsync(bool backward)
    {
        if (!_trimMode || !_mpvReady || _currentFile is null)
            return;

        var frame = _trimFrameSeconds > 0 ? _trimFrameSeconds : (1.0 / 24.0);
        var current = await GetDoubleSafeAsync("time-pos") ?? _lastTimePos;
        var target = backward ? current - frame * 1.02 : current + frame * 1.02;
        target = _duration > 0.05
            ? ClampToTrimRange(Math.Clamp(target, 0, _duration))
            : ClampToTrimRange(Math.Max(0, target));

        // The bar and clock move before the seek lands, exactly as a dragged
        // trim border does, so a held arrow reads as steady stepping.
        SeekSlider.Value = target;
        CurrentTimeText.Text = FormatTime(target);
        await SeekAsync(target);
    }

    private void OpenTrimExportDialog()
    {
        if (_currentFile is null || !ExportAllowed())
            return;

        // A dialog from an earlier end-mark may still be open; refresh its
        // range instead of stacking a second one.
        if (_trimExportDialog is { } existing)
        {
            existing.UpdateMarks(_trimIn ?? 0.0, _trimOut ?? 0.0);
            existing.Activate();
            return;
        }

        // The same rule the mode itself asks: a mark needs a duration to sit in.
        if (_duration <= 0.05)
        {
            ShowStatus("This source has no duration, so there is no clip to export.", isError: true);
            return;
        }

        var suggested = SuggestTrimOutput(_currentFile);
        var dialog = new ExportTrimDialog(
            _currentFile, _trimIn ?? 0.0, _trimOut ?? 0.0, _media?.Width ?? 0, _media?.Height ?? 0,
            _media?.Codec ?? "h264", suggested, this, _settings.ExportCodec);
        _trimExportDialog = dialog;
        // The dialog stays open (non-modal) so the handles can still be nudged
        // with `,` / `.` while it is on screen.
        dialog.NudgeRequested += b => HandleTrimNudge(b);
        dialog.ExportRequested += TrimExportRequested;
        dialog.OpenFolderRequested += TrimExportFolderRequested;
        dialog.CancelRequested += (_, _) => _trimExportCts?.Cancel();
        // Closing the export window ends Trim Mode, and a running export is
        // cancelled first, so the clip is not left encoding in the background
        // after its dialog is gone. CancelTrimMode() nulls the field before it
        // closes the dialog, which is what stops this handler recursing.
        dialog.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_trimExportDialog, dialog))
                return;
            _trimExportDialog = null;
            try { _trimExportCts?.Cancel(); } catch { /* best effort */ }
            _trimExportCts = null;
            CancelTrimMode();
        };
        dialog.Show();
    }

    /// <summary>
    /// Where a clip should be written. A file's clip lands beside it - not in the
    /// player's working directory, which a bare file name would otherwise use.
    ///
    /// A network source has no folder of its own, so its clip lands in Videos
    /// (Videos is missing on some accounts; the profile folder then) under a name
    /// taken from the address: the last path segment, or the host when the URL
    /// ends in a slash, with anything that is not a letter, digit, dash or
    /// underscore dropped. Running Path.Combine over a URL instead produced
    /// `https:/host/dir/name_clip.m3u8` - a relative path, so ffmpeg wrote the
    /// clip into the install folder, and named after a manifest (2026-11-30).
    /// </summary>
    private static string SuggestTrimOutput(string source)
    {
        if (!MediaFormats.IsNetworkUrl(source))
        {
            return Path.Combine(
                Path.GetDirectoryName(source) ?? string.Empty,
                Path.GetFileNameWithoutExtension(source) + "_clip" + Path.GetExtension(source));
        }

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var folder = !string.IsNullOrEmpty(videos) && Directory.Exists(videos)
            ? videos
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var extension = ExportFormats.Extension(ExportFormats.DefaultForSource(source));
        return Path.Combine(folder, StreamNaming.FileStem(source) + "_clip" + extension);
    }

    private async void TrimExportRequested(object? sender, EventArgs e)
    {
        var dlg = sender as ExportTrimDialog ?? _trimExportDialog;
        if (dlg is null || _currentFile is null)
            return;

        // Let the dialog paint its busy state before any real work starts: the
        // first export also probes the hardware encoders, which takes a moment.
        await Task.Yield();

        // Remember the codec for the next export. Sizes come from the media
        // probe so the target width can be derived from the source aspect
        // ratio (the GPU scalers want explicit dimensions).
        if (!dlg.AudioOnly && !dlg.IsGif && _settings.ExportCodec != dlg.Codec)
        {
            _settings.ExportCodec = dlg.Codec;
            try
            {
                _settingsService.Save(_settings);
            }
            catch
            {
                // Settings are best-effort.
            }
        }

        // Single owner of the export: the dialog collects the settings, this
        // runs ffmpeg and drives the dialog's progress bar.
        _trimExportCts?.Dispose();
        _trimExportCts = new CancellationTokenSource();
        var ct = _trimExportCts.Token;
        var progress = new Progress<double>(p =>
        {
            dlg.UpdateProgress(p, false);
            dlg.SetStatus($"Exporting… {p:P0}");
        });
        try
        {
            string message;
            if (dlg.AudioOnly)
            {
                await VideoTrimService.ExportAudioAsync(
                    _currentFile,
                    dlg.Start,
                    dlg.End,
                    dlg.OutputPathText.Text,
                    progress,
                    ct);
                message = "Exported " + Path.GetFileName(dlg.OutputPathText.Text);
            }
            else if (dlg.IsGif)
            {
                // A GIF is not an encoded video: its own exporter writes the
                // palette, drops the audio and keeps the file inside the 10 MB
                // share limit, reporting what it settled on.
                var gif = await VideoTrimService.ExportGifAsync(
                    _currentFile,
                    dlg.Start,
                    dlg.End,
                    dlg.OutputPathText.Text,
                    dlg.SelectedGifWidth ?? ExportFormats.DefaultGifWidth,
                    progress,
                    ct);
                message = $"Exported {Path.GetFileName(dlg.OutputPathText.Text)} - " +
                          $"{gif.Width}x{gif.Height}, {gif.Fps:0.#} fps, " +
                          $"{gif.Bytes / 1_000_000.0:0.00} MB (under 10 MB)";
            }
            else
            {
                await VideoTrimService.ExportAsync(
                    _currentFile,
                    _media?.Codec ?? "h264",
                    _media?.Width ?? 0,
                    _media?.Height ?? 0,
                    dlg.Start,
                    dlg.End,
                    dlg.OutputPathText.Text,
                    dlg.SelectedScaleWidth,
                    dlg.Codec,
                    dlg.FrameAccurate,
                    _hdrContent,
                    dlg.Acceleration,
                    progress,
                    ct);
                message = "Exported " + Path.GetFileName(dlg.OutputPathText.Text);
            }
            dlg.FinishExport(message);
            ShowStatus($"Clip exported: {dlg.OutputPathText.Text}", duration: TimeSpan.FromSeconds(6));
        }
        catch (OperationCanceledException)
        {
            dlg.FailExport("Export cancelled.");
            ShowStatus("Export cancelled.", duration: TimeSpan.FromSeconds(4));
        }
        catch (Exception ex)
        {
            dlg.FailExport("Export failed: " + ex.Message);
            ShowStatus("Export failed: " + ex.Message, isError: true, duration: TimeSpan.FromSeconds(8));
        }
        finally
        {
            dlg.IsBusy = false;
            _trimExportCts = null;
        }
    }

    private void TrimExportFolderRequested(object? sender, EventArgs e)
    {
        // The dialog has already opened the folder; just acknowledge it.
        ShowStatus("Folder with the exported clip opened.");
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var trace = _userSeeking ? Stopwatch.StartNew() : null;
        UpdatePlayhead();
        if (_updatingSeekSlider)
            return;

        if (_userSeeking)
        {
            CurrentTimeText.Text = FormatTime(SeekSlider.Value);

            // The readout is a TextBlock: every step re-shapes glyphs and
            // re-measures the bar around them, which is the one part of a drag
            // that is not free (2026-11-27).
            _seekTrace.Step(trace?.Elapsed.TotalMilliseconds ?? 0);
        }
    }

    /// <summary>Trim Mode limits seeking to the marked range. Marker dragging
    /// uses the raw timeline mapping, so a handle can still be moved outward;
    /// every playback seek goes through this clamp.</summary>
    private double ClampToTrimRange(double seconds)
    {
        if (!_trimMode || _trimIn is not double start)
            return seconds;

        var end = _trimOut ?? _duration;
        if (end <= start)
            return start;

        return Math.Clamp(seconds, start, end);
    }

    private async Task SeekAsync(double position)
    {
        if (!_mpvReady || _currentFile is null)
            return;

        if (_duration > 0.05)
            position = Math.Clamp(position, 0, _duration);
        position = ClampToTrimRange(position);
        if (_trimMode && _trimOut is double end && position < end - 0.001)
            _trimOutReached = false;

        // A seek rebuilds the filter chain and can take a moment at 4K. Audio
        // seeks instantly, so letting it run during the rebuild is what leaves
        // the sound seconds ahead of the picture after jumping to a scene. Hold
        // playback across the seek in the generating modes so both start from
        // the same frame.
        var generating = _plan is { Mode: not FrameGenerationMode.Off };
        var resumeAfterSeek = PlaybackResume.HoldAcrossSeek(generating, _isPaused);
        if (resumeAfterSeek)
        {
            try
            {
                await _mpv.SetPropertyAsync("pause", true);
            }
            catch
            {
                resumeAfterSeek = false;
            }
        }

        try
        {
            await _mpv.CommandAsync("seek", position, "absolute+exact");
            AppLog.Write($"seek -> {position:0.###}s");

            // Any standing delay was measured at the previous position and no
            // longer describes this one.
            if (generating)
            {
                _appliedAudioDelay = 0;
                try
                {
                    await _mpv.SetPropertyAsync("audio-delay", AudioDelaySeconds);
                }
                catch
                {
                    // Optional: the property is reset with every mpv start too.
                }
            }

            if (resumeAfterSeek)
            {
                // Resume once mpv has finished the exact seek and the
                // regenerated chain has had a moment to produce its first
                // frames. The old fixed 500 ms guess was short at 4K, and
                // resuming early lets the audio run on while the picture is
                // still starting up, which is heard as sound ahead of the
                // mouths.
                var started = DateTime.UtcNow;
                var deadline = started.AddSeconds(3);
                // 20 ms polls instead of 60: the loop exits as soon as mpv says
                // the seek is done, so a coarse interval was adding up to 60 ms
                // of dead time to every jump.
                while (DateTime.UtcNow < deadline &&
                       (await GetBoolSafeAsync("seeking")) is true)
                {
                    await Task.Delay(20);
                }

                var seeked = (DateTime.UtcNow - started).TotalMilliseconds;

                // A short settle only, not a quarter second: the wait above ends
                // when mpv has finished the seek, and the extra time existed to
                // cover the filter producing its first generated frame. The
                // A/V check after this measurement is what proves it is enough.
                await Task.Delay(40);
                // The same write a playback start makes, with the same failure
                // mode: an exact seek rebuilds the filter chain, and a property
                // write that lands while it holds mpv's player thread expires on
                // the client's two-second lock. This used to be one bare write
                // inside the outer "seeking is best effort" catch, so a dropped
                // resume left the picture frozen after the jump and recorded
                // nothing about why (0.60.2). EnsureRunningAsync reads `pause`
                // back and retries it the way a start does.
                await EnsureRunningAsync(
                    paused: false,
                    failureMessage: "Playback did not resume \u00b7 press Play to continue");
                AppLog.Write(
                    $"seek ready after {(DateTime.UtcNow - started).TotalMilliseconds:0} ms " +
                    $"(seek {seeked:0} ms + 40 ms settle)");
            }

            _lastTimePos = position;
            _atEnd = false;
            _lastTimeUiUpdate = DateTime.MinValue;
            UpdateTimeUi(position);
        }
        catch
        {
            // Seeking is best effort.
        }
    }

    private async Task SeekRelativeAsync(double offset)
    {
        if (!_mpvReady || _currentFile is null)
            return;

        // A bare relative seek skips everything SeekAsync does for the generating
        // modes: holding playback across the filter rebuild and re-applying the
        // audio offset. Audio seeks instantly while the regenerated chain takes a
        // moment, which is why the visual seek and the arrow keys behaved so
        // differently - a jump to 10% stayed in sync while two left-arrow steps
        // left the sound seconds away from the picture. Routing through
        // SeekAsync gives every seek the same treatment.
        var current = await GetDoubleSafeAsync("time-pos") ?? _lastTimePos;
        var target = Math.Max(0, current + offset);
        if (_duration > 0.05)
            target = Math.Min(target, _duration);

        await SeekAsync(target);
    }

    private async Task SeekToPercentAsync(double percent)
    {
        if (!_mpvReady || _currentFile is null)
            return;

        percent = Math.Clamp(percent, 0, 100);
        if (_duration > 0.05)
        {
            await SeekAsync(percent / 100.0 * _duration);
        }
        else
        {
            try
            {
                if (percent <= 0)
                    await _mpv.CommandAsync("seek", 0, "absolute+exact");
                else
                    await _mpv.CommandAsync("seek", percent, "absolute-percent+exact");
            }
            catch
            {
                // Seeking is best effort.
            }
        }

        _ = SendShowTextAsync(percent <= 0 ? "Beginning" : $"{percent:0}%", 800);
    }

    // ------------------------------------------------------------------
    // Playback commands
    // ------------------------------------------------------------------

    /// <summary>
    /// Sends a pause or play to the host, which moves the film for every PC in
    /// the share; this one follows at once so the button answers immediately,
    /// and the sync loop hands control back to the host's state if the command
    /// never lands.
    /// </summary>
    private async Task ToggleSharePauseAsync()
    {
        var client = _shareClient;
        if (client is null)
            return;

        var target = !_shareHostPaused;
        _shareHostPaused = target;
        _sharePauseRequestUntil = DateTime.UtcNow.AddSeconds(2);
        try
        {
            await client.SendControlAsync(target ? "pause" : "play");
        }
        catch
        {
            _sharePauseRequestUntil = DateTime.MinValue;
            ShowStatus("Could not reach the host. Pause and play come from it in a party.", isError: true);
            return;
        }

        try
        {
            await _mpv.SetPropertyAsync("pause", target);
            _isPaused = target;
            // A catch-up nudge left on from before the pause would resume the
            // film at a slightly wrong rate.
            await SetShareSpeedAsync(Math.Clamp(_settings.PlaybackSpeed, 0.25, 2.0));
            UpdatePlaybackUi();
        }
        catch
        {
            // The next poll applies the host's state.
        }

        AppLog.Write($"share client: {(target ? "pause" : "play")} sent to {client.Name}");
    }

    private async Task TogglePauseAsync()
    {
        if (!_mpvReady || _currentFile is null)
            return;

        // On a share the host owns the transport: stopping this PC alone would
        // leave the two rooms on different frames, so the button asks the host
        // and the shared state brings both PCs to the same pause.
        if (_shareClientMode)
        {
            await ToggleSharePauseAsync();
            return;
        }

        // In Trim Mode the End handle is the clip's end: pressing play after
        // stopping there starts again from the Start handle.
        if (_trimMode && _isPaused && _trimOutReached)
        {
            _trimOutReached = false;
            await SeekAsync(_trimIn ?? 0);
            _atEnd = false;
        }

        // At end-of-file the player is kept open on the last frame; pressing
        // play should start the clip again instead of doing nothing.
        if (_atEnd)
        {
            _atEnd = false;
            await SeekAsync(0);
            try
            {
                await _mpv.SetPropertyAsync("pause", false);
                _isPaused = false;
                UpdatePlaybackUi();
            }
            catch
            {
                // Best effort.
            }
            return;
        }

        var target = !_isPaused;
        if (target)
            RememberPosition(persist: true);
        try
        {
            await _mpv.SetPropertyAsync("pause", target);
            _isPaused = target;
            UpdatePlaybackUi();
        }
        catch
        {
            // The observed pause property corrects the UI if this fails.
        }
    }

    private async Task AdjustVolumeAsync(double delta)
    {
        var previous = _settings.Volume;
        var volume = Math.Clamp(previous + delta, 0, 150);
        _settings.Volume = volume;
        _updatingVolumeSlider = true;
        try
        {
            VolumeSlider.Value = volume;
        }
        finally
        {
            _updatingVolumeSlider = false;
        }
        UpdateVolumeReadout();
        ShowVolumeNotice();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("volume", volume);
        }
        catch
        {
            _settings.Volume = previous;
            _updatingVolumeSlider = true;
            try
            {
                VolumeSlider.Value = previous;
            }
            finally
            {
                _updatingVolumeSlider = false;
            }
        }
    }

    private async Task ToggleMuteAsync()
    {
        var target = !_settings.Muted;
        _settings.Muted = target;
        UpdatePlaybackUi();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("mute", target);
        }
        catch
        {
            _settings.Muted = !target;
            UpdatePlaybackUi();
        }
    }

    /// <summary>
    /// Turns subtitle drawing on, tick which is what speech needs to be seen:
    /// the model's cues were being added to a hidden track, so a pass finished
    /// with nothing on screen (0.60.45).
    /// </summary>
    private async Task ShowSubtitlesAsync()
    {
        if (_subtitlesVisible && SubtitleVisibilityToggle.IsChecked == true)
            return;

        _subtitlesVisible = true;
        _updatingSubtitleUi = true;
        try
        {
            SubtitleVisibilityToggle.IsChecked = true;
        }
        finally
        {
            _updatingSubtitleUi = false;
        }
        RememberSubtitlesVisible(true);
        UpdatePlaybackUi();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("sub-visibility", true);
        }
        catch
        {
            // Not fatal: the next track refresh reads the real value back.
        }
    }

    /// <summary>
    /// The tick outlives the file it was set on - it is the one control that
    /// hides every track - so every path that changes it stores the answer, and
    /// mpv's launch applies it to the next file (0.60.46).
    /// </summary>
    private void RememberSubtitlesVisible(bool visible)
    {
        if (_settings.SubtitlesVisible == visible)
            return;
        _settings.SubtitlesVisible = visible;
        _settingsService.Save(_settings);
    }

    private async Task ToggleSubtitlesAsync()
    {
        var target = !_subtitlesVisible;
        _subtitlesVisible = target;
        RememberSubtitlesVisible(target);
        UpdatePlaybackUi();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("sub-visibility", target);
        }
        catch
        {
            _subtitlesVisible = !target;
            RememberSubtitlesVisible(_subtitlesVisible);
            UpdatePlaybackUi();
        }
    }

    // ------------------------------------------------------------------
    // Subtitle flyout
    // ------------------------------------------------------------------

    private async Task ToggleSubtitlePopupAsync()
    {
        if (!_mpvReady || _currentFile is null)
        {
            ShowStatus("Load a video before choosing subtitles.", isError: true);
            return;
        }

        if (SubtitlePopup.IsOpen)
        {
            SubtitlePopup.IsOpen = false;
            return;
        }

        await RefreshSubtitleTracksAsync();

        if (_isFullscreen)
        {
            // The controls bar is hidden in fullscreen, so anchor the flyout
            // to the bottom-right of the video instead of a zero-sized button.
            SubtitlePopup.PlacementTarget = VideoAreaGrid;
            SubtitlePopup.Placement = PlacementMode.Relative;
            SubtitlePopup.HorizontalOffset = Math.Max(12, VideoAreaGrid.ActualWidth - 372);
            SubtitlePopup.VerticalOffset = Math.Max(12, VideoAreaGrid.ActualHeight - 380);
        }
        else
        {
            SubtitlePopup.PlacementTarget = SubtitleButton;
            SubtitlePopup.Placement = PlacementMode.Top;
            SubtitlePopup.HorizontalOffset = SubtitleButton.ActualWidth - 360;
            SubtitlePopup.VerticalOffset = -8;
        }

        SubtitlePopup.IsOpen = true;
    }

    private void SubtitlePopupClose_Click(object sender, RoutedEventArgs e)
        => SubtitlePopup.IsOpen = false;

    private void SubtitlePopup_PreviewKeyDown(object sender, KeyEventArgs e)
        => HandlePreviewKey(e);

    private async Task RefreshSubtitleTracksAsync()
    {
        if (!_mpvReady)
            return;

        _updatingSubtitleUi = true;
        try
        {
            _subtitlesVisible = await GetBoolSafeAsync("sub-visibility") ?? _subtitlesVisible;
            _subtitleDelay = await GetDoubleSafeAsync("sub-delay") ?? _subtitleDelay;

            _subtitleSid = 0;
            if (await GetPropertySafeAsync("sid") is { } sidElement &&
                sidElement.ValueKind == JsonValueKind.Number &&
                sidElement.TryGetInt32(out var sidValue))
            {
                _subtitleSid = sidValue;
            }

            _subtitleTracks.Clear();
            var json = await GetPropertySafeAsync("track-list");
            if (json is { } root && root.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in root.EnumerateArray())
                {
                    if (!string.Equals(GetString(track, "type"), "sub", StringComparison.Ordinal))
                        continue;

                    var id = track.TryGetProperty("id", out var idElement) &&
                             idElement.TryGetInt32(out var trackId)
                        ? trackId
                        : 0;
                    if (id <= 0)
                        continue;

                    var title = GetString(track, "title");
                    if (string.IsNullOrWhiteSpace(title))
                        title = GetString(track, "lang");
                    if (string.IsNullOrWhiteSpace(title))
                        title = "Subtitle " + ( _subtitleTracks.Count + 1);

                    // mpv names an external file after its own path, so the transcript
                    // showed up as "-d390c8ce8d75.srt". The player knows what that file
                    // is and says so, which matters now that the card sits above the list.
                    if (_asrCueFile is not null &&
                        string.Equals(GetString(track, "external-filename"), _asrCueFile, StringComparison.OrdinalIgnoreCase))
                        title = AsrTrackTitle();

                    var detail = BuildSubtitleTrackDetail(track);
                    var selected = TryGetPropertyBool(track, "selected") ||
                                   (!TryGetPropertyBool(track, "default") && id == _subtitleSid);

                    _subtitleTracks.Add(new SubtitleTrack(id, title, detail, selected));
                }
            }

            SubtitleVisibilityToggle.IsChecked = _subtitlesVisible;
            UpdateSubtitleTimingUi();
            RenderSubtitleTracks();
        }
        finally
        {
            _updatingSubtitleUi = false;
        }
    }

    private static string BuildSubtitleTrackDetail(JsonElement track)
    {
        var parts = new List<string>();
        var language = GetString(track, "lang");
        if (!string.IsNullOrWhiteSpace(language))
            parts.Add(language.ToUpperInvariant());
        var codec = GetString(track, "codec");
        if (!string.IsNullOrWhiteSpace(codec))
            parts.Add(codec.ToUpperInvariant());
        if (TryGetPropertyBool(track, "external"))
            parts.Add("external");
        if (TryGetPropertyBool(track, "forced"))
            parts.Add("forced");
        return string.Join(" · ", parts);
    }

    private async Task RefreshAudioTracksAsync()
    {
        if (!_mpvReady)
            return;

        _updatingAudioUi = true;
        try
        {
            _audioTracks.Clear();
            var json = await GetPropertySafeAsync("track-list");
            if (json is { } root && root.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in root.EnumerateArray())
                {
                    if (!string.Equals(GetString(track, "type"), "audio", StringComparison.Ordinal))
                        continue;

                    var id = track.TryGetProperty("id", out var idElement) &&
                             idElement.TryGetInt32(out var trackId)
                        ? trackId
                        : 0;
                    if (id <= 0)
                        continue;

                    var title = GetString(track, "title");
                    if (string.IsNullOrWhiteSpace(title))
                        title = GetString(track, "lang");
                    if (string.IsNullOrWhiteSpace(title))
                        title = "Audio " + (_audioTracks.Count + 1);

                    var codec = GetString(track, "codec");
                    var detail = string.IsNullOrWhiteSpace(codec) ? string.Empty : codec.ToUpperInvariant();

                    var selected = TryGetPropertyBool(track, "selected");
                    _audioTracks.Add(new AudioTrack(id, title, detail, selected));
                }
            }

            Sidebar.AudioTrackCombo.Items.Clear();
            Sidebar.AudioTrackCombo.Items.Add(new ComboBoxItem { Content = "Default (first)", Tag = 0 });
            foreach (var track in _audioTracks)
                Sidebar.AudioTrackCombo.Items.Add(new ComboBoxItem
                {
                    Content = string.IsNullOrWhiteSpace(track.Detail)
                        ? track.Title
                        : track.Title + " · " + track.Detail,
                    Tag = track.Id
                });

            int aid = 0;
            if (await GetPropertySafeAsync("aid") is { } aidElement &&
                aidElement.ValueKind == JsonValueKind.Number &&
                aidElement.TryGetInt32(out var aidValue))
            {
                aid = aidValue;
            }

            var index = 0;
            for (var i = 0; i < Sidebar.AudioTrackCombo.Items.Count; i++)
            {
                if (Sidebar.AudioTrackCombo.Items[i] is ComboBoxItem ci && ci.Tag is int tag && tag == aid)
                {
                    index = i;
                    break;
                }
            }
            Sidebar.AudioTrackCombo.SelectedIndex = index;
        }
        finally
        {
            _updatingAudioUi = false;
        }
    }

    private void RenderSubtitleTracks()
    {
        SubtitleTrackPanel.Children.Clear();

        // No "Off" row above the tracks any more: the Show subtitles tick at the
        // top of the flyout already hides every track, so the row only repeated
        // it with a second control that read as a track (0.60.45).
        foreach (var track in _subtitleTracks)
            AddSubtitleTrackRow(track.Title, track.Detail, track.Id, track.IsSelected);

        if (_subtitleTracks.Count == 0)
        {
            SubtitleTrackPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.T(
                    "No subtitle tracks in this file. Load an external subtitle below."),
                FontSize = 10.5,
                Foreground = (Brush)FindResource("TextDimBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 6, 12, 8)
            });
        }
    }

    private void AddSubtitleTrackRow(string title, string detail, int sid, bool selected)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new TextBlock
        {
            Text = selected ? "\uE73E" : string.Empty,
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 11,
            Foreground = (Brush)FindResource("Accent2Brush"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            Foreground = selected
                ? (Brush)FindResource("Accent2Brush")
                : (Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            text.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 10,
                Foreground = (Brush)FindResource("TextDimBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        Grid.SetColumn(text, 1);
        content.Children.Add(check);
        content.Children.Add(text);

        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("MenuButtonStyle"),
            Focusable = false
        };
        button.Click += async (_, _) => await SelectSubtitleTrackAsync(sid);
        SubtitleTrackPanel.Children.Add(button);
    }

    private async Task SelectSubtitleTrackAsync(int sid)
    {
        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("sid", sid <= 0 ? "no" : sid);
            _subtitleSid = Math.Max(0, sid);

            if (sid > 0 && !_subtitlesVisible)
            {
                _subtitlesVisible = true;
                await _mpv.SetPropertyAsync("sub-visibility", true);
                UpdatePlaybackUi();
            }

            await RefreshSubtitleTracksAsync();
        }
        catch (Exception ex)
        {
            ShowStatus("Could not select subtitle track: " + ex.Message, isError: true);
        }
    }

    private async Task AddSubtitleFileAsync(string path, string? title = null)
    {
        if (!_mpvReady || _currentFile is null)
        {
            ShowStatus("Load a video before adding subtitles.", isError: true);
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(title))
                await _mpv.CommandAsync("sub-add", path, "select");
            else
                await _mpv.CommandAsync("sub-add", path, "select", title);
            _subtitlesVisible = true;
            _subtitleSid = 0;
            await _mpv.SetPropertyAsync("sub-visibility", true);
            UpdatePlaybackUi();
            await Task.Delay(120);

            var track = await GetTrackInfoAsync();
            if (_media is not null)
            {
                _media.SubtitleCount = track.SubtitleCount;
                _media.SubtitleSummary = track.SubtitleSummary ?? string.Empty;
                UpdateMediaInfoUi();
            }

            await RefreshSubtitleTracksAsync();
            ShowStatus("Subtitle loaded: " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            ShowStatus("Could not load subtitle: " + ex.Message, isError: true);
        }
    }

    private async void LoadSubtitleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_mpvReady || _currentFile is null)
        {
            ShowStatus("Load a video before adding subtitles.", isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.T("Load subtitle"),
            Filter = MediaFormats.SubtitleFileFilter,
            CheckFileExists = true,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
            dialog.InitialDirectory = _settings.LastFolder;

        if (dialog.ShowDialog(this) == true)
            await AddSubtitleFileAsync(dialog.FileName);
    }

    private async void SubtitleVisibilityToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updatingSubtitleUi || !_mpvReady)
            return;

        var target = SubtitleVisibilityToggle.IsChecked == true;
        _subtitlesVisible = target;
        RememberSubtitlesVisible(target);
        UpdatePlaybackUi();

        try
        {
            await _mpv.SetPropertyAsync("sub-visibility", target);
        }
        catch
        {
            _subtitlesVisible = !target;
            RememberSubtitlesVisible(_subtitlesVisible);
            _updatingSubtitleUi = true;
            try
            {
                SubtitleVisibilityToggle.IsChecked = _subtitlesVisible;
            }
            finally
            {
                _updatingSubtitleUi = false;
            }
            UpdatePlaybackUi();
        }
    }

    private async void SubtitleDelayMinusLarge_Click(object sender, RoutedEventArgs e)
        => await AdjustSubtitleDelayAsync(-0.5);

    private async void SubtitleDelayMinus_Click(object sender, RoutedEventArgs e)
        => await AdjustSubtitleDelayAsync(-0.1);

    private async void SubtitleDelayReset_Click(object sender, RoutedEventArgs e)
        => await SetSubtitleDelayAsync(0);

    private async void SubtitleDelayPlus_Click(object sender, RoutedEventArgs e)
        => await AdjustSubtitleDelayAsync(0.1);

    private async void SubtitleDelayPlusLarge_Click(object sender, RoutedEventArgs e)
        => await AdjustSubtitleDelayAsync(0.5);

    private async Task AdjustSubtitleDelayAsync(double delta)
        => await SetSubtitleDelayAsync(_subtitleDelay + delta);

    private async Task SetSubtitleDelayAsync(double delay)
    {
        _subtitleDelay = Math.Clamp(Math.Round(delay * 10) / 10, -30.0, 30.0);
        UpdateSubtitleTimingUi();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("sub-delay", _subtitleDelay);
        }
        catch
        {
            // The observed property corrects the value if this fails.
        }
    }

    private async void SubtitleSizeMinus_Click(object sender, RoutedEventArgs e)
        => await ChangeSubtitleScaleAsync(-0.1);

    private async void SubtitleSizePlus_Click(object sender, RoutedEventArgs e)
        => await ChangeSubtitleScaleAsync(0.1);

    private async Task ChangeSubtitleScaleAsync(double delta)
    {
        _settings.SubtitleScale = Math.Clamp(
            Math.Round((_settings.SubtitleScale + delta) * 10) / 10, 0.6, 2.0);
        _settingsService.Save(_settings);
        UpdateSubtitleTimingUi();

        if (!_mpvReady)
            return;

        try
        {
            await _mpv.SetPropertyAsync("sub-scale", _settings.SubtitleScale);
        }
        catch
        {
            // Text scaling is best effort; the next launch uses the saved value.
        }
    }

    private void UpdateSubtitleTimingUi()
    {
        SubtitleDelayText.Text = $"{_subtitleDelay:+0.0;-0.0;0.0} s";
        SubtitleSizeText.Text = $"{_settings.SubtitleScale * 100:0}%";
    }

    // ------------------------------------------------------------------
    // Enhancement settings
    // ------------------------------------------------------------------

    private async void UpscaleToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        // Painted off because Low Power Mode held it down: the click means on, and
        // it turns Low Power Mode off rather than the feature (0.60.62).
        if (LowPowerPicture && Sidebar.UpscaleToggle.IsChecked != true)
        {
            if (!LeaveLowPower("image enhancement"))
            {
                SetSwitchQuietly(Sidebar.UpscaleToggle, false);
                ExplainSharePictureHold();
                return;
            }

            SetSwitchQuietly(Sidebar.UpscaleToggle, true);
        }

        _settings.FsrEnabled = Sidebar.UpscaleToggle.IsChecked == true;
        Sidebar.UpscaleOptions.Visibility = _settings.FsrEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateUpscaleStatus();
        _settingsService.Save(_settings);
        await ApplyUpscaleAsync();
    }

    private void SharpnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        _settings.FsrSharpness = (int)Math.Round(Sidebar.SharpnessSlider.Value);
        UpdateSharpnessText();
        _sharpnessDebounce.Stop();
        _sharpnessDebounce.Start();
    }

    /// <summary>
    /// Fills the two-entry mode list once; the order matches the enum values.
    /// Off / Passthrough is greyed on an SDR desktop and on SDR content, so the
    /// selection keeps a stable enum index.
    /// </summary>
    private void PopulateHdrModes()
    {
        if (Sidebar.HdrModeCombo.Items.Count != 2)
        {
            Sidebar.HdrModeCombo.Items.Clear();
            foreach (var mode in new[] { HdrMode.Dynamic, HdrMode.Off })
            {
                Sidebar.HdrModeCombo.Items.Add(new ComboBoxItem
                {
                    Content = HdrPlan.Label(mode),
                    Tag = mode
                });
            }
        }

        var display = DisplayHdrService.Current();
        foreach (var entry in Sidebar.HdrModeCombo.Items)
        {
            if (entry is ComboBoxItem item)
            {
                var available = HdrPlan.IsAvailable((HdrMode)item.Tag, _hdrContent, display);
                item.IsEnabled = available;
                // Re-set the label every time: a lock added while the option was
                // unavailable must disappear when the file or the display makes it
                // selectable again.
                item.Content = available
                    ? HdrPlan.Label((HdrMode)item.Tag)
                    : $"{HdrPlan.Label((HdrMode)item.Tag)} 🔒";
            }
        }
        Sidebar.HdrModeCombo.IsEnabled = _hdrContent;
    }

    /// <summary>
    /// Shows the effective mode without raising the change handler. A stored
    /// Off on an SDR desktop displays as Dynamic, but the stored value is not
    /// overwritten, so enabling Windows HDR brings passthrough back.
    /// </summary>
    private void SyncHdrModeUi()
    {
        PopulateHdrModes();
        var wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            var display = DisplayHdrService.Current();
            // The stored pick is what runs, so the selector shows it whenever it
            // is applicable instead of collapsing it into another mode.
            var shown = HdrPlan.IsAvailable(_settings.HdrMode, _hdrContent, display)
                ? _settings.HdrMode
                : HdrMode.Dynamic;
            Sidebar.HdrModeCombo.SelectedIndex = (int)shown;
        }
        finally
        {
            _suppressUiEvents = wasSuppressed;
        }
    }

    private async void HdrModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressUiEvents || Sidebar.HdrModeCombo.SelectedIndex < 0)
            return;

        if (Sidebar.HdrModeCombo.SelectedItem is not ComboBoxItem { Tag: HdrMode mode })
            return;
        _settings.HdrMode = mode;
        _settingsService.Save(_settings);
        DisplayHdrService.Invalidate();
        UpdateHdrStatus();
        await ApplyHdrAsync();
        await ApplyUpscaleAsync();
    }

    private static string DisplayProfileLabel(HdrDisplayProfile profile) => profile switch
    {
        HdrDisplayProfile.Auto => LocalizationService.T("Auto (detected)"),
        HdrDisplayProfile.Oled => LocalizationService.T("OLED (infinite contrast)"),
        HdrDisplayProfile.Manual => LocalizationService.T("Manual (calibrate)"),
        // A tier is no longer a capability of its own: it is a preset inside the
        // calibration card, which shows it as the pair of numbers it fills in
        // (0.60.75).
        _ => HdrTiers.Name(profile)
    };

    /// <summary>
    /// Two rows, not nine. The display is the pair of numbers the mapper aims at,
    /// so the list is only how that pair is known: read from the panel, or typed
    /// on the calibration card. The six DisplayHDR rows were certification
    /// minimums - four near-duplicates of each other, and one whose 0.4 nit floor
    /// is hundreds of times worse than a real panel's black - so they are presets
    /// on the card, and OLED is a black of 0 there, which is the infinite contrast
    /// that row stood for (0.60.75). The enum values are what settings files
    /// store, so they must not be renumbered.
    /// </summary>
    private static readonly HdrDisplayProfile[] DisplayProfileOrder =
    {
        HdrDisplayProfile.Auto,
        HdrDisplayProfile.Manual
    };

    private void PopulateHdrDisplayProfiles()
    {
        if (Sidebar.HdrDisplayCombo.Items.Count == DisplayProfileOrder.Length)
            return;

        // Entry glyphs never carry a lock of their own: the field label owns it,
        // so a stale glyph cannot sit on an entry while the field is enabled.
        Sidebar.HdrDisplayCombo.Items.Clear();
        foreach (var profile in DisplayProfileOrder)
            Sidebar.HdrDisplayCombo.Items.Add(new ComboBoxItem
            {
                Content = DisplayProfileLabel(profile),
                Tag = profile
            });
    }

    /// <summary>
    /// The applied Manual pair on the card. The calibration window edits the
    /// numbers, but closing it must not hide what is in force.
    /// </summary>
    private void UpdateManualSummary(DisplayCapability capability)
    {
        // The pair and its ratio go on two lines. In one line they came to ~33
        // characters in a column with room for ~22, so the ellipsis always ate the
        // ratio - the number the row exists to report (0.60.75).
        Sidebar.HdrManualSummaryText.Text =
            $"{capability.PeakNits:0} nit · black {capability.BlackNits:0.####}";
        Sidebar.HdrManualContrastText.Text = double.IsPositiveInfinity(capability.Contrast)
            ? "infinite contrast"
            : $"{capability.Contrast.ToString("N0", CultureInfo.InvariantCulture)}:1 contrast";
    }

    private void SyncHdrDisplayUi()
    {
        PopulateHdrDisplayProfiles();
        var wasSuppressed = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            // Select by tag, not by index: the list puts Manual directly under
            // Auto, which no longer matches the enum's numbering.
            Sidebar.HdrDisplayCombo.SelectedItem = Sidebar.HdrDisplayCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is HdrDisplayProfile profile &&
                                        profile == _settings.HdrDisplay);
            // Same rule as UpdateHdrStatus: the pair is only shown while the
            // capability field is usable, so an SDR file cannot leave a row
            // describing numbers that are not in force.
            var capability = DisplayHdrService.ResolveCapability(
                _settings.HdrDisplay, _settings.HdrDisplayPeakNits,
                _settings.HdrDisplayBlackNits);
            var manual = _settings.HdrDisplay == HdrDisplayProfile.Manual &&
                         HdrPlan.Resolve(_settings.HdrMode, _hdrContent,
                             DisplayHdrService.Current(), capability).Correction;
            Sidebar.HdrManualRow.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            if (manual)
                UpdateManualSummary(capability);
        }
        finally
        {
            _suppressUiEvents = wasSuppressed;
        }
    }

    private async void HdrDisplayCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressUiEvents || Sidebar.HdrDisplayCombo.SelectedIndex < 0)
            return;

        if (Sidebar.HdrDisplayCombo.SelectedItem is not ComboBoxItem { Tag: HdrDisplayProfile profile })
            return;

        _settings.HdrDisplay = profile;
        if (profile == HdrDisplayProfile.Manual && _settings.HdrDisplayPeakNits < 100)
        {
            // Start both numbers at what Auto resolved, so switching to Manual
            // does not silently fall back to the HDR10 baseline. Only a pair that
            // was never set is filled: a floor of 0 already written down is the
            // user's infinite contrast, not a gap (0.60.75).
            var auto = DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0);
            _settings.HdrDisplayPeakNits = (int)Math.Round(auto.PeakNits);
            if (_settings.HdrDisplayBlackNits <= 0)
                _settings.HdrDisplayBlackNits = Math.Round(auto.BlackNits, 4);
        }
        _settingsService.Save(_settings);
        SyncHdrDisplayUi();
        UpdateHdrStatus();
        await ApplyHdrAsync();
        await ApplyUpscaleAsync();

        // The card is opened by its own button, never by picking Manual: a mode
        // change must not put a window over the film the user is judging. A
        // calibration left open belongs to Manual, so leaving Manual closes it.
        if (profile != HdrDisplayProfile.Manual)
            _calibration?.Close();
    }

    /// <summary>
    /// Opens the Manual calibration card, or brings the one already open to the
    /// front. The card edits the pair and reports it back after each change, so
    /// the picture behind it is what the sliders are judged against and the
    /// stored numbers are always the applied ones.
    /// </summary>
    private void ShowCalibrationWindow()
    {
        if (_calibration is not null)
        {
            if (_calibration.WindowState == WindowState.Minimized)
                _calibration.WindowState = WindowState.Normal;
            _calibration.Activate();
            return;
        }

        var window = new DisplayCalibrationWindow(
            _settings.HdrDisplayPeakNits, _settings.HdrDisplayBlackNits)
        {
            Owner = this
        };
        window.ValuesChanged += (peak, black) =>
        {
            if (peak == _settings.HdrDisplayPeakNits &&
                Math.Abs(black - _settings.HdrDisplayBlackNits) < 1e-9)
                return;

            _settings.HdrDisplayPeakNits = peak;
            _settings.HdrDisplayBlackNits = black;
            _settingsService.Save(_settings);
            UpdateHdrStatus();
            _ = ApplyHdrAsync();
        };
        window.Closed += (_, _) => _calibration = null;
        _calibration = window;
        window.Show();
    }

    private void HdrCalibrateButton_Click(object sender, RoutedEventArgs e)
        => ShowCalibrationWindow();

    private void BuildEqUi()
    {
        if (_sidebar is null)
            return;

        if (Sidebar.EqBandPanel is null || Sidebar.EqPresetCombo is null)
            return;

        Sidebar.EqPresetCombo.Items.Clear();
        foreach (var preset in AudioDsp.EqPresets)
            Sidebar.EqPresetCombo.Items.Add(new ComboBoxItem { Content = preset, Tag = preset });

        Sidebar.EqBandPanel.Children.Clear();
        for (var i = 0; i < AudioDsp.EqBands.Length; i++)
        {
            var row = new Grid { Margin = new Thickness(0, i == 0 ? 0 : 3, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

            var label = new TextBlock
            {
                Text = AudioDsp.EqBands[i].Label,
                FontSize = 10.5,
                Foreground = (Brush)FindResource("TextDimBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            var slider = new Slider
            {
                Minimum = -12,
                Maximum = 12,
                TickFrequency = 0.5,
                IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true,
                Focusable = false,
                Style = (Style)FindResource("SeekSliderStyle"),
                Tag = i,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            slider.ValueChanged += EqBand_ValueChanged;
            Grid.SetColumn(slider, 1);
            row.Children.Add(slider);

            var value = new TextBlock
            {
                Text = "0.0",
                FontSize = 10.5,
                Foreground = (Brush)FindResource("TextBrush"),
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);

            _eqSliders[i] = slider;
            _eqValueTexts[i] = value;
            Sidebar.EqBandPanel.Children.Add(row);
        }
    }

    private void SetEqBands(double[] bands)
    {
        RefreshEqOverrideNote();
        _updatingEq = true;
        try
        {
            for (var i = 0; i < _eqSliders.Length; i++)
            {
                var gain = i < bands.Length ? Math.Clamp(bands[i], -12, 12) : 0;
                _eqSliders[i].Value = gain;
                _eqValueTexts[i].Text = gain.ToString("0.0", CultureInfo.InvariantCulture);
            }
        }
        finally
        {
            _updatingEq = false;
        }
    }

    private void SelectEqPreset(string preset)
    {
        var wanted = AudioDsp.NormalizePreset(preset);
        foreach (var entry in Sidebar.EqPresetCombo.Items)
        {
            if (entry is ComboBoxItem item &&
                string.Equals(item.Tag as string, wanted, StringComparison.Ordinal))
            {
                var wasUpdating = _updatingEq;
                _updatingEq = true;
                try
                {
                    Sidebar.EqPresetCombo.SelectedItem = item;
                }
                finally
                {
                    _updatingEq = wasUpdating;
                }

                return;
            }
        }
    }

    /// <summary>
    /// Fills the speaker selector from the file's own layout: "All speakers"
    /// plus one entry per real channel, in the layout's order. Rebuilt only when
    /// the channel count changes; the current target is kept when it survives.
    /// </summary>
    private void RebuildEqTargets(int channels, string prefer)
    {
        channels = AudioDsp.LayoutChannels(channels);
        if (channels == _eqTargetChannels)
            return;

        _eqTargetChannels = channels;
        var names = AudioDsp.ChannelNames(channels);
        AppLog.Write($"eq: {channels} channel(s) in the layout, " +
                     $"{names.Length} speaker target(s) beside the whole mix");
        var shortNames = AudioDsp.ChannelShortNames(channels);

        var wanted = AudioDsp.NormalizeTarget(prefer);
        if (AudioDsp.ParseChannel(wanted) >= channels)
            wanted = AudioDsp.AllTarget;

        _updatingEq = true;
        try
        {
            Sidebar.EqTargetCombo.Items.Clear();
            Sidebar.EqTargetCombo.Items.Add(new ComboBoxItem
            {
                Content = LocalizationService.T("All speakers"),
                Tag = AudioDsp.AllTarget
            });
            for (var channel = 0; channel < names.Length; channel++)
            {
                Sidebar.EqTargetCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{names[channel]} ({shortNames[channel]})",
                    Tag = AudioDsp.ChannelTarget(channel)
                });
            }
        }
        finally
        {
            _updatingEq = false;
        }

        SelectEqTarget(wanted);
    }

    /// <summary>
    /// Takes the channel count mpv reports for the running audio chain and hands
    /// it to everything that depends on the layout: the speaker selector, the
    /// status line and the filter graph itself. Called from the property
    /// observation, so it lands after the chain exists even though the open's own
    /// probe ran too early to see it.
    /// </summary>
    private void UpdateAudioChannels(int channels)
    {
        if (channels <= 0)
            return;

        _chainChannels = channels;
        if (_media is not { } media || channels == media.AudioChannels)
            return;

        AppLog.Write($"audio: the chain carries {channels} channel(s), " +
                     $"the open's probe read {media.AudioChannels}");
        media.AudioChannels = channels;
        UpdateAudioUi();
        _ = ApplyAudioDspAsync();
    }

    private void UpdateAudioUi()
    {
        var bitstream = Sidebar.BitstreamToggle.IsChecked == true;
        Sidebar.AudioProcessingPanel.IsEnabled = !bitstream;
        Sidebar.AudioProcessingPanel.Opacity = bitstream ? 0.5 : 1.0;
        // Level now sits above Output, outside the panel, so the bitstream gate has
        // to reach it by name or a raw stream leaves two dead switches lit (0.60.68).
        Sidebar.AudioLevelCard.IsEnabled = !bitstream;
        Sidebar.AudioLevelCard.Opacity = bitstream ? 0.5 : 1.0;
        Sidebar.ExclusiveToggle.IsEnabled = !bitstream;

        Sidebar.AudioOutputStatusText.Text = LocalizationService.T(bitstream
            ? "HDMI bitstream · raw Dolby/DTS · processing bypassed"
            : Sidebar.ExclusiveToggle.IsChecked == true
                ? "PCM · WASAPI exclusive · Windows mixer bypassed"
                : "PCM · Windows mixer");

        if (bitstream)
        {
            Sidebar.AudioDspStatusText.Text =
                LocalizationService.T("Processing is bypassed while HDMI bitstream is on.");
            return;
        }

        // Prefer the saved speaker, not the one currently shown: at startup the
        // selector only has All (no file yet), and a later file should bring the
        // saved speaker back instead of leaving it on All.
        RebuildEqTargets(_media?.AudioChannels ?? 0, _settings.AudioEqTarget);

        var active = new List<string>();
        if (Sidebar.NightModeToggle.IsChecked == true)
            active.Add("Night");
        if (Sidebar.SpatializerToggle.IsChecked == true)
            active.Add("Headphone space");
        if (!AudioDsp.IsFlat(AudioDsp.Curve(_settings, AudioDsp.AllTarget)))
            active.Add("EQ");
        var speakerNames = AudioDsp.ChannelShortNames(_media?.AudioChannels ?? 0);
        for (var channel = 0; channel < speakerNames.Length; channel++)
        {
            if (!AudioDsp.IsFlat(AudioDsp.Curve(_settings, AudioDsp.ChannelTarget(channel))))
                active.Add("EQ " + speakerNames[channel]);
        }
        if (Sidebar.LoudnessToggle.IsChecked == true)
            active.Add("R128 −18 LUFS");
        if (Sidebar.PeakLimiterToggle.IsChecked == true)
            active.Add("−1 dBFS limiter");

        Sidebar.AudioDspStatusText.Text = active.Count == 0
            ? "No processing · source PCM"
            : string.Join(" · ", active);
    }

    private async Task ApplyAudioDspAsync()
    {
        if (!_mpvReady)
            return;

        try
        {
            var graph = AudioDsp.BuildGraph(_settings, _media?.AudioChannels ?? 0);
            var af = graph.Length == 0 ? string.Empty : "lavfi=[" + graph + "]";
            await _mpv.SetPropertyAsync("af", af);
            await _mpv.SetPropertyAsync(
                "audio-spdif", _settings.AudioBitstream ? AudioDsp.BitstreamCodecs : string.Empty);
            await _mpv.SetPropertyAsync("audio-exclusive", _settings.AudioExclusive);
            AppLog.Write($"audio dsp: af={(af.Length == 0 ? "off" : af)} bitstream={_settings.AudioBitstream} " +
                         $"exclusive={_settings.AudioExclusive}");
        }
        catch (Exception ex)
        {
            AppLog.Write("audio dsp apply failed: " + ex.Message);
        }
    }

    private void AudioDspDebounce_Tick(object? sender, EventArgs e)
    {
        _audioDspDebounce.Stop();
        _settingsService.Save(_settings);
        _ = ApplyAudioDspAsync();
    }

    private async void AudioOutputToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        _settings.AudioBitstream = Sidebar.BitstreamToggle.IsChecked == true;
        _settings.AudioExclusive = Sidebar.ExclusiveToggle.IsChecked == true;
        _settingsService.Save(_settings);
        UpdateAudioUi();

        // A bitstream/exclusive change is a device negotiation, not a filter
        // edit. Restarting is the only reliable way to reopen the output with
        // both launch options in place; the position is preserved.
        if (_currentFile is not null)
            await RestartForSettingsAsync();
    }

    private async void AudioProcessingToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        _settings.AudioNightMode = Sidebar.NightModeToggle.IsChecked == true;
        _settings.AudioDialogueBoost = Sidebar.DialogueBoostToggle.IsChecked == true;
        _settings.AudioSpatializer = Sidebar.SpatializerToggle.IsChecked == true;
        _settings.AudioLoudnessNormalization = Sidebar.LoudnessToggle.IsChecked == true;
        _settings.AudioPeakLimiter = Sidebar.PeakLimiterToggle.IsChecked == true;
        _settingsService.Save(_settings);
        UpdateAudioUi();
        await ApplyAudioDspAsync();
    }

    /// <summary>Shows a speaker's curve in the sliders, without touching audio.</summary>
    private void SelectEqTarget(string target)
    {
        var wanted = AudioDsp.NormalizeTarget(target);
        foreach (var entry in Sidebar.EqTargetCombo.Items)
        {
            if (entry is ComboBoxItem item &&
                string.Equals(item.Tag as string, wanted, StringComparison.Ordinal))
            {
                var wasUpdating = _updatingEq;
                _updatingEq = true;
                try
                {
                    Sidebar.EqTargetCombo.SelectedItem = item;
                }
                finally
                {
                    _updatingEq = wasUpdating;
                }

                _eqTarget = wanted;
                return;
            }
        }

        _eqTarget = AudioDsp.AllTarget;
    }

    /// <summary>
    /// Switches which speaker's curve the sliders edit. The audio graph already
    /// carries every curve, so this is a pure view change: nothing is applied.
    /// </summary>
    private void EqTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressUiEvents || _updatingEq)
            return;
        if (Sidebar.EqTargetCombo.SelectedItem is not ComboBoxItem { Tag: string target })
            return;

        _eqTarget = AudioDsp.NormalizeTarget(target);
        _settings.AudioEqTarget = _eqTarget;
        _settingsService.Save(_settings);

        var curve = AudioDsp.Curve(_settings, _eqTarget);
        SetEqBands(curve);
        SelectEqPreset(AudioDsp.PresetFor(curve));
        UpdateAudioUi();
    }

    /// <summary>
    /// Says so when the whole-mix curve is keeping the speaker curves out of the
    /// chain: those sliders still edit and save their curve, it simply is not
    /// playing, and nothing else on the card would say why (2026-12-01).
    /// </summary>
    private void RefreshEqOverrideNote()
    {
        if (Sidebar.EqAllNote is null)
            return;

        var overridden = AudioDsp.AllOverridesSpeakers(_settings);
        Sidebar.EqAllNote.Text = overridden
            ? LocalizationService.T(
                "All speakers has bands set, so it overrides the per-speaker curves - clear it to hear them again")
            : string.Empty;
        Sidebar.EqAllNote.Visibility = overridden ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void EqPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressUiEvents || _updatingEq)
            return;
        if (Sidebar.EqPresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset } || preset == "Custom")
            return;

        var gains = AudioDsp.PresetGains(preset);
        Array.Copy(gains, AudioDsp.Curve(_settings, _eqTarget),
            Math.Min(gains.Length, AudioDsp.EqBands.Length));

        // A preset on the whole mix owns the whole mix: it replaces whatever was
        // set per speaker instead of stacking on top of it.
        if (_eqTarget == AudioDsp.AllTarget)
            AudioDsp.ClearChannelCurves(_settings);

        SetEqBands(AudioDsp.Curve(_settings, _eqTarget));
        _settingsService.Save(_settings);
        UpdateAudioUi();
        await ApplyAudioDspAsync();
    }

    private void EqBand_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressUiEvents || _updatingEq || sender is not Slider { Tag: int band })
            return;

        var gain = Math.Round(Math.Clamp(e.NewValue, -12, 12) * 2) / 2;
        var curve = AudioDsp.Curve(_settings, _eqTarget);
        curve[band] = gain;
        _eqValueTexts[band].Text = gain.ToString("0.0", CultureInfo.InvariantCulture);
        SelectEqPreset("Custom");
        SelectEqPreset("Custom");
        RefreshEqOverrideNote();
        _settingsService.Save(_settings);
        UpdateAudioUi();
        _audioDspDebounce.Stop();
        _audioDspDebounce.Start();
    }

    private async void EqReset_Click(object sender, RoutedEventArgs e)
    {
        Array.Clear(AudioDsp.Curve(_settings, _eqTarget));
        if (_eqTarget == AudioDsp.AllTarget)
            AudioDsp.ClearChannelCurves(_settings);
        SelectEqPreset("Flat");
        SetEqBands(AudioDsp.Curve(_settings, _eqTarget));
        _settingsService.Save(_settings);
        UpdateAudioUi();
        await ApplyAudioDspAsync();
    }

    /// <summary>
    /// Back to zero through the same path a drag takes, so the saved setting,
    /// mpv's <c>audio-delay</c> and the watchdog handover all happen exactly
    /// once instead of a second copy of that logic.
    /// </summary>
    private void AudioDelayReset_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready)
            return;

        // At zero the slider raises nothing, so the readout is the only thing
        // left to correct (a value restored from settings.json can land on a
        // rounded non-zero, which the slider then reports as 0).
        if (Math.Abs(Sidebar.AudioDelaySlider.Value) < 0.5)
        {
            _settings.AudioDelayMs = 0;
            Sidebar.AudioDelayValueText.Text = "0 ms";
            return;
        }

        Sidebar.AudioDelaySlider.Value = 0;
    }

    private async void AudioDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        var wasManual = _settings.AudioDelayMs != 0;
        _settings.AudioDelayMs = (int)Math.Round(Sidebar.AudioDelaySlider.Value);
        _settingsService.Save(_settings);
        Sidebar.AudioDelayValueText.Text = _settings.AudioDelayMs + " ms";
        AppLog.Write($"audio delay: manual={_settings.AudioDelayMs}ms applied={AudioDelaySeconds}s");

        // The automatic correction is folded into AudioDelaySeconds; keeping the
        // old applied offset would make the sync report "restore" manual delay
        // plus an automatic correction the user just replaced.
        _appliedAudioDelay = 0;

        if (_mpvReady)
        {
            try { await _mpv.SetPropertyAsync("audio-delay", AudioDelaySeconds); }
            catch { }
        }

        // Moving the slider back to zero hands control to the watchdog again.
        if (wasManual && _settings.AudioDelayMs == 0 &&
            _mpvReady && !_isPaused && _plan?.Mode != FrameGenerationMode.Off &&
            !_audioSyncWatchRunning)
        {
            _ = WatchAudioSyncAsync(Volatile.Read(ref _playbackGeneration));
        }
    }

    private async void AudioTrackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressUiEvents || !_mpvReady || _updatingAudioUi)
            return;

        if (Sidebar.AudioTrackCombo.SelectedItem is ComboBoxItem item && item.Tag is int id)
        {
            try
            {
                await _mpv.SetPropertyAsync("aid", id == 0 ? "auto" : id);
                await ApplyAudioDspAsync();
            }
            catch { }
        }
    }

    private async void DebandToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        // Same as the Image Enhancement switch: a held-off click means on, and Low
        // Power Mode is what gives (0.60.62).
        if (LowPowerPicture && Sidebar.DebandToggle.IsChecked != true)
        {
            if (!LeaveLowPower("debanding"))
            {
                SetSwitchQuietly(Sidebar.DebandToggle, false);
                ExplainSharePictureHold();
                return;
            }

            SetSwitchQuietly(Sidebar.DebandToggle, true);
        }

        _settings.DebandingEnabled = Sidebar.DebandToggle.IsChecked == true;
        _settingsService.Save(_settings);
        await ApplyDebandAsync();
    }

    private void HistoryToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressUiEvents)
            return;

        _settings.FileHistoryEnabled = Sidebar.HistoryToggle.IsChecked == true;
        if (!_settings.FileHistoryEnabled)
            _settings.RecentFiles.Clear();
        PopulateRecentFiles();
        _settingsService.Save(_settings);
    }

    private async void SharpnessDebounce_Tick(object? sender, EventArgs e)
    {
        _sharpnessDebounce.Stop();
        _settingsService.Save(_settings);

        if (_settings.FsrEnabled)
            await ApplyUpscaleAsync();
    }

    private async void FramegenDebounce_Tick(object? sender, EventArgs e)
    {
        _framegenDebounce.Stop();

        if (_currentFile is null)
        {
            SetFrameGenBusy(false);
            UpdateFramegenUi();
            _settingsService.Save(_settings);
            return;
        }

        var superseded = false;
        try
        {
            // Mode, scale, rate, engine and the SVPflow processor all reach mpv
            // through the generator's script, so every one of them is applied by
            // rebuilding the filter in place - none of them restarts playback
            // (0.60.70, 0.60.71). The one exception is leaving the PyTorch
            // engine, which restarts because that write is what wedged mpv
            // (0.60.79).
            var outcome = await TryReloadFrameGenerationAsync();

            // A newer click owns the switch: it saved the settings when it made
            // them and holds the busy bar while it runs. Restarting from here
            // would reopen the film twice (0.60.79).
            if (outcome == FrameSwitchOutcome.Superseded)
            {
                superseded = true;
                return;
            }

            if (outcome == FrameSwitchOutcome.Applied)
            {
                _settingsService.Save(_settings);
                return;
            }

            // A filter that failed on start is recovered by the fallback, which is
            // already restarting the film without it; a restart from here would
            // race that one and reopen the file twice (0.60.74).
            if (_frameGenSwitchAbandoned)
            {
                _frameGenSwitchAbandoned = false;
                _settingsService.Save(_settings);
                return;
            }

            await RestartForSettingsAsync();
        }
        finally
        {
            if (!superseded)
                SetFrameGenBusy(false);
        }
    }

    // ------------------------------------------------------------------
    // Video context menu
    // ------------------------------------------------------------------

    private void ShowVideoMenu()
    {
        if (!_ready || _shuttingDown)
            return;

        CloseSidebarAnimated();
        if (SubtitlePopup.IsOpen)
            SubtitlePopup.IsOpen = false;

        AppLog.Write("video menu: open");
        BuildVideoMenu();

        if (NativeMethods.GetCursorPos(out var cursor))
        {
            var source = PresentationSource.FromVisual(this);
            var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var position = transform.Transform(new Point(cursor.X, cursor.Y));
            VideoMenuPopup.PlacementTarget = VideoAreaGrid;
            VideoMenuPopup.Placement = PlacementMode.AbsolutePoint;
            VideoMenuPopup.HorizontalOffset = position.X;
            VideoMenuPopup.VerticalOffset = position.Y;
        }
        else
        {
            VideoMenuPopup.PlacementTarget = VideoAreaGrid;
            VideoMenuPopup.Placement = PlacementMode.MousePoint;
        }

        VideoMenuPopup.IsOpen = true;
    }

    private void CloseVideoMenu()
        => VideoMenuPopup.IsOpen = false;

    // Right-click anywhere on the player surface (title bar, video area, transport
    // bar) summons the video context menu; the mpv host already routes presses over
    // the video surface through its own RightClick event.
    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        => ShowVideoMenu();

    private void BuildVideoMenu()
    {
        VideoMenuPanel.Children.Clear();

        // Every mode, speed, upscaling, HDR, debanding, sidebar and fullscreen
        // switch lives on the card or the transport bar that owns it, so the
        // menu carries only what has no other home (0.60.39).
        //
        // Top to bottom: opening a film, then Preferences (languages, packs and
        // keybinds are that one card now, 2026-11-28), then the two one-off actions
        // on the file playing - crop black bars and the tour - and the reset behind
        // a separator.
        AddMenuButton("Open file…", false, () => _ = PickAndOpenAsync());
        AddMenuButton("Open URL…", false, ShowOpenUrlWindow);
        AddMenuButton("Preferences…", false, () =>
        {
            CloseVideoMenu();
            ShowPreferencesWindow();
        });
        AddMenuButton(_settings.CropBlackBars ? "Black bars cropped" : "Crop black bars",
                      _settings.CropBlackBars, () => _ = ToggleCropFromMenuAsync());
        // The tour is offered once per install, so this is the only way back to it
        // afterwards; it holds the film like the first-launch tour does (0.60.74).
        AddMenuButton("Replay tour", false, () =>
        {
            CloseVideoMenu();
            _ = StartTourAsync(replay: true);
        });
        AddMenuSeparator();
        AddMenuButton("Reset to defaults & clear logs/cache", false, ResetToDefaultsAndClearRuntime);
    }

    /// <summary>
    /// The Open URL card: one field, and a link is handed to
    /// <see cref="OpenMediaAsync"/>, which already treats a network URL as a path
    /// that needs nothing from this disk (no existence check, no sidecars, no
    /// folder walk, no waveform). The address the user pasted is all this card
    /// passes on - no cookies, headers, DRM keys or proxy - and mpv's own
    /// demuxers decide what plays on the other end. The card itself lives in
    /// OpenUrlDialog.xaml so it wears the player's own chrome and button styles
    /// instead of the stock WPF ones (2026-11-29).
    /// </summary>
    private void ShowOpenUrlWindow()
    {
        CloseVideoMenu();

        if (_openUrlWindow is { IsVisible: true })
        {
            _openUrlWindow.Activate();
            return;
        }

        var card = new OpenUrlDialog { Owner = this };
        card.Closed += (_, _) =>
        {
            _openUrlWindow = null;

            // The card closes before the film loads, so the picture is not held
            // behind a window that is still on screen.
            if (card.Url is { } url)
                _ = OpenMediaAsync(url);
        };

        _openUrlWindow = card;
        card.Show();
        card.Activate();
    }

    /// <summary>
    /// The paywall card. Nothing opens it today: Export is free, so no feature is
    /// locked and the licence row in Preferences is gone (2026-11-29). It stays in
    /// the tree for the Server - a locked feature asks, the card verifies a key
    /// and the player keeps it. Modeless, like the other cards, so the film keeps
    /// playing behind it; a key that verifies is written to the settings file here,
    /// because the card is not allowed to touch disk.
    /// </summary>
    internal void ShowUnlockCard()
    {
        if (_unlockWindow is { IsVisible: true })
        {
            _unlockWindow.Activate();
            return;
        }

        var card = new UnlockDialog { Owner = this };
        card.Unlocked += (key, _) =>
        {
            // The card verified the key and told Entitlement already; this only
            // keeps it, so the next launch does not have to ask again.
            _settings.ExportKey = key;
            _settingsService.Save(_settings);
            ShowStatus("Export is unlocked on this PC.");
        };
        card.Closed += (_, _) =>
        {
            if (ReferenceEquals(_unlockWindow, card))
                _unlockWindow = null;
        };

        _unlockWindow = card;
        card.Show();
        card.Activate();
    }

    // ------------------------------------------------------------------
    // Reset to defaults & clear logs/cache
    // ------------------------------------------------------------------

    private void ResetToDefaultsAndClearRuntime()
    {
        CloseVideoMenu();

        // Diagnostics + runtime scratch first, so a half-reset never leaves
        // stale state behind.
        try { AppLog.Clear(); } catch { }
        try
        {
            var mpvLog = Path.Combine(AppPaths.Folder, "mpv.log");
            if (File.Exists(mpvLog))
                File.Delete(mpvLog);
        }
        catch { }
        try
        {
            if (Directory.Exists(MpvOptions.ShaderCacheDirectory))
                Directory.Delete(MpvOptions.ShaderCacheDirectory, true);
        }
        catch { }
        try
        {
            var rifeScript = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SavitarPlayer", "frame-generation.vpy");
            if (File.Exists(rifeScript))
                File.Delete(rifeScript);
        }
        catch { }

        // Fresh settings, persisted, then pushed through the same UI/apply
        // path the toggles use.
        _settings = new AppSettings();
        _settingsService.Save(_settings);
        ApplySettingsToUi();
        if (_currentFile is null)
        {
            UpdateFramegenUi();
            return;
        }
        _ = RestartForSettingsAsync();
    }

    private void AddMenuButton(string label, bool isChecked, Action action)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new TextBlock
        {
            Text = isChecked ? "\uE73E" : string.Empty,
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 11,
            Foreground = (Brush)FindResource("Accent2Brush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new TextBlock
        {
            // The menu is built after the window loaded, so it is translated here
            // rather than by the walk that fits the language (2026-11-28).
            Text = LocalizationService.T(label),
            FontSize = 12,
            Foreground = (Brush)FindResource("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        content.Children.Add(check);
        content.Children.Add(text);

        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("MenuButtonStyle")
        };
        button.Click += (_, _) =>
        {
            CloseVideoMenu();
            action();
        };
        VideoMenuPanel.Children.Add(button);
    }

    private void AddMenuSeparator()
    {
        VideoMenuPanel.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)FindResource("BorderSoftBrush"),
            Margin = new Thickness(6, 5, 6, 5)
        });
    }

    // ------------------------------------------------------------------
    // Keyboard
    // ------------------------------------------------------------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        => HandlePreviewKey(e);

    private void HandlePreviewKey(KeyEventArgs e)
    {
        if (e.Handled || !_ready || _shuttingDown)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        // The tour owns Escape while it is up, so the key that ends the guide is
        // the same one the caption offers instead of leaving fullscreen behind it.
        if (_tour is not null && key == Key.Escape)
        {
            e.Handled = true;
            _tour.Skip();
            return;
        }

        // Photo mode owns the arrows and Escape; nothing of the player's own
        // shortcuts applies while a still is on screen.
        if (_photoMode)
        {
            switch (key)
            {
                case Key.Left:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        ShowAdjacentPhoto(-1);
                    return;
                case Key.Right:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        ShowAdjacentPhoto(1);
                    return;
                case Key.Escape:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        ExitPhotoMode();
                    return;
            }

            // A still has no player shortcuts at all: no pause, no sidebar, no
            // mute. Alt combinations still reach the window (Alt+F4 closes).
            if ((modifiers & ModifierKeys.Alt) == 0)
                e.Handled = true;
            return;
        }

        // Chapters step with Page Down and Page Up, the keys most players use
        // for the same move. Nothing happens in a file without chapters, so
        // the page keys still page wherever they are listened for.
        if ((key is Key.PageDown or Key.PageUp) && modifiers == ModifierKeys.None &&
            _chapters.Count > 0 && !_trimMode)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                _ = JumpChapterAsync(key == Key.PageDown ? 1 : -1);
            return;
        }

        // Space is deliberately global: it toggles playback even when a
        // button, checkbox or slider has focus, and it never activates that
        // control.
        if (key == Key.Space && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                _ = TogglePauseAsync();
            return;
        }

        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            if (_trimMode)
            {
                e.Handled = true;
                CancelTrimMode();
                return;
            }

            if (VideoMenuPopup.IsOpen)
            {
                e.Handled = true;
                VideoMenuPopup.IsOpen = false;
                return;
            }

            if (SubtitlePopup.IsOpen)
            {
                e.Handled = true;
                SubtitlePopup.IsOpen = false;
                return;
            }

            if (SidebarPopup.IsOpen)
            {
                e.Handled = true;
                CloseSidebarAnimated();
                return;
            }

            if (_isFullscreen)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                    ExitFullscreen();
            }
            return;
        }

        // A focused text field owns plain typing and editing keys: a digit is
        // text, not a percentage seek, and the arrows move the caret instead of
        // seeking / changing volume. Escape and Space keep their global
        // meanings from above.
        if (modifiers == ModifierKeys.None && Keyboard.FocusedElement is TextBoxBase)
            return;

        // Trim mode owns bare C / comma / period while it is active; C leaves
        // the mode now that the handles are placed by the mode itself.
        if (_trimMode && modifiers == ModifierKeys.None)
        {
            switch (key)
            {
                case Key.C:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        CancelTrimMode();
                    return;
                // Arrows step exactly one source frame here, so a mark can be
                // placed and checked frame by frame instead of the 5 s jump the
                // same keys make outside Trim Mode.
                case Key.Left:
                    e.Handled = true;
                    _ = SeekTrimFrameAsync(backward: true);
                    return;
                case Key.Right:
                    e.Handled = true;
                    _ = SeekTrimFrameAsync(backward: false);
                    return;
                case Key.OemComma:
                    e.Handled = true;
                    HandleTrimNudge(backward: true);
                    return;
                case Key.OemPeriod:
                    e.Handled = true;
                    HandleTrimNudge(backward: false);
                    return;
                // The marks, not the film's ends: what the clip starts and ends
                // on is what Trim Mode is about. Unbound outside it.
                case Key.Home:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        SeekToTrimMark(atEnd: false);
                    return;
                case Key.End:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        SeekToTrimMark(atEnd: true);
                    return;
            }
        }

        if (ShortcutCatalog.IsModifierKey(key) ||
            key is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        var text = ShortcutCatalog.Format(key, modifiers);
        if (_shortcutMap.TryGetValue(text, out var id))
        {
            e.Handled = true;
            if (!e.IsRepeat || IsRepeatableShortcut(id))
                ExecuteShortcut(id);
            return;
        }

        // C toggles Trim Mode: it enters here when the mode is off, and the
        // trim block above leaves it when the mode is on. Checked after the
        // shortcut map so a user who bound C to something else keeps that
        // binding.
        if (modifiers == ModifierKeys.None && key == Key.C && _currentFile is not null)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                EnterTrimMode();
            return;
        }

        // F and F11 stay hidden fullscreen aliases until another action
        // claims them; Enter is the visible default.
        if (modifiers == ModifierKeys.None && key is Key.F or Key.F11)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                ToggleFullscreen();
        }
    }

    private void BuildShortcutMap()
    {
        _settings.Shortcuts = ShortcutCatalog.Normalize(_settings.Shortcuts);
        _shortcutMap.Clear();

        foreach (var definition in ShortcutCatalog.All)
            _shortcutMap[ShortcutCatalog.GetKey(_settings.Shortcuts, definition.Id)] = definition.Id;
    }

    private string GetShortcut(string id)
        => ShortcutCatalog.GetKey(_settings.Shortcuts, id);

    private static bool IsRepeatableShortcut(string id)
        => id is "seekBack" or "seekForward" or "volumeUp" or "volumeDown";

    private void ExecuteShortcut(string id)
    {
        switch (id)
        {
            case "playPause":
                _ = TogglePauseAsync();
                break;
            case "seekBack":
                _ = SeekRelativeAsync(-10);
                break;
            case "seekForward":
                _ = SeekRelativeAsync(10);
                break;
            case "volumeUp":
                _ = AdjustVolumeAsync(2);
                break;
            case "volumeDown":
                _ = AdjustVolumeAsync(-2);
                break;
            case "mute":
                _ = ToggleMuteAsync();
                break;
            case "subtitles":
                _ = ToggleSubtitlesAsync();
                break;
            case "fullscreen":
                ToggleFullscreen();
                break;
            case "open":
                _ = PickAndOpenAsync();
                break;
            case "seek10":
                _ = SeekToPercentAsync(10);
                break;
            case "seek20":
                _ = SeekToPercentAsync(20);
                break;
            case "seek30":
                _ = SeekToPercentAsync(30);
                break;
            case "seek40":
                _ = SeekToPercentAsync(40);
                break;
            case "seek50":
                _ = SeekToPercentAsync(50);
                break;
            case "seek60":
                _ = SeekToPercentAsync(60);
                break;
            case "seek70":
                _ = SeekToPercentAsync(70);
                break;
            case "seek80":
                _ = SeekToPercentAsync(80);
                break;
            case "seek90":
                _ = SeekToPercentAsync(90);
                break;
            case "seekStart":
                _ = SeekToPercentAsync(0);
                break;
            case "escape":
                if (_isFullscreen)
                    ExitFullscreen();
                break;
        }
    }
}
