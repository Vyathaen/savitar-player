using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SavitarPlayer.Controls;

namespace SavitarPlayer;

/// <summary>
/// The sidebar tree (video, audio, information).
///
/// It owns nothing but its own controls. Every interaction the XAML wires here
/// is re-raised as an event, because the behaviour behind it (mpv, settings,
/// shaders, frame generation) belongs to <see cref="MainWindow"/>. The window
/// builds this view the first time the sidebar is shown and subscribes to the
/// events once, in <c>MainWindow.CreateSidebar</c>; the handlers pass the
/// original sender through so a row of mode buttons still knows which one was
/// clicked.
///
/// Building it late is the point of the split: the tree is about 690 lines of
/// XAML and used to be parsed by the window's own InitializeComponent, before
/// the shell could appear.
/// </summary>
public partial class SidebarView : UserControl
{
    /// <summary>
    /// The flyout's column width in DIPs - the only place it is written.
    ///
    /// <see cref="Root"/> takes it from here, and the window derives both the
    /// opaque backdrop behind the flyout and the picture's left inset from it
    /// (<c>MainWindow.ApplySidebarColumn</c>), so the column the backdrop paints
    /// and the column the flyout occupies are the same number at any DPI. Before
    /// 0.60.36 the same 320 was written in three files.
    /// </summary>
    public const double ColumnWidth = 320;

    /// <summary>The selected tab's fill and the two label colours, written by
    /// <see cref="UiFx.Select"/> so the pair crossfades instead of switching
    /// (0.60.57).</summary>
    // Read from the palette each time the pair is painted: the selected fill is
    // a local value written by UiFx.Select, so a theme change repaints it here
    // rather than through the template.
    private static Color TabFill => SavitarPlayer.Services.ThemeService.Color("tabFill");
    private static Color TabEdge => SavitarPlayer.Services.ThemeService.Color("accent");
    // White, not gold: this is the tab's label (0.60.58).
    private static Color TabOnText => Colors.White;
    private static Color TabOffText => SavitarPlayer.Services.ThemeService.Color("textDim");

    private bool _audioTab;

    public SidebarView()
    {
        InitializeComponent();
        Root.Width = ColumnWidth;

        // The pair has to be painted before anything chooses a tab: the selected
        // look used to come from a Tag that the XAML set, and with that gone a
        // freshly built sidebar showed two plain labels (0.60.58).
        Loaded += (_, _) =>
        {
            SavitarPlayer.Services.ThemeService.Changed -= OnThemeChanged;
            SavitarPlayer.Services.ThemeService.Changed += OnThemeChanged;
            TourRingGlow.Color = SavitarPlayer.Services.ThemeService.Color("accent");
            SelectTab(_audioTab);
        };
        Unloaded += (_, _) => SavitarPlayer.Services.ThemeService.Changed -= OnThemeChanged;
    }

    public event RoutedEventHandler? OpenFileRequested;
    public event RoutedEventHandler? TabSelected;
    public event RoutedEventHandler? CloseRequested;
    public event RoutedEventHandler? HistoryToggled;
    public event RoutedEventHandler? UpscaleToggled;
    public event RoutedPropertyChangedEventHandler<double>? SharpnessChanged;
    public event RoutedEventHandler? FrameGenModeRequested;
    public event RoutedEventHandler? ComputePackRequested;

    public event RoutedEventHandler? FrameEngineRequested;
    public event RoutedEventHandler? SvpFlowPathRequested;
    public event RoutedPropertyChangedEventHandler<double>? TuningScaleChanged;
    public event DragCompletedEventHandler? TuningScaleCommitted;
    public event RoutedEventHandler? TuningRateRequested;
    public event SelectionChangedEventHandler? HdrModeChanged;
    public event SelectionChangedEventHandler? HdrDisplayChanged;
    public event RoutedEventHandler? HdrCalibrateRequested;
    public event RoutedEventHandler? DebandToggled;
    public event RoutedEventHandler? LowPowerToggled;
    public event RoutedEventHandler? AudioOutputToggled;
    public event RoutedEventHandler? AudioDeviceChanged;
    public event RoutedEventHandler? AudioProcessingToggled;
    public event SelectionChangedEventHandler? AudioTrackChanged;
    public event SelectionChangedEventHandler? EqTargetChanged;
    public event SelectionChangedEventHandler? EqPresetChanged;
    public event RoutedPropertyChangedEventHandler<double>? AudioDelayChanged;
    public event RoutedEventHandler? AudioDelayResetRequested;
    public event RoutedEventHandler? EqResetRequested;

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        // The tour ring's glow is a Color, not a brush, so it is the one paint
        // here that the palette cannot reach by itself.
        TourRingGlow.Color = SavitarPlayer.Services.ThemeService.Color("accent");
        SelectTab(_audioTab);
    }

    /// <summary>Repaints the tab pair after the palette changed; the rest of the
    /// flyout looks its brushes up dynamically and has already followed.</summary>
    public void RefreshThemePaint() => SelectTab(_audioTab);

    /// <summary>Shows one of the two lists. Snaps, never fades: the lists are one
    /// layer, so a fade can only start from an empty column and reads as a flash
    /// (0.60.43). The window's tab handler and the tour both come through here.
    /// </summary>
    public void SelectTab(bool audio)
    {
        var changed = audio != _audioTab;
        _audioTab = audio;
        VideoScroll.Visibility = audio ? Visibility.Collapsed : Visibility.Visible;
        AudioScroll.Visibility = audio ? Visibility.Visible : Visibility.Collapsed;

        // The first tab drawn takes its colours rather than animating into them:
        // a crossfade on a populated view would be the tour or a reopen playing a
        // selection nobody just made.
        var animate = changed && VideoTabButton.IsLoaded;
        UiFx.Select(VideoTabButton, !audio, animate, TabFill, TabOnText, TabOffText, TabEdge);
        UiFx.Select(AudioTabButton, audio, animate, TabFill, TabOnText, TabOffText, TabEdge);
    }

    /// <summary>
    /// True once the list a tour stop is about to scroll has been laid out. A
    /// Collapsed <see cref="ScrollViewer"/> has no viewport, so a scroll issued
    /// before this has nowhere to go and is silently dropped (0.60.54).
    /// </summary>
    public bool IsTabListed(bool audio)
    {
        var list = audio ? AudioScroll : VideoScroll;
        return list.Visibility == Visibility.Visible && list.ActualHeight > 1;
    }

    /// <summary>
    /// True when a card sits inside its list's viewport - all of it, or flush to
    /// the top edge when the card is taller than the list.
    ///
    /// The tour waits on this instead of a delay: a card that is still being
    /// scrolled has not arrived, and a ring placed on where it used to be is the
    /// one thing a slow first build would otherwise get wrong. Both numbers come
    /// from the same visual tree, so it needs no screen conversion and no DPI
    /// arithmetic (0.60.54).
    /// </summary>
    public bool IsTourCardInViewport(FrameworkElement card)
    {
        if (!card.IsVisible || card.ActualWidth < 1 || card.ActualHeight < 1)
            return false;

        var list = AudioScroll.IsAncestorOf(card) ? AudioScroll : VideoScroll;
        if (list.Visibility != Visibility.Visible || list.ActualHeight < 1)
            return false;

        try
        {
            var rect = card
                .TransformToVisual(list)
                .TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            var bottom = list.ViewportHeight > 1 ? list.ViewportHeight : list.ActualHeight;

            // A card taller than the list cannot fit; the tour rings its top.
            if (rect.Height > bottom)
                return rect.Top >= -1 && rect.Top < bottom;

            return rect.Top >= -1 && rect.Bottom <= bottom + 1;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The card a tour stop points at, by the stop's key.</summary>
    public FrameworkElement? TourTarget(string key) => key switch
    {
        "enhancement" => UpscaleCard,
        "frame-generation" => FrameGenCard,
        "hdr" => HdrCard,
        "deband" => DebandCard,
        "low-power" => LowPowerCard,
        "audio-sync" => AudioSyncCard,
        "night-mode" => NightModeCard,
        "dialogue" => DialogueBoostCard,
        "level" => AudioLevelCard,
        "output" => OutputCard,
        "spatializer" => SpatializerCard,
        "processing" => AudioProcessingPanel,
        _ => null
    };

    /// <summary>
    /// Rings a card for the tour. The flyout is a popup's own window, so the tour
    /// layer in the player cannot draw over it; this canvas is inside that window,
    /// which is the one place the ring can land on a card (0.60.52).
    /// </summary>
    public void ShowTourRing(FrameworkElement target)
    {
        try
        {
            var rect = target
                .TransformToVisual(TourLayer)
                .TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            TourRing.Width = Math.Max(18, rect.Width + 14);
            TourRing.Height = Math.Max(18, rect.Height + 14);
            Canvas.SetLeft(TourRing, rect.Left - 7);
            Canvas.SetTop(TourRing, rect.Top - 7);
            TourRing.Visibility = Visibility.Visible;

            // The card is the highlight, so the card is what blinks. The tour's
            // pulse cannot reach this window (the panel is a window of its own),
            // and pulsing the player-side callout instead left the ringed card
            // still while something else flashed (2026-11-26).
            //
            // Started in the layout pass that draws the ring, not here: the panel
            // is still opening at this point, and a pulse that ran behind the
            // opening animation was over before the card was ever on screen
            // (measured: the ring first shows 480 ms into the stop, 2026-11-26).
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(() => UiFx.Flash(TourRing, times: 2, milliseconds: 340)));
        }
        catch (InvalidOperationException)
        {
            TourRing.Visibility = Visibility.Collapsed;
        }
    }

    public void ClearTourRing()
    {
        // The pulse may still be running when the next stop restores the panel;
        // a hidden ring must not carry a half-faded opacity into the next card.
        TourRing.BeginAnimation(UIElement.OpacityProperty, null);
        TourRing.Opacity = 1;
        TourRing.Visibility = Visibility.Collapsed;
    }

    private void OpenFileButton_Click(object sender, RoutedEventArgs e)
        => OpenFileRequested?.Invoke(sender, e);

    private void SidebarTab_Click(object sender, RoutedEventArgs e)
        => TabSelected?.Invoke(sender, e);

    private void SidebarCloseButton_Click(object sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(sender, e);

    private void HistoryToggle_Changed(object sender, RoutedEventArgs e)
        => HistoryToggled?.Invoke(sender, e);

    private void UpscaleToggle_Changed(object sender, RoutedEventArgs e)
        => UpscaleToggled?.Invoke(sender, e);

    private void SharpnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => SharpnessChanged?.Invoke(sender, e);

    private void FrameGenMode_Click(object sender, RoutedEventArgs e)
        => FrameGenModeRequested?.Invoke(sender, e);

    private void FrameEngine_Click(object sender, RoutedEventArgs e)
        => FrameEngineRequested?.Invoke(sender, e);

    private void ComputePack_Click(object sender, RoutedEventArgs e)
        => ComputePackRequested?.Invoke(sender, e);

    private void SvpFlowPath_Click(object sender, RoutedEventArgs e)
        => SvpFlowPathRequested?.Invoke(sender, e);

    private void TuningScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => TuningScaleChanged?.Invoke(sender, e);

    private void TuningScaleSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        => TuningScaleCommitted?.Invoke(sender, e);

    private void TuningRate_Click(object sender, RoutedEventArgs e)
        => TuningRateRequested?.Invoke(sender, e);

    private void HdrModeCombo_Changed(object sender, SelectionChangedEventArgs e)
        => HdrModeChanged?.Invoke(sender, e);

    private void HdrDisplayCombo_Changed(object sender, SelectionChangedEventArgs e)
        => HdrDisplayChanged?.Invoke(sender, e);

    private void HdrCalibrateButton_Click(object sender, RoutedEventArgs e)
        => HdrCalibrateRequested?.Invoke(sender, e);

    private void DebandToggle_Changed(object sender, RoutedEventArgs e)
        => DebandToggled?.Invoke(sender, e);

    private void LowPowerToggle_Changed(object sender, RoutedEventArgs e)
        => LowPowerToggled?.Invoke(sender, e);

    private void AudioOutputToggle_Changed(object sender, RoutedEventArgs e)
        => AudioOutputToggled?.Invoke(sender, e);

    private void AudioDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => AudioDeviceChanged?.Invoke(sender, e);

    private void AudioProcessingToggle_Changed(object sender, RoutedEventArgs e)
        => AudioProcessingToggled?.Invoke(sender, e);

    private void AudioTrackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => AudioTrackChanged?.Invoke(sender, e);

    private void EqTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => EqTargetChanged?.Invoke(sender, e);

    private void EqPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => EqPresetChanged?.Invoke(sender, e);

    private void AudioDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => AudioDelayChanged?.Invoke(sender, e);

    private void AudioDelayReset_Click(object sender, RoutedEventArgs e)
        => AudioDelayResetRequested?.Invoke(sender, e);

    private void EqReset_Click(object sender, RoutedEventArgs e)
        => EqResetRequested?.Invoke(sender, e);
}
