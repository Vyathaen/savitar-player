using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SavitarPlayer.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The Manual pair on a card big enough to read a ramp from, so a peak and a
/// floor are picked while looking at a reference instead of hunting a bright or
/// dark scene in a film. Both sliders are continuous and both have a box that
/// takes a typed value; every change is reported as it happens, so the picture
/// behind the card is the thing being judged.
/// </summary>
public partial class DisplayCalibrationWindow : Window
{
    private const double MinPeak = DisplayHdrService.MinPeakNits;
    private const double MaxPeak = DisplayHdrService.MaxPeakNits;
    private const double MinBlack = 0.0001;
    private const double MaxBlack = 100;

    /// <summary>Slider units reserved at the dark end for a floor of zero: an
    /// infinite contrast is not a number on a logarithmic scale, so it gets its
    /// own end of the travel rather than being a pixel nobody can hit.</summary>
    private const double InfiniteBand = 25;

    /// <summary>Absolute shadow steps on the lower ramp: the near-black range a
    /// floor actually governs.</summary>
    private static readonly double[] ShadowSteps =
        { 0.05, 0.1, 0.2, 0.5, 1, 2, 4, 8 };

    private static readonly double[] PeakSteps = { 0.1, 0.2, 0.3, 0.45, 0.6, 0.75, 0.9, 1.0 };

    private readonly List<(Button Chip, HdrDisplayProfile Tier)> _presets = new();

    /// <summary>The infinite-contrast chip: OLED's capability, which used to be a
    /// row of the capability list and is now a floor of zero here (0.60.75).</summary>
    private Button? _oledChip;

    /// <summary>The chip that fills in the most compressed pair the sliders allow.</summary>
    private Button? _compressedChip;

    private readonly Border[] _shadowSwatches = new Border[ShadowSteps.Length];
    private readonly TextBlock[] _shadowLabels = new TextBlock[ShadowSteps.Length];
    private readonly Border[] _peakSwatches = new Border[PeakSteps.Length];
    private readonly TextBlock[] _peakLabels = new TextBlock[PeakSteps.Length];
    private readonly DispatcherTimer _commit;

    /// <summary>The tallest the ramp card is allowed to grow, and its height when
    /// the work area is generous - the shape this card had before it had to fit a
    /// laptop screen.</summary>
    private const double MaxRampHeight = 620;

    /// <summary>Guards the slider &lt;-&gt; box round trip, so setting a control's
    /// value from a commit does not re-commit it.</summary>
    private bool _syncing;

    /// <summary>False until the whole tree exists. XAML coerces the peak
    /// slider from 0 to its 100 minimum while the window is still loading,
    /// which raises ValueChanged before the black controls have been created;
    /// the handler must wait for the constructor to finish, not touch them.
    /// </summary>
    private bool _initialized;

    public DisplayCalibrationWindow(int peakNits, double blackNits)
    {
        InitializeComponent();
        // A 4 % grow over 200 ms, not the launch fade's 1.5 %: the card paints its
        // own background, so the opacity ramp lands on a brush of the same colour
        // and the scale is the part that is seen (0.60.76).
        UiFx.FadeInWindow(this, 200, 0.96, 18);

        PeakNits = Math.Clamp(peakNits < 100 ? 100 : peakNits, (int)MinPeak, (int)MaxPeak);
        // The floor is kept below the peak here as well, so the sliders and the
        // resolver cannot disagree about a stored pair the window then shows.
        // Zero is kept as zero: it is infinite contrast, not a missing value.
        BlackNits = NormalizeBlack(Math.Min(blackNits, BlackCeiling));

        // A drag changes the value every few pixels; the picture is re-applied
        // on a short timer instead of on every value, so a sweep is smooth
        // rather than one mpv property write per pixel.
        _commit = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _commit.Tick += (_, _) =>
        {
            _commit.Stop();
            ValuesChanged?.Invoke(PeakNits, BlackNits);
        };

        BuildRamps();
        BuildPresets();
        SyncControls();
        Loaded += (_, _) =>
        {
            FitRamps();
            // Its labels and its sentences follow the interface language, walked
            // once the card's tree exists (2026-11-28). The walk lengthens the
            // sentences - German's intro takes two lines where English's takes one
            // - so the ramps are fitted again afterwards, or the last line of the
            // wider languages hangs below the fold with the ramp 100 px too tall
            // (2026-12-01).
            UiTranslator.Apply(this);
            FitRamps();
        };
        SizeChanged += (_, _) => FitRamps();
        LocalizationService.Changed += OnLanguageChanged;
        Closed += (_, _) =>
        {
            LocalizationService.Changed -= OnLanguageChanged;
            _commit.Stop();
            ValuesChanged?.Invoke(PeakNits, BlackNits);
        };
        _initialized = true;
    }

    /// <summary>
    /// Sizes the card to the work area of the monitor the player is on, before it
    /// is first shown, so "Done" cannot be placed below the bottom of the screen it
    /// opens on - a 1080p display at 125 % leaves 832 DIP against a 908 DIP card,
    /// and a single 4K primary's work area says nothing about that second screen.
    /// The ramps then give way to whatever is left.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var owner = Owner;
        var ownerHandle = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;

        var scaleX = 1.0;
        var scaleY = 1.0;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            scaleX = target.TransformToDevice.M11;
            scaleY = target.TransformToDevice.M22;
        }

        var primary = SystemParameters.WorkArea;
        var area = CalibrationFit.ForWindow(
            ownerHandle, scaleX, scaleY,
            new CalibrationFit.WorkArea(primary.Left, primary.Top, primary.Width, primary.Height));

        var (width, height) = CalibrationFit.Size(Width, Height, area.Width, area.Height);
        var (left, top) = CalibrationFit.Position(
            width, height,
            area.Left, area.Top, area.Width, area.Height,
            owner?.Left ?? area.Left, owner?.Top ?? area.Top,
            owner?.ActualWidth ?? width, owner?.ActualHeight ?? height);

        AppLog.Write(
            $"calibration fit: monitor work area {area.Left:F0},{area.Top:F0} {area.Width:F0}x{area.Height:F0} DIP " +
            $"(scale {scaleX:0.##}, owner hwnd {ownerHandle}, primary {primary.Width:F0}x{primary.Height:F0}) " +
            $"-> card {width:F0}x{height:F0} at {left:F0},{top:F0}");

        Width = width;
        Height = height;
        Left = left;
        Top = top;
    }

    /// <summary>
    /// The ramps take what the body leaves between a readable floor and the height
    /// this card had before it had to fit a laptop: below the floor the body scrolls
    /// instead, and the footer never moves.
    /// </summary>
    private void FitRamps()
    {
        if (!IsLoaded || _fittingRamps || RampCard is null || BodyContent is null ||
            BodyScroll is null)
            return;

        _fittingRamps = true;
        try
        {
            FitRampsCore();
        }
        finally
        {
            _fittingRamps = false;
        }
    }

    /// <summary>Guards the layout pass the fit itself causes.</summary>
    private bool _fittingRamps;

    /// <summary>Whether the headroom line is on screen, so the ramps are refitted
    /// only when it appears or disappears rather than on every slider move.</summary>
    private bool _headroomShown;

    /// <summary>
    /// A language switch while the card is open rewrites every sentence, so the
    /// card is translated and then fitted again - the ramps are what gives way.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLanguageChanged(sender, e));
            return;
        }

        UiTranslator.Apply(this);
        FitRamps();
    }

    private void FitRampsCore()
    {

        // Summed from the siblings rather than "content minus ramps": the scroll
        // viewer stretches its content to the viewport, so the subtraction always
        // returned the viewport and pinned the ramps at their floor.
        var rest = 0.0;
        foreach (var child in BodyContent.Children)
        {
            if (ReferenceEquals(child, RampCard) || child is not FrameworkElement element)
                continue;

            rest += element.ActualHeight + element.Margin.Top + element.Margin.Bottom;
        }

        var room = BodyScroll.ActualHeight - rest - 2;
        RampCard.Height = Math.Clamp(room, CalibrationFit.MinRampCard, MaxRampHeight);

        // The estimate is a couple of pixels out (the scroll viewer's own chrome),
        // and a sentence applied a moment ago may still be waiting on a layout pass,
        // so the siblings are summed again and the extent read back until the body
        // stops scrolling or the ramps reach their floor. One correction was enough
        // while the sentences never changed after the fit; it is not enough once
        // they are translated afterwards (2026-12-01).
        for (var pass = 0; pass < 3; pass++)
        {
            UpdateLayout();
            var overhang = BodyScroll.ExtentHeight - BodyScroll.ViewportHeight;
            if (overhang <= 0.5 || RampCard.Height <= CalibrationFit.MinRampCard + 0.5)
                break;

            RampCard.Height = Math.Max(CalibrationFit.MinRampCard,
                RampCard.Height - overhang - 1);
        }
    }

    public int PeakNits { get; private set; }

    public double BlackNits { get; private set; }

    /// <summary>Raised with the pair to apply, at most every 90 ms while a
    /// slider moves and once more when the window closes.</summary>
    public event Action<int, double>? ValuesChanged;

    /// <summary>The floor has to stay below the peak for the pair to mean
    /// anything, so the slider's own ceiling follows the peak.</summary>
    private double BlackCeiling => Math.Min(MaxBlack, PeakNits * 0.5);

    private void BuildRamps()
    {
        for (var i = 0; i < ShadowSteps.Length; i++)
            BuildPatch(ShadowRamp, i, out _shadowSwatches[i], out _shadowLabels[i]);
        for (var i = 0; i < PeakSteps.Length; i++)
            BuildPatch(PeakRamp, i, out _peakSwatches[i], out _peakLabels[i]);
    }

    /// <summary>
    /// The DisplayHDR rows as chips. They used to be nine entries in the
    /// capability box beside Auto; a row is only a pair of numbers, so it belongs
    /// here, where a pair is filled in and then adjusted (0.60.75).
    /// </summary>
    private void BuildPresets()
    {
        var style = (Style)FindResource("PresetButtonStyle");
        foreach (var tier in HdrTiers.All)
        {
            var (peak, black) = DisplayHdrService.TierPair(tier);
            var chip = new Button
            {
                Style = style,
                Content = HdrTiers.Label(tier),
                Tag = tier,
                ToolTip =
                    $"{HdrTiers.Name(tier)}: {peak:0} nit peak, {black:0.####} nit black" +
                    " · the VESA certification minimum, a starting point"
            };
            chip.Click += Preset_Click;
            _presets.Add((chip, tier));
            PresetRow.Children.Add(chip);
        }

        _oledChip = new Button
        {
            Style = style,
            Content = "OLED ∞",
            ToolTip = LocalizationService.T(
                "Infinite contrast: the panel's peak and a black of zero")
        };
        _oledChip.Click += OledChip_Click;
        PresetRow.Children.Add(_oledChip);

        // The pair a user finds by dragging both sliders to their left end: the
        // dimmest peak against a black of zero. It is a look rather than a panel
        // measurement, which is why it is named after what it does instead of
        // after a display badge, and it is here so it can be returned to in one
        // press rather than rediscovered (2026-12-01).
        _compressedChip = new Button
        {
            Style = style,
            Content = LocalizationService.T("Compressed 100"),
            ToolTip = LocalizationService.T(
                "A 100-nit peak with a black of zero: the most compressed pair the card allows")
        };
        _compressedChip.Click += CompressedChip_Click;
        PresetRow.Children.Add(_compressedChip);
    }

    private void CompressedChip_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized)
            return;

        var (peak, black) = DisplayHdrService.CompressedPair;
        PeakNits = Math.Clamp((int)Math.Round(peak), (int)MinPeak, (int)MaxPeak);
        BlackNits = NormalizeBlack(black);
        SyncControls();
        CommitNow();
        HintText.Text = LocalizationService.Format(
            "Started from {0}. Both numbers are still yours to change.",
            LocalizationService.T("Compressed 100"));
    }

    private void OledChip_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized)
            return;

        // The row this replaces took its peak from the panel and its black from
        // the panel turning off pixels entirely; both are reproduced here.
        var auto = DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0);
        PeakNits = Math.Clamp((int)Math.Round(auto.PeakNits), (int)MinPeak, (int)MaxPeak);
        BlackNits = 0;
        SyncControls();
        CommitNow();
        HintText.Text =
            LocalizationService.T("Infinite contrast: the panel's peak, with no light as its black.");
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not Button { Tag: HdrDisplayProfile tier })
            return;

        var (peak, black) = DisplayHdrService.TierPair(tier);
        PeakNits = Math.Clamp((int)Math.Round(peak), (int)MinPeak, (int)MaxPeak);
        BlackNits = NormalizeBlack(Math.Min(black, BlackCeiling));
        SyncControls();
        CommitNow();
        HintText.Text = LocalizationService.Format(
            "Started from {0}. Both numbers are still yours to change.", HdrTiers.Name(tier));
    }

    private static void BuildPatch(UniformGrid host, int index, out Border swatch, out TextBlock label)
    {
        swatch = new Border
        {
            Background = Brushes.Black,
            BorderBrush = (Brush)Application.Current.FindResource("BorderSoftBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(index == 0 ? 0 : 5, 0, 0, 0)
        };
        // PatchLabelStyle is defined in this window's resources, so it is looked
        // up from the element in the tree rather than from the application
        // dictionary (which only holds the shared brushes).
        label = new TextBlock { Style = (Style)host.FindResource("PatchLabelStyle") };

        // A Border with no content has no height of its own, so the cell is a Grid
        // with a star row: the patch fills the space above its label instead of
        // collapsing to the hairline of its own border, which left each ramp as a
        // blank block under a row of numbers (0.60.75).
        var cell = new Grid();
        cell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        cell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(swatch, 0);
        Grid.SetRow(label, 1);
        cell.Children.Add(swatch);
        cell.Children.Add(label);
        host.Children.Add(cell);
    }

    private void SyncControls()
    {
        _syncing = true;
        try
        {
            PeakSlider.Value = SliderFromPeak(PeakNits);
            PeakBox.Text = PeakNits.ToString(CultureInfo.InvariantCulture);

            BlackSlider.Value = SliderFromBlack(BlackNits);
            BlackBox.Text = FormatBlack(BlackNits);
            BlackMaxText.Text = BlackCeiling.ToString("0.####", CultureInfo.InvariantCulture);
        }
        finally
        {
            _syncing = false;
        }

        UpdateResolved();
    }

    private void UpdateResolved()
    {
        // A chip is lit while the pair on the sliders is exactly the row's pair,
        // so it is visible that a preset is in force rather than remembered.
        var text = (Brush)FindResource("TextBrush");
        var muted = (Brush)FindResource("TextMutedBrush");
        foreach (var (chip, tier) in _presets)
        {
            var (peak, black) = DisplayHdrService.TierPair(tier);
            var match = Math.Abs(PeakNits - peak) < 0.5 &&
                        Math.Abs(BlackNits - black) < 1e-6;
            chip.FontWeight = match ? FontWeights.SemiBold : FontWeights.Normal;
            chip.Foreground = match ? text : muted;
        }

        if (_oledChip is not null)
        {
            var infinite = BlackNits <= 0;
            _oledChip.FontWeight = infinite ? FontWeights.SemiBold : FontWeights.Normal;
            _oledChip.Foreground = infinite ? text : muted;
        }

        if (_compressedChip is not null)
        {
            var (compressedPeak, compressedBlack) = DisplayHdrService.CompressedPair;
            var compressed = Math.Abs(PeakNits - compressedPeak) < 0.5 &&
                             BlackNits <= compressedBlack;
            _compressedChip.FontWeight = compressed ? FontWeights.SemiBold : FontWeights.Normal;
            _compressedChip.Foreground = compressed ? text : muted;
        }

        var capability = DisplayHdrService.ResolveCapability(
            HdrDisplayProfile.Manual, PeakNits, BlackNits);
        var contrast = double.IsPositiveInfinity(capability.Contrast)
            ? LocalizationService.T("infinite")
            : $"{capability.Contrast:0}:1";

        ResolvedText.Text = LocalizationService.Format(
            "resolved: target-peak {0} nit · target-contrast {1} · black {2} nit · SDR reference white {3} nit",
            capability.PeakNits.ToString("0"), contrast,
            capability.BlackNits.ToString("0.####"), capability.SdrWhiteNits.ToString("0"));
        PipelineCheckText.Text =
            CalibrationMapping.Describe(capability.BlackNits, capability.PeakNits);

        // Which floor this is, and what the panel itself declares: the two numbers
        // answer each other, so a nominal 0.0006 beside a monitor's own 0.201 reads
        // as one being the assumption and the other a measurement (2026-12-01).
        var floor = LocalizationService.Format("floor {0} nit ({1})",
            capability.BlackNits.ToString("0.####", CultureInfo.InvariantCulture),
            DisplayHdrService.FloorSource(capability));

        var display = DisplayHdrService.Current();
        FloorText.Text = display.HasEdidCapability
            ? $"{floor} · " + LocalizationService.Format(
                "panel declares {0} nit · black {1} ({2}:1)",
                display.EdidPeakNits.ToString("0", CultureInfo.InvariantCulture),
                display.EdidBlackNits.ToString("0.###", CultureInfo.InvariantCulture),
                DisplayHdrService.Ratio(display.EdidPeakNits / display.EdidBlackNits))
            : floor;

        // Two things are worth a sentence and nothing else is: a peak held up by
        // the white (the pair would otherwise be inverted), and a peak the reader
        // has pulled *below* what the screen declares - that one costs highlights,
        // and only that one is worth saying, because a modest television is not a
        // mistake to correct (see CalibrationFit.WarnsCompression).
        var white = capability.SdrWhiteNits;
        var panelPeak = display.HasEdidCapability ? display.EdidPeakNits : capability.PeakNits;
        var showHeadroom = true;
        if (capability.PeakNits > PeakNits + 0.5)
        {
            HeadroomText.Text = LocalizationService.Format(
                "Held at {0} nit: the peak cannot sit below the reference white ({1} nit)",
                capability.PeakNits.ToString("0", CultureInfo.InvariantCulture),
                white.ToString("0", CultureInfo.InvariantCulture));
        }
        else if (CalibrationFit.WarnsCompression(capability.PeakNits, white, panelPeak))
        {
            HeadroomText.Text = LocalizationService.Format(
                "Peak is {0}× the reference white ({1} nit) - highlights will be compressed",
                (capability.PeakNits / white).ToString("0.0##", CultureInfo.InvariantCulture),
                white.ToString("0", CultureInfo.InvariantCulture));
        }
        else
        {
            showHeadroom = false;
        }

        HeadroomText.Visibility = showHeadroom ? Visibility.Visible : Visibility.Collapsed;

        // The hint takes a row the ramps had already absorbed, so the ramps give
        // it back the moment it appears or disappears - otherwise picking the
        // compressed pair makes the card scroll by exactly that row, in every
        // language (2026-12-01).
        if (_headroomShown != showHeadroom)
        {
            _headroomShown = showHeadroom;
            FitRamps();
        }

        for (var i = 0; i < ShadowSteps.Length; i++)
        {
            var nits = ShadowSteps[i];
            _shadowSwatches[i].Background = PatchBrush(nits, capability.BlackNits, capability.PeakNits);
            _shadowLabels[i].Text = nits.ToString("0.####", CultureInfo.InvariantCulture);
        }

        for (var i = 0; i < PeakSteps.Length; i++)
        {
            var nits = Math.Round(capability.PeakNits * PeakSteps[i]);
            _peakSwatches[i].Background = PatchBrush(nits, capability.BlackNits, capability.PeakNits);
            _peakLabels[i].Text = nits.ToString("0", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The ramp's grey for a patch of <paramref name="nits"/>, from the shared
    /// mapping in <see cref="CalibrationMapping"/>: a simulation of the mapping
    /// in PQ space - the floor is the pane's black and the peak its white - not
    /// the light the panel emits, which no WPF rectangle can place at an absolute
    /// level. Crush and compression are what the sliders govern, so those are
    /// what it shows, and the card prints the same mapping as 10-bit codes.
    /// </summary>
    private static Brush PatchBrush(double nits, double black, double peak)
    {
        var level = CalibrationMapping.Code8(nits, black, peak);
        var brush = new SolidColorBrush(Color.FromRgb(level, level, level));
        brush.Freeze();
        return brush;
    }

    /// <summary>Zero is infinite contrast and is kept as zero; anything else is
    /// a real floor and is rounded into the typed range.</summary>
    private static double NormalizeBlack(double nits)
    {
        if (nits <= 0)
            return 0;

        nits = Math.Round(Math.Clamp(nits, MinBlack, MaxBlack), 4);
        return nits < MinBlack ? MinBlack : nits;
    }

    private static string FormatBlack(double nits) => nits <= 0
        ? "∞"
        : nits.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Accepts the infinity glyph, "inf", or a typed 0 as infinite
    /// contrast; anything else is a floor in nits.</summary>
    private static bool TryParseBlack(string text, out double nits)
    {
        var trimmed = text.Trim();
        if (trimmed is "∞" or "inf" or "infinity" or "0")
        {
            nits = 0;
            return true;
        }

        return double.TryParse(trimmed, NumberStyles.Float,
            CultureInfo.InvariantCulture, out nits);
    }

    /// <summary>
    /// The peak slider is logarithmic too, over 100-10,000 nit. A linear track
    /// across that range puts every panel anyone owns - 400 to 1,500 nit - inside
    /// the first 15 % and makes a hundred-nit step unclickable, which is why the
    /// old two-decade-free 100-2,000 slider could be linear.
    /// </summary>
    private static double PeakFromSlider(double value)
    {
        var span = Math.Log10(MaxPeak) - Math.Log10(MinPeak);
        var nits = Math.Pow(10,
            Math.Log10(MinPeak) + span * Math.Clamp(value, 0, 1000) / 1000.0);
        return Math.Clamp(Math.Round(nits), MinPeak, MaxPeak);
    }

    private static double SliderFromPeak(double nits)
    {
        var span = Math.Log10(MaxPeak) - Math.Log10(MinPeak);
        nits = Math.Clamp(nits, MinPeak, MaxPeak);
        return (Math.Log10(nits) - Math.Log10(MinPeak)) / span * 1000.0;
    }

    private double BlackFromSlider(double value)
    {
        if (value <= InfiniteBand)
            return 0;

        var span = Math.Log10(BlackCeiling) - Math.Log10(MinBlack);
        var travel = (Math.Clamp(value, InfiniteBand, 1000) - InfiniteBand) /
                     (1000 - InfiniteBand);
        return NormalizeBlack(Math.Pow(10, Math.Log10(MinBlack) + span * travel));
    }

    private double SliderFromBlack(double nits)
    {
        if (nits <= 0)
            return 0;

        var span = Math.Log10(BlackCeiling) - Math.Log10(MinBlack);
        if (span <= 0)
            return InfiniteBand;

        nits = Math.Clamp(nits, MinBlack, BlackCeiling);
        return InfiniteBand + (Math.Log10(nits) - Math.Log10(MinBlack)) / span *
            (1000 - InfiniteBand);
    }

    private void Defer()
    {
        _commit.Stop();
        _commit.Start();
    }

    private void PeakSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || !_initialized)
            return;

        PeakNits = (int)Math.Round(PeakFromSlider(PeakSlider.Value));

        // A lower peak also lowers the floor's ceiling; the floor follows it
        // down rather than being silently ignored by the resolver.
        BlackNits = NormalizeBlack(Math.Min(BlackNits, BlackCeiling));

        _syncing = true;
        try
        {
            PeakBox.Text = PeakNits.ToString(CultureInfo.InvariantCulture);
            BlackSlider.Value = SliderFromBlack(BlackNits);
            BlackBox.Text = FormatBlack(BlackNits);
            BlackMaxText.Text = BlackCeiling.ToString("0.####", CultureInfo.InvariantCulture);
        }
        finally
        {
            _syncing = false;
        }

        UpdateResolved();
        Defer();
    }

    private void BlackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || !_initialized)
            return;

        BlackNits = BlackFromSlider(BlackSlider.Value);
        _syncing = true;
        try
        {
            BlackBox.Text = FormatBlack(BlackNits);
        }
        finally
        {
            _syncing = false;
        }

        UpdateResolved();
        Defer();
    }

    private void PeakSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_initialized)
            CommitNow();
    }

    private void BlackSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_initialized)
            CommitNow();
    }

    private void CommitNow()
    {
        _commit.Stop();
        ValuesChanged?.Invoke(PeakNits, BlackNits);
    }

    private void PeakBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        CommitPeakBox();
    }

    private void PeakBox_LostFocus(object sender, RoutedEventArgs e) => CommitPeakBox();

    private void CommitPeakBox()
    {
        if (!int.TryParse(PeakBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var nits))
            nits = PeakNits;

        PeakNits = Math.Clamp(nits, (int)MinPeak, (int)MaxPeak);
        BlackNits = NormalizeBlack(Math.Min(BlackNits, BlackCeiling));
        SyncControls();
        CommitNow();
    }

    private void BlackBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        CommitBlackBox();
    }

    private void BlackBox_LostFocus(object sender, RoutedEventArgs e) => CommitBlackBox();

    private void CommitBlackBox()
    {
        if (!TryParseBlack(BlackBox.Text, out var nits))
            nits = BlackNits;

        BlackNits = NormalizeBlack(Math.Min(nits, BlackCeiling));
        SyncControls();
        CommitNow();
    }

    private void AutoValuesButton_Click(object sender, RoutedEventArgs e)
    {
        // What Auto resolves is the panel's own pair: a starting point that is
        // the display rather than this window's previous numbers.
        var auto = DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0);
        PeakNits = Math.Clamp((int)Math.Round(auto.PeakNits), (int)MinPeak, (int)MaxPeak);
        BlackNits = NormalizeBlack(auto.BlackNits);
        SyncControls();
        CommitNow();
    }

    private void DoneButton_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        RequestClose();
    }

    /// <summary>True once the close fade has started, so the real Close below is
    /// not routed back into a second fade.</summary>
    private bool _closing;

    /// <summary>
    /// Every close leaves through here - Done, Esc, the chrome's X, and the
    /// player closing the card because the capability left Manual. The card sinks
    /// 1 % and fades over 140 ms, the mirror of its open, so the picture behind
    /// it is uncovered rather than cut to. The pair is still reported by the
    /// Closed handler, which is what keeps the last drag a committed one
    /// (0.60.76).
    /// </summary>
    private async void RequestClose()
    {
        if (_closing)
            return;

        _closing = true;
        _commit.Stop();
        await UiFx.FadeOutWindow(this, 160, 0.97, 8);

        // Off the Closing event's own stack: with motion turned off the fade
        // completes synchronously, and closing from inside the handler that has
        // just cancelled the close throws.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
    }

    /// <summary>
    /// A close that did not come from a control - Alt+F4, or the player taking
    /// the card down with its owner - is turned into the same fade, because a
    /// window that vanishes while the one behind it is still settling reads as a
    /// second pass, after the fade, is let through.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            RequestClose();
            return;
        }

        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }
}
