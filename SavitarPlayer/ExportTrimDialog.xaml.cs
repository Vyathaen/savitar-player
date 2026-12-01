using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SavitarPlayer.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// Compact export dialog for the Trim / clip feature. Collects the output
/// path (via a SaveFileDialog), the resolution tier (Original = lossless
/// stream copy, or a downscale strictly below the source height) and the
/// optional frame-accurate re-encode, then reports the settings to the owner
/// through <see cref="ExportRequested"/> — the owner runs ffmpeg and drives
/// <see cref="UpdateProgress"/>. "Open folder" opens the output directory
/// directly. While the dialog has focus, `,` / `.` nudge the marks and `C`
/// closes the window (which leaves Trim Mode).
/// </summary>
public partial class ExportTrimDialog : Window
{
    public event EventHandler? ExportRequested;
    public event EventHandler? OpenFolderRequested;

    /// <summary>Raised when the dialog has focus and the user presses `,`
    /// (backward: In one frame earlier) or `.` (forward: Out one frame
    /// later).</summary>
    public event Action<bool>? NudgeRequested;

    public string InputPath { get; }
    public double Start { get; set; }
    public double End { get; set; }
    public double Duration => End - Start;
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public string SourceCodec { get; }
    public string SuggestedOutput { get; }

    /// <summary>Null = Original (lossless stream copy); otherwise the target
    /// *height* in pixels for the downscale tier.</summary>
    public int? SelectedScaleWidth { get; set; } = null;

    /// <summary>Target width in pixels for a GIF export, which replaces the
    /// container tiers in the same Resolution box (a GIF has no "original"
    /// copy to make).</summary>
    public int? SelectedGifWidth { get; set; } = ExportFormats.DefaultGifWidth;

    /// <summary>True while the dialog is set to write an animated GIF. That is
    /// its own switch beside the video containers, not an entry in the Format
    /// list: a GIF is not a container for a codec, so the encoder, codec,
    /// frame-accurate and audio-only choices do not describe it.</summary>
    public bool IsGif => GifFormatButton?.IsChecked == true;

    /// <summary>Re-encode the original resolution so the cut lands on exact
    /// frames — only relevant to the Original tier, since a downscale already
    /// re-encodes and therefore cuts exactly.</summary>
    public bool FrameAccurate => FrameAccurateBox.IsChecked == true;

    /// <summary>Codec the re-encoded clip is written with. Ignored by the
    /// lossless Original tier, which stream-copies the source codec.</summary>
    public ExportCodec Codec { get; private set; }

    /// <summary>GPU = the best hardware encoder this machine has (detected, not
    /// assumed); CPU = pixel-exact SVT-AV1.</summary>
    public ExportAcceleration Acceleration { get; private set; } = ExportAcceleration.Gpu;

    /// <summary>Writes only the clip's audio, as an MP3. Everything the video
    /// options would decide is ignored while this is on.</summary>
    public bool AudioOnly => AudioOnlyBox.IsChecked == true;

    /// <summary>The container picked in the Format box.</summary>
    public ExportFormat Format =>
        FormatCombo.SelectedItem is ComboBoxItem { Tag: ExportFormat format }
            ? format
            : ExportFormat.Mkv;

    private readonly ProgressBar _progressBar;
    private readonly ComboBox _resolutionCombo;
    private readonly Dictionary<ExportCodec, VideoTrimService.GpuSupport> _gpuSupport = new();

    /// <summary>A Resolution entry that is a GIF width rather than a container
    /// scale tier; the tag type is what tells the two apart.</summary>
    private sealed record GifWidthChoice(int Width);

    private bool _resolutionShowsGifWidths;
    private int _containerResolutionIndex;

    // Guards the refresh pass: several of the changes it makes raise the very
    // events that call it again.
    private bool _refreshing;

    public ExportTrimDialog(
        string inputPath,
        double start,
        double end,
        int sourceWidth,
        int sourceHeight,
        string sourceCodec,
        string suggestedOutput,
        Window owner,
        ExportCodec codec = ExportCodec.H264)
    {
        InitializeComponent();
        // A card opened after the language was chosen still has to be in it: the
        // window's own walk runs when its tree exists (2026-11-28).
        Loaded += (_, _) => UiTranslator.Apply(this);
        UiFx.FadeInWindow(this, 160);
        Owner = owner;
        InputPath = inputPath;
        Start = start;
        End = end;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        SourceCodec = sourceCodec;
        SuggestedOutput = suggestedOutput;
        _resolutionCombo = ResolutionCombo;
        _progressBar = ExportProgressBar;

        // Restore the last codec used. Setting the button raises Checked, which
        // assigns Codec through the same handler the user's click goes through.
        Codec = codec;
        switch (codec)
        {
            case ExportCodec.Hevc10:
                CodecHevcButton.IsChecked = true;
                break;
            case ExportCodec.Av1_10:
                CodecAv1Button.IsChecked = true;
                break;
            default:
                CodecH264Button.IsChecked = true;
                break;
        }

        ClipSummaryText.Text = SummaryText(start, end);
        OutputPathText.Text = suggestedOutput;
        Title = "Export clip";

        // GPU is the default: several times faster than software, and the hint
        // line below states which hardware was found (or why none was).
        EncoderGpuButton.IsChecked = true;

        // The format starts at the source's own container, so the plain
        // Original tier stays a remux with no re-encode.
        BuildFormatItems();

        // Resolution tiers: Original (lossless stream copy, declared in the
        // XAML) plus downscales strictly below the source height.
        if (sourceHeight > 1440)
            AddScale(1440);
        if (sourceHeight > 1080)
            AddScale(1080);
        if (sourceHeight > 720)
            AddScale(720);
        if (_resolutionCombo.SelectedIndex < 0)
            _resolutionCombo.SelectedIndex = 0;

        // Video is the default; the GIF switch is the deliberate way in.
        VideoFormatButton.IsChecked = true;
        Refresh();
    }

    /// <summary>Greys out everything that only describes a video encode while
    /// the audio-only box is ticked, and brings it back untouched afterwards
    /// (the regular availability pass re-derives the finer states).</summary>
    private void UpdateAudioOnlyState(bool audioOnly)
    {
        if (_resolutionCombo is not null)
            _resolutionCombo.IsEnabled = !audioOnly;
        if (EncoderCpuButton is not null)
            EncoderCpuButton.IsEnabled = !audioOnly;
        if (EncoderGpuButton is not null)
            EncoderGpuButton.IsEnabled = !audioOnly;
        if (FormatCombo is not null)
            FormatCombo.IsEnabled = !audioOnly;
        if (VideoFormatButton is not null)
            VideoFormatButton.IsEnabled = !audioOnly;
        if (GifFormatButton is not null)
            GifFormatButton.IsEnabled = !audioOnly;
        if (audioOnly)
        {
            if (CodecPanel is not null)
                CodecPanel.IsEnabled = false;
            if (FrameAccurateBox is not null)
                FrameAccurateBox.IsEnabled = false;
        }
    }

    private void AudioOnlyBox_CheckedChanged(object sender, RoutedEventArgs e)
    {
        SyncOutputExtension();
        Refresh();
    }

    /// <summary>The Video / GIF switch. A GIF is a different kind of output, not
    /// another container, so it is chosen here instead of in the Format list.
    /// The extension follows the switch (`.mp4` <-> `.gif`), and everything
    /// that only describes a video encode is re-derived by <see cref="Refresh"/>.</summary>
    private void FormatKind_Checked(object sender, RoutedEventArgs e)
    {
        SyncOutputExtension();
        Refresh();
    }

    private void CodecButton_Checked(object sender, RoutedEventArgs e)
    {
        if (CodecHevcButton?.IsChecked == true)
            Codec = ExportCodec.Hevc10;
        else if (CodecAv1Button?.IsChecked == true)
            Codec = ExportCodec.Av1_10;
        else
            Codec = ExportCodec.H264;

        Refresh();
    }

    private void EncoderButton_Checked(object sender, RoutedEventArgs e) => Refresh();

    /// <summary>One pass over everything that depends on the two selections:
    /// which formats AV1 can go into, which codecs the format can hold, the
    /// Original tier's label, whether the codec panel applies, and the encoder
    /// hint. Everything it changes can raise these same handlers, hence the
    /// re-entrancy guard.</summary>
    private void Refresh()
    {
        if (_refreshing || FormatCombo is null)
            return;

        _refreshing = true;
        try
        {
            Acceleration = EncoderCpuButton.IsChecked == true
                ? ExportAcceleration.Cpu
                : ExportAcceleration.Gpu;

            var audioOnly = AudioOnly;
            UpdateAudioOnlyState(audioOnly);
            if (audioOnly)
            {
                EncoderHintText.Text = LocalizationService.T(
                    "Audio only: the clip's audio is written as MP3 (192 kbps). No video is encoded, so the resolution, encoder, codec and format choices do not apply.");
                return;
            }

            // A GIF has its own encoder, palette and size ceiling, so the
            // encoder/codec/frame-accurate/audio-only controls are hidden and
            // the Resolution box becomes a choice of GIF widths.
            var gif = IsGif;
            ApplyFormatMode(gif);
            UpdateResolutionItems(gif);
            if (gif)
            {
                UpdateEncoderHint();
                return;
            }

            UpdateFormatAvailability();
            EnsureCodecForFormat();
            UpdateResolutionLabel();
            UpdateCodecAvailability();
            UpdateEncoderHint();
        }
        finally
        {
            _refreshing = false;
        }

        RequestGpuSupport();
    }

    /// <summary>Shows or hides the controls that only describe a video encode.
    /// The GIF preset owns the resolution, frame rate and size ceiling, so
    /// letting any of these stay visible would promise a setting that the
    /// export ignores.</summary>
    private void ApplyFormatMode(bool gif)
    {
        var visibility = gif ? Visibility.Collapsed : Visibility.Visible;
        EncoderRow.Visibility = visibility;
        CodecRow.Visibility = visibility;
        FrameAccurateBox.Visibility = visibility;
        AudioOnlyBox.Visibility = visibility;
        // The container list goes away, the Video/GIF switch stays: it is the
        // way back.
        FormatCombo.Visibility = visibility;

        // A GIF holds no audio track, so "Audio only" cannot apply to it; untick
        // it instead of leaving a hidden box that changes what Export writes.
        if (gif && AudioOnlyBox.IsChecked == true)
            AudioOnlyBox.IsChecked = false;
    }

    /// <summary>Swaps the Resolution box between the container tiers and the GIF
    /// widths, remembering the container tier so switching back and forth does
    /// not silently move the cut's scale.</summary>
    private void UpdateResolutionItems(bool gif)
    {
        if (gif == _resolutionShowsGifWidths)
            return;

        if (!gif)
        {
            _resolutionShowsGifWidths = false;
            BuildContainerResolutionItems();
            _resolutionCombo.SelectedIndex =
                Math.Clamp(_containerResolutionIndex, 0, _resolutionCombo.Items.Count - 1);
            return;
        }

        _containerResolutionIndex = Math.Max(_resolutionCombo.SelectedIndex, 0);
        SelectedScaleWidth = null;
        _resolutionShowsGifWidths = true;
        _resolutionCombo.Items.Clear();
        _resolutionCombo.Items.Add(new ComboBoxItem { Content = "640 px wide", Tag = new GifWidthChoice(640) });
        _resolutionCombo.Items.Add(new ComboBoxItem { Content = "480 px wide (default)", Tag = new GifWidthChoice(480) });
        _resolutionCombo.Items.Add(new ComboBoxItem { Content = "320 px wide (small file)", Tag = new GifWidthChoice(320) });
        _resolutionCombo.SelectedIndex = 1;
        SelectedGifWidth = ExportFormats.DefaultGifWidth;
    }

    /// <summary>The container tiers as they were built when the dialog opened:
    /// Original plus a downscale for every height the source is above.</summary>
    private void BuildContainerResolutionItems()
    {
        _resolutionCombo.Items.Clear();
        _resolutionCombo.Items.Add(new ComboBoxItem { Content = "Original (lossless stream copy)", Tag = null });
        if (SourceHeight > 1440)
            AddScale(1440);
        if (SourceHeight > 1080)
            AddScale(1080);
        if (SourceHeight > 720)
            AddScale(720);
    }

    /// <summary>Fills the Format box, selecting the source's own container.
    /// Anything else (an .ts or .m2ts source, say) starts on MKV, which holds
    /// every codec the exporter writes.</summary>
    private void BuildFormatItems()
    {
        var wanted = ExportFormats.DefaultForSource(InputPath);
        ComboBoxItem? selected = null;
        foreach (var format in ExportFormats.All)
        {
            var item = new ComboBoxItem
            {
                Content = ExportFormats.DisplayName(format),
                Tag = format,
            };
            FormatCombo.Items.Add(item);
            if (format == wanted)
                selected = item;
        }

        FormatCombo.SelectedItem = selected ?? FormatCombo.Items[0];
    }

    /// <summary>CPU encoding writes AV1, and AV1 cannot be stored in MOV or
    /// AVI, so those two are disabled in CPU mode - and the selection moves to
    /// MKV if it was already sitting on one of them.</summary>
    private void UpdateFormatAvailability()
    {
        var cpu = Acceleration == ExportAcceleration.Cpu;
        foreach (var item in FormatCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is not ExportFormat format)
                continue;
            var usable = !cpu || ExportFormats.Supports(format, ExportCodec.Av1_10);
            item.IsEnabled = usable;
            item.ToolTip = usable
                ? null
                : "AV1 (what CPU encoding writes) cannot be stored in this container.";
        }

        if (cpu && !ExportFormats.Supports(Format, ExportCodec.Av1_10))
            SelectFormat(ExportFormat.Mkv);
    }

    private void SelectFormat(ExportFormat format)
    {
        foreach (var item in FormatCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is ExportFormat candidate && candidate == format)
            {
                FormatCombo.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>Keeps codec and container compatible: CPU fixes the codec to
    /// AV1, and a format that cannot hold the selected codec moves to one it
    /// can (WebM to AV1, AVI to H.264) instead of writing a file ffmpeg would
    /// refuse.</summary>
    private void EnsureCodecForFormat()
    {
        var format = Format;

        if (Acceleration == ExportAcceleration.Cpu)
        {
            CodecAv1Button.IsChecked = true;
            Codec = ExportCodec.Av1_10;
        }
        else if (!ExportFormats.Supports(format, Codec))
        {
            switch (ExportFormats.DefaultCodec(format))
            {
                case ExportCodec.H264:
                    CodecH264Button.IsChecked = true;
                    break;
                case ExportCodec.Hevc10:
                    CodecHevcButton.IsChecked = true;
                    break;
                default:
                    CodecAv1Button.IsChecked = true;
                    break;
            }
        }

        CodecH264Button.IsEnabled = ExportFormats.Supports(format, ExportCodec.H264);
        CodecHevcButton.IsEnabled = ExportFormats.Supports(format, ExportCodec.Hevc10);
        CodecAv1Button.IsEnabled = ExportFormats.Supports(format, ExportCodec.Av1_10);
    }

    /// <summary>States whether the Original tier is really a remux, or whether
    /// the container forces a re-encode because it cannot hold the source
    /// codec.</summary>
    private void UpdateResolutionLabel()
    {
        if (_resolutionCombo.Items.Count == 0 || _resolutionCombo.Items[0] is not ComboBoxItem first)
            return;

        if (!CanStreamCopy)
        {
            // A stream has no file to remux, so the tier means "the source's own
            // size" rather than "untouched": saying stream copy here would promise
            // a copy ffmpeg cannot make.
            first.Content = MediaFormats.IsNetworkUrl(InputPath)
                ? "Original (re-encode - a network stream is re-encoded)"
                : $"Original (re-encode - {ExportFormats.ShortName(Format)} cannot hold {SourceCodecLabel()})";
            return;
        }

        first.Content = "Original (lossless stream copy)";
    }

    /// <summary>Whether the current selection could leave the video untouched.
    /// A network source never can, whatever its container or codec, because
    /// there is no file to remux - see <see cref="VideoTrimService.CanStreamCopy"/>.</summary>
    private bool CanStreamCopy => VideoTrimService.CanStreamCopy(InputPath, Format, SourceCodec);

    private string SourceCodecLabel()
    {
        var name = ExportFormats.NormalizeSourceCodec(SourceCodec);
        return name.Length == 0 ? "the source codec" : name.ToUpperInvariant();
    }

    /// <summary>The codec only applies when the clip is actually re-encoded, and
    /// it is chosen for the user in CPU mode (SVT-AV1).</summary>
    private void UpdateCodecAvailability()
    {
        if (CodecPanel is null)
            return;

        var copyable = CanStreamCopy;
        var reencodes = SelectedScaleWidth is not null ||
                        FrameAccurateBox.IsChecked == true ||
                        !copyable;
        var choose = reencodes && Acceleration == ExportAcceleration.Gpu;
        CodecPanel.IsEnabled = choose;
        CodecPanel.ToolTip = choose
            ? null
            : reencodes
                ? "CPU (Pixel-Exact) always writes SVT-AV1, so the codec is fixed."
                : "Original (lossless stream copy) keeps the source codec, so there is nothing to choose here.";

        // Frame-accurate only matters when the cut can otherwise be a stream
        // copy: a re-encode already cuts on exact frames.
        FrameAccurateBox.IsEnabled = SelectedScaleWidth is null && copyable;
    }

    /// <summary>The one-line explanation under the encoder buttons: what was
    /// found, or - when there is no hardware encoder for this codec - exactly
    /// why, per vendor.</summary>
    private void UpdateEncoderHint()
    {
        if (EncoderHintText is null)
            return;

        if (IsGif)
        {
            var gifWidth = SelectedGifWidth ?? ExportFormats.DefaultGifWidth;
            EncoderHintText.Text = LocalizationService.Format(
                "GIF: {0} px wide, 20 fps, 256-colour palette, loops forever, no audio. " +
                "The file is kept under 10 MB so it uploads as-is, and a clip too long for that steps down in frame " +
                "rate and width rather than failing.",
                gifWidth);
            return;
        }

        if (Acceleration == ExportAcceleration.Cpu)
        {
            EncoderHintText.Text =
                LocalizationService.T("Software SVT-AV1: exact frame size, several times slower than the GPU.");
            return;
        }

        if (!_gpuSupport.TryGetValue(Codec, out var support))
        {
            EncoderHintText.Text = LocalizationService.Format(
                "Checking for a hardware {0} encoder…", ExportFormats.CodecName(Codec));
            return;
        }

        EncoderHintText.Text = support.Available
            ? LocalizationService.Format(
                "Hardware encoder: {0}. Much faster; a hardware encoder can round the frame size by a few rows.",
                support.Label)
            : LocalizationService.Format(
                "{0} The export falls back to the software encoder, which is slower.", support.Reason);
    }

    /// <summary>Starts the hardware probe for the current codec if it has not
    /// run yet. The probe is a single-frame encode per vendor, cached for the
    /// process, so switching codecs or reopening the dialog costs nothing.</summary>
    private void RequestGpuSupport()
    {
        if (_gpuSupport.ContainsKey(Codec))
        {
            UpdateEncoderHint();
            return;
        }

        _ = LoadGpuSupportAsync(Codec);
    }

    private async Task LoadGpuSupportAsync(ExportCodec codec)
    {
        VideoTrimService.GpuSupport support;
        try
        {
            support = await VideoTrimService.DetectGpuAsync(codec);
        }
        catch (Exception ex)
        {
            support = new VideoTrimService.GpuSupport(false, string.Empty,
                "The hardware encoder check failed (" + ex.Message + ").");
        }

        _gpuSupport[codec] = support;
        if (codec != Codec)
            return;

        // The probe runs on a worker; on the UI thread the continuation usually
        // resumes there, but the dialog can also be built before a dispatcher
        // context exists (a headless probe does exactly that), so marshal
        // explicitly rather than updating a TextBlock off-thread.
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(UpdateEncoderHint));
            return;
        }

        UpdateEncoderHint();
    }

    private bool _isBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            _isBusy = value;
            if (ExportButton is not null)
                ExportButton.IsEnabled = !value;
            if (CloseButton is not null)
                CloseButton.Content = value ? "Cancel" : "Close";
        }
    }

    public event EventHandler? CancelRequested;

    /// <summary>Refreshes the displayed clip range after a mark is nudged, a
    /// border dragged, or the end re-marked while the dialog is open.</summary>
    public void UpdateMarks(double start, double end)
    {
        Start = start;
        End = end;
        ClipSummaryText.Text = SummaryText(start, end);
    }

    public void UpdateProgress(double value, bool indeterminate)
    {
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.IsIndeterminate = indeterminate;
        if (!indeterminate)
            _progressBar.Value = Math.Clamp(value, 0, 1);
    }

    /// <summary>Published to the owner so the dialog itself reports what it is
    /// doing: "preparing" while the encoder probe runs, percentages during the
    /// export, and a final success or failure line.</summary>
    public void SetStatus(string text, bool isError = false)
    {
        ExportStatusText.Text = text;
        ExportStatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "TextMutedBrush");
        ExportStatusText.Visibility = Visibility.Visible;
    }

    public void FinishExport(string message)
    {
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.IsIndeterminate = false;
        _progressBar.Value = 1;
        SetStatus(message);
    }

    public void FailExport(string message)
    {
        _progressBar.Visibility = Visibility.Collapsed;
        SetStatus(message, isError: true);
    }

    private static string SummaryText(double start, double end)
        => $"Clip: {FormatSeconds(start)} → {FormatSeconds(end)} "
           + $"(duration {FormatDuration(Math.Max(end - start, 0.0))})";

    /// <summary>A clip length. Short clips keep a decimal, because `0:02` for a
    /// 2.9 s clip and `0:00` for a 0.4 s one both read as the wrong clip.</summary>
    private static string FormatDuration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;
        return seconds < 10 ? $"{seconds:0.0} s" : FormatSeconds(seconds);
    }

    private static string FormatSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }

    private void AddScale(int height)
    {
        _resolutionCombo.Items.Add(new ComboBoxItem
        {
            Content = $"Downscale to {height}p",
            Tag = height,
        });
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var audioOnly = AudioOnly;
        var gif = IsGif;
        var dlg = new SaveFileDialog
        {
            Title = audioOnly ? "Save extracted audio" : gif ? "Save animated GIF" : "Save trimmed clip",
            FileName = Path.GetFileName(OutputPathText.Text),
            InitialDirectory = Path.GetDirectoryName(OutputPathText.Text) ?? string.Empty,
            DefaultExt = audioOnly ? "mp3" : gif ? "gif" : ExportFormats.Extension(Format).TrimStart('.'),
            AddExtension = true,
            Filter = audioOnly
                ? "MP3 audio|*.mp3|All files|*.*"
                : gif
                    ? "Animated GIF|*.gif|All files|*.*"
                    : $"{ExportFormats.DisplayName(Format)}|*{ExportFormats.Extension(Format)}|All files|*.*",
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        OutputPathText.Text = dlg.FileName;

        // An MP3 export always writes .mp3, whatever extension the user typed.
        if (audioOnly)
        {
            SyncOutputExtension();
            return;
        }

        // The saved file's extension is the container: follow it when this
        // dialog offers it, otherwise keep the Format choice and restore its
        // extension (the two can never disagree).
        var chosen = ExportFormats.FromExtension(Path.GetExtension(dlg.FileName));

        // A .gif name is a request for a GIF, so flip the switch rather than
        // silently rewriting the name to a video extension.
        if (chosen == ExportFormat.Gif)
        {
            GifFormatButton.IsChecked = true;
            SyncOutputExtension();
            return;
        }

        var offered = chosen is ExportFormat candidate &&
                      FormatCombo.Items.OfType<ComboBoxItem>()
                          .Any(i => i.Tag is ExportFormat f && f == candidate && i.IsEnabled);
        if (chosen is ExportFormat format && offered)
            SelectFormat(format);
        else
            SyncOutputExtension();
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
            return;

        if (string.IsNullOrWhiteSpace(OutputPathText.Text))
        {
            MessageBox.Show(this, "Choose an output file first.", "Export clip",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // A checkbox ticked after the path was typed still has to win: an MP3
        // export must not be written into a .mkv name.
        SyncOutputExtension();

        IsBusy = true;
        _progressBar.Value = 0;
        _progressBar.IsIndeterminate = true;
        _progressBar.Visibility = Visibility.Visible;
        SetStatus(AudioOnly
            ? "Preparing ffmpeg… (MP3 audio only)"
            : IsGif
                ? "Preparing ffmpeg… (GIF; the first pass measures the file size)"
                : Acceleration == ExportAcceleration.Cpu
                    ? "Preparing ffmpeg… (SVT-AV1 software encoding)"
                    : "Preparing ffmpeg… (the first export also probes the hardware encoder)");
        ExportRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFolderRequested?.Invoke(this, EventArgs.Empty);
        var full = OutputPathText.Text;
        try
        {
            full = Path.GetFullPath(full);
        }
        catch
        {
            return;
        }

        // Select the clip itself when it exists, so the folder opens with the
        // exported file highlighted instead of merely showing its directory.
        // Opening the directory is the fallback for a path that has not been
        // written yet (or a file that was moved).
        try
        {
            if (File.Exists(full))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
                return;
            }

            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir))
                return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { /* best effort */ }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        Close();
    }

    private void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncOutputExtension();
        Refresh();
    }

    private void ResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_resolutionCombo.SelectedItem is not ComboBoxItem item)
            return;
        switch (item.Tag)
        {
            case int height:
                SelectedScaleWidth = height;
                break;
            case GifWidthChoice choice:
                SelectedGifWidth = choice.Width;
                SelectedScaleWidth = null;
                break;
            default:
                SelectedScaleWidth = null;
                break;
        }
        Refresh();
    }

    private void FrameAccurateBox_CheckedChanged(object sender, RoutedEventArgs e) => Refresh();

    /// <summary>Keeps the output file name on the chosen container. The Format
    /// box is the authority on the file type, so the extension follows it while
    /// the name and folder the user picked stay put.</summary>
    private void SyncOutputExtension()
    {
        var path = OutputPathText.Text;
        if (string.IsNullOrWhiteSpace(path))
            return;

        var extension = AudioOnly ? ".mp3" : IsGif ? ".gif" : ExportFormats.Extension(Format);
        if (string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            OutputPathText.Text = Path.ChangeExtension(path, extension);
        }
        catch
        {
            // An invalid path is the user's to fix; leave the text alone.
        }
    }

    /// <summary>Closing the window while an export is running stops the
    /// export first - the encoder must not outlive the dialog that owns it.
    /// The owner exits Trim Mode from <see cref="Window.Closed"/>.</summary>
    /// <summary>
    /// Windows' own title bar, painted from the theme: this window keeps the
    /// native one, and the OS drew it white with black caption text over a dark
    /// player (2026-11-28). Applied here rather than in the constructor, because
    /// a window has no handle until its source is initialized and the DWM
    /// attributes would be written to nothing.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowTitleBar.Attach(this);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (IsBusy)
            CancelRequested?.Invoke(this, EventArgs.Empty);
        base.OnClosing(e);
    }

    /// <summary>Keeps the trim keys usable while the dialog owns the focus:
    /// `,` / `.` nudge the marks, `C` closes the window (which leaves Trim
    /// Mode), and `Esc` closes it as well.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Keys typed into the path box stay text; only the marking keys are
        // intercepted when focus is elsewhere in the dialog.
        if (e.OriginalSource is not TextBox)
        {
            switch (e.Key)
            {
                case Key.OemComma:
                    e.Handled = true;
                    NudgeRequested?.Invoke(true);
                    return;
                case Key.OemPeriod:
                    e.Handled = true;
                    NudgeRequested?.Invoke(false);
                    return;
                case Key.C when e.KeyboardDevice.Modifiers == ModifierKeys.None:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        Close();
                    return;
            }
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        base.OnPreviewKeyDown(e);
    }
}
