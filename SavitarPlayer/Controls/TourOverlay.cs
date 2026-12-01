using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using SavitarPlayer.Services;

namespace SavitarPlayer.Controls;

/// <summary>Which side of its target a stop's caption sits on.</summary>
public enum TourCardSide
{
    /// <summary>Below a control near the top of the window, above one near the
    /// bottom - whatever the geometry allows.</summary>
    Auto,
    /// <summary>In the middle of the window, pointing at nothing.</summary>
    Centre,
    /// <summary>To the right of the sidebar, whose own window sits against the
    /// window's left edge, with the arrow pointing back at it.</summary>
    Right
}

/// <summary>
/// One stop of the tour: the script line, where it points, and the work that
/// showing it needs.
///
/// The target and the anchor are functions because the sidebar's cards do not
/// exist until the flyout is open and scrolled, and because a rect measured in a
/// different window can only be resolved once that window is on screen. The
/// overlay asks for them each time it places the card, so a stop that opened
/// something always measures the real thing (0.60.52).
/// </summary>
/// <param name="Target">The control to ring, or null for a stop that rings
/// nothing (the greeting, and the sidebar stops, whose ring is drawn inside the
/// sidebar - its own window - because this layer cannot reach across HWNDs).</param>
/// <param name="Anchor">Where the caption points, in this layer's coordinates,
/// when it is not simply the target's bounds.</param>
/// <param name="Prepare">Runs before the stop is shown: open the sidebar, pick a
/// tab, scroll a card into view, draw the sidebar's own ring.</param>
/// <param name="Restore">Runs after the line, before the next stop's work.</param>
/// <param name="Ring">False for a stop with no ring of its own.</param>
/// <param name="Card">Which side the caption sits on.</param>
/// <param name="RingInset">Distance the ring is drawn <em>inside</em> the target,
/// for a control that fills the window and so has no room outside it: the
/// transport bar's ring on the window's own edge was 2 DIP of violet against a
/// black bar and read as nothing (0.60.65).</param>
/// <param name="RingInsetBottom">The bottom edge's own inset, for a target whose
/// bottom inset would cross what it points at: at 10 DIP the transport bar's ring
/// ran through the play/pause button, so it drops to the bar's last two pixels
/// and the ring reads as a bracket over the bar (0.60.68).</param>
public sealed record TourStop(
    TourStep Step,
    Func<FrameworkElement?>? Target = null,
    Func<TourOverlay, Rect?>? Anchor = null,
    Func<Task>? Prepare = null,
    Func<Task>? Restore = null,
    bool Ring = true,
    TourCardSide Card = TourCardSide.Auto,
    double RingInset = 0,
    double? RingInsetBottom = null);

/// <summary>
/// The first-launch tour: a dim layer over the window, a ring on one control at a
/// time with an arrow beside it, and a caption card, with each stop's narration
/// played from its recorded clip (0.60.52).
///
/// It is built in code and only when the tour is actually due, because a first
/// launch is exactly the run that should not parse XAML it will never show again.
/// The sequencing is the speech: each stop waits for its own clip to finish, so
/// nothing runs the arrow ahead of what is being said. A language with no
/// recording, or a build with no clip, holds each caption for its own reading time
/// instead - the tour never reads one language under another's text.
///
/// The caption carries the line itself, not just a note about the control, so the
/// tour reads the same with the sound off - which is also why the dim is heavy:
/// with the rest of the window taken down this far there is one thing to look at,
/// and the line under the heading says what is being said about it.
///
/// The scrim swallows clicks, so a stray press cannot land on the control the tour
/// is describing; Skip (or Esc, handled by the window) is the only way out.
/// </summary>
public sealed class TourOverlay : Grid, IDisposable
{
    private const double ArrowWidth = 18;
    private const double ArrowHeight = 16;
    private const double CardWidth = 360;

    private static readonly TimeSpan StepPause = TimeSpan.FromMilliseconds(260);
    /// <summary>The palette's accent, read when the ring is built so the tour
    /// follows the theme like the rest of the chrome (0.60.58).</summary>
    private static Color Accent
        => (Application.Current?.TryFindResource("AccentBrush") as SolidColorBrush)?.Color
           ?? Color.FromRgb(0x6E, 0x3A, 0x8C);

    private readonly IReadOnlyList<TourStop> _spots;
    private readonly TourAudio _audio = new();
    private readonly Path _scrim;
    private readonly Canvas _stage;
    private readonly Canvas _callout = new();
    private readonly Border _ring;
    private readonly Polygon _arrow;
    private readonly Border _card;
    private readonly TextBlock _title;
    private readonly TextBlock _line;
    private readonly TextBlock _note;
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _skip;
    private readonly List<Ellipse> _dotMarks = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TourStop? _current;

    /// <summary>The undimmed opening in the scrim, in this layer's coordinates:
    /// the ringed control, or empty when a stop rings nothing (0.60.55).</summary>
    private Rect _hole = Rect.Empty;
    private bool _closed;

    /// <summary>Raised once, when the tour finishes or is skipped.</summary>
    public event EventHandler? Closed;

    public TourOverlay(IReadOnlyList<TourStop> spots)
    {
        _spots = spots;
        Focusable = true;
        ClipToBounds = true;

        // 0.52 alpha rather than 0.40: the window behind a stop is no longer
        // merely dimmed, it is put away, so the ring is the only lit thing in it.
        // The dim is a path with a hole in it: the control being described must
        // read at full brightness, and a scrim lying under the ring would dim the
        // very thing the stop is about (0.60.55).
        _scrim = new Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(0xB8, 0, 0, 0)),
            IsHitTestVisible = false
        };
        Children.Add(_scrim);

        // The hole the scrim leaves is not a hole in the layer: the transparent
        // background is what still swallows a click aimed at the control underneath.
        Background = Brushes.Transparent;

        _stage = new Canvas { ClipToBounds = true };
        Children.Add(_stage);

        _ring = new Border
        {
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            BorderBrush = new SolidColorBrush(Accent),
            Background = new SolidColorBrush(Color.FromArgb(0x1E, Accent.R, Accent.G, Accent.B)),
            IsHitTestVisible = false,
            // A zero-offset glow, so the ring lifts off the dimmed window without
            // drawing a hard edge; motion stays in UiFx, this is a static effect.
            Effect = new DropShadowEffect
            {
                Color = Accent,
                BlurRadius = 22,
                ShadowDepth = 0,
                Opacity = 0.75
            }
        };

        _arrow = new Polygon
        {
            Fill = new SolidColorBrush(Accent),
            IsHitTestVisible = false
        };

        _callout.Children.Add(_ring);
        _callout.Children.Add(_arrow);
        _stage.Children.Add(_callout);

        _title = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme("TextBrush", Color.FromRgb(0xED, 0xED, 0xED))
        };
        // The spoken line, verbatim: the caption is the subtitle track.
        _line = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = Theme("TextBrush", Color.FromRgb(0xED, 0xED, 0xED))
        };
        _note = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0),
            Foreground = Theme("TextMutedBrush", Color.FromRgb(0xA5, 0xA5, 0xA5))
        };

        // The tour's own two labels are translated here rather than by
        // UiTranslator: the layer is built and shown in the same pass, sometimes
        // before the window has been walked, and a skipped tour must not read
        // English while the stops beside it are translated (2026-11-28).
        _skip = new Button
        {
            Content = LocalizationService.T("Skip tour  (Esc)"),
            FontSize = 11.5,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Theme("Accent2Brush", Color.FromRgb(0xE8, 0xC2, 0x64)),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = LocalizationService.T("End the tour")
        };
        _skip.Click += (_, _) => Skip();

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(_dots);
        footer.Children.Add(_skip);

        var text = new StackPanel();
        text.Children.Add(_title);
        text.Children.Add(_line);
        text.Children.Add(_note);
        text.Children.Add(footer);

        _card = new Border
        {
            Width = CardWidth,
            Padding = new Thickness(16, 14, 16, 14),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Background = Theme("SurfaceBrush", Color.FromRgb(0x19, 0x19, 0x19)),
            BorderBrush = Theme("BorderBrush", Color.FromRgb(0x32, 0x32, 0x32)),
            Child = text
        };
        _stage.Children.Add(_card);

        for (var i = 0; i < _spots.Count; i++)
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 5, 0),
                Fill = new SolidColorBrush(Color.FromRgb(0x40, 0x40, 0x40))
            };
            _dotMarks.Add(dot);
            _dots.Children.Add(dot);
        }
    }

    /// <summary>Starts at the first stop and runs the whole guide. Fire and forget:
    /// the overlay removes itself through <see cref="Closed"/>.</summary>
    public async void Start()
    {
        UiFx.Reveal(this, 160);

        for (var i = 0; i < _spots.Count && !_closed; i++)
        {
            var spot = _spots[i];

            if (spot.Prepare is not null)
                await spot.Prepare();
            if (_closed)
                return;

            ShowStep(i);
            await SpeakAsync(spot.Step);
            if (_closed)
                return;

            await Task.Delay(StepPause);
            if (_closed)
                return;

            if (spot.Restore is not null)
                await spot.Restore();
        }

        Close();
    }

    /// <summary>
    /// One stop's line: the clip recorded in the language on screen, and nothing at
    /// all when that language has no recording. Reading the English clip under
    /// another language's captions made the viewer listen to a second language
    /// while reading their own, so an unvoiced language is captions only and each
    /// stop is held for its reading time (2026-11-28).
    /// </summary>
    private async Task SpeakAsync(TourStep step)
    {
        var clip = TourScript.NarrationClip(step, LocalizationService.CurrentId);
        if (clip is not null && await _audio.PlayAsync(clip))
        {
            AppLog.Write($"tour: clip {step.Clip}");
            return;
        }

        if (_closed)
            return;

        // Nothing to hear: this language has no set (or the build has no clip for
        // this stop), so the caption holds the screen for its own reading time and
        // the log says which of the two it was.
        var hold = TourScript.ReadSeconds(step);
        AppLog.Write(clip is null
            ? $"tour: silent {step.Clip} - no {LocalizationService.CurrentId} recording, holding the caption {hold:0.0} s"
            : $"tour: no clip {step.Clip} - holding the caption {hold:0.0} s");
        await Task.Delay(TimeSpan.FromSeconds(hold));
    }

    /// <summary>Ends the tour now: silences the voice and the clip mid-sentence and
    /// tells the window to take the layer away.</summary>
    public void Skip() => Close();

    public void Dispose()
    {
        Close();
        _audio.Dispose();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_current is not null)
            Place();
        else
            UpdateScrim();
    }

    private void Close()
    {
        if (_closed)
            return;

        _closed = true;
        _audio.Stop();
        AppLog.Write($"tour: ended after {_clock.ElapsedMilliseconds} ms");
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void ShowStep(int index)
    {
        _current = _spots[index];
        // The caption follows the interface language (a pack carries the tour's
        // lines under their English text), and so does the narration: the line is
        // read from a clip recorded in that language, and a language with no set is
        // silent while its own text stays on screen (2026-11-28).
        _title.Text = LocalizationService.T(_current.Step.Title);
        _line.Text = LocalizationService.T(_current.Step.Narration);
        _note.Text = LocalizationService.T(_current.Step.Note);
        AppLog.Write($"tour: stop {index + 1}/{_spots.Count} {_current.Step.Key}");

        for (var i = 0; i < _dotMarks.Count; i++)
        {
            _dotMarks[i].Fill = new SolidColorBrush(i == index
                ? Accent
                : Color.FromRgb(0x40, 0x40, 0x40));
        }

        // The first stop is shown in the same pass that adds the layer, so the
        // sizes this needs may not exist yet; the placement then runs once the
        // layout that gives them has happened.
        if (ActualWidth < 80 || ActualHeight < 80)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Place));
        else
            Place();

        // Twice, so the eye lands on the right control even if it was reading the
        // caption: the highlight itself pulses, then settles.
        //
        // It used to pulse the whole callout, ring and arrow together, and that
        // is what made a stop blink the wrong box: a placement that cannot find
        // its target (the sidebar's cards are measured in the panel's own window,
        // and an anchor that is not ready yet comes back empty) left the previous
        // stop's ring visible at the previous stop's coordinates, and the pulse
        // then flashed that leftover wherever it was - above the sidebar, over a
        // card no longer being described (2026-11-26). A sidebar card's ring is
        // drawn in the panel's window, so the panel flashes it there, from
        // ShowTourRing.
        if (_current.Ring)
            UiFx.Flash(_ring, times: 2, milliseconds: 340);
        UiFx.Reveal(_card, 180, 0, 8);
    }

    /// <summary>Puts the ring on the target and the arrow and card on the side of
    /// it with room - below a control that lives near the top of the window, above
    /// one that lives in the bottom bar, and left of a sidebar card, whose ring is
    /// drawn inside the sidebar itself.</summary>
    /// <summary>Puts the ring, the arrow and the card back on the current stop.
    /// A stop whose target changes size under it - the dropped-frame counter, whose
    /// line grows when it names a longer cause - would otherwise keep a ring cut to
    /// the width the control had when the stop began (0.60.55).</summary>
    public void Reposition()
    {
        if (_current is not null)
            Place();
    }

    private void Place()
    {
        _hole = Rect.Empty;

        // Nothing of the previous stop may survive a placement: a stop whose
        // target cannot be measured hides its ring and arrow instead of leaving
        // the last ones blinking where that control used to be (2026-11-26).
        _ring.Visibility = Visibility.Collapsed;
        _arrow.Visibility = Visibility.Collapsed;

        PlaceCore();
        UpdateScrim();
    }

    /// <summary>Draws the dim as the whole layer minus the ringed rect, so the
    /// control inside the ring is shown at its own brightness under a ring that is
    /// an outline rather than a window (0.60.55).</summary>
    private void UpdateScrim()
    {
        if (ActualWidth < 1 || ActualHeight < 1)
            return;

        var full = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        _scrim.Data = _hole.IsEmpty || _hole.Width < 1 || _hole.Height < 1
            ? full
            : new CombinedGeometry(
                GeometryCombineMode.Exclude,
                full,
                new RectangleGeometry(_hole, 10, 10));
    }

    private void PlaceCore()
    {
        if (_current is null || ActualWidth < 80 || ActualHeight < 80)
            return;

        var card = MeasureCard();

        if (_current.Card == TourCardSide.Centre)
        {
            PlaceAt((ActualWidth - card.Width) / 2, (ActualHeight - card.Height) / 2);
            return;
        }

        var rect = _current.Anchor?.Invoke(this) ?? TargetRect(_current.Target?.Invoke());
        if (rect.IsEmpty || rect.Width < 1)
            return;

        if (_current.Card == TourCardSide.Right)
        {
            PlaceCardRight(rect, card);
            return;
        }

        if (_current.Ring && _current.RingInset > 0)
        {
            // A control that fills the window has nowhere outside it to put a ring:
            // the stroke lands on the window's own edge, 2 DIP of violet against the
            // black bar it is meant to point at. This stop draws its ring inside the
            // control instead, and the scrim still opens on the whole of it, so the
            // bar is not split into a lit middle and a dimmed rim (0.60.65).
            var inset = _current.RingInset;
            var bottom = _current.RingInsetBottom ?? inset;
            _ring.Width = Math.Max(18, rect.Width - inset * 2);
            _ring.Height = Math.Max(18, rect.Height - inset - bottom);
            Canvas.SetLeft(_ring, rect.Left + inset);
            Canvas.SetTop(_ring, rect.Top + inset);
            _ring.Background = Brushes.Transparent;
            _hole = rect;
        }
        else if (_current.Ring)
        {
            // The ring takes 8 DIP of air on every side that has room for it and
            // sits on the control's own edge where the window ends - the transport
            // bar spans the whole window, and a ring pushed inside the layer lost
            // its right and bottom strokes to the clip while gaining 8 DIP of air
            // it had no room for on the top only, which read as a border drawn
            // around the window rather than around the bar (2026-11-26).
            var padLeft = rect.Left >= 8 ? 8 : 0;
            var padTop = rect.Top >= 8 ? 8 : 0;
            var padRight = ActualWidth - rect.Right >= 8 ? 8 : 0;
            var padBottom = ActualHeight - rect.Bottom >= 8 ? 8 : 0;
            // Two DIP inside the layer on any side the control touches: a stroke
            // lying on the window's own edge is drawn over the frame and disappears
            // against the black bar it is meant to highlight (2026-11-26).
            var ringLeft = Math.Max(2, rect.Left - padLeft);
            var ringTop = Math.Max(2, rect.Top - padTop);
            var ringRight = Math.Min(ActualWidth - 2, rect.Right + padRight);
            var ringBottom = Math.Min(ActualHeight - 2, rect.Bottom + padBottom);
            _ring.Width = Math.Max(18, ringRight - ringLeft);
            _ring.Height = Math.Max(18, ringBottom - ringTop);
            Canvas.SetLeft(_ring, ringLeft);
            Canvas.SetTop(_ring, ringTop);

            // The ring is an outline and nothing more: the scrim leaves the control
            // inside it at its own brightness, so a tint there would only wash the
            // button the stop is pointing at - which is also what the old fill did
            // on the picture stop, where it covered most of the window
            // (0.60.54 kept it only under 480x320; gone in 0.60.55).
            _ring.Background = Brushes.Transparent;

            // The scrim opens on exactly what the ring encloses, its own thickness
            // included, so the lit control reaches the ring's stroke with no seam.
            _hole = new Rect(ringLeft, ringTop,
                Math.Max(1, _ring.Width), Math.Max(1, _ring.Height));
        }

        var fromTop = rect.Top < ActualHeight * 0.45;
        var arrowX = Math.Clamp(
            rect.Left + (rect.Width - ArrowWidth) / 2,
            8,
            Math.Max(8, ActualWidth - ArrowWidth - 8));
        var arrowY = fromTop
            ? Math.Min(rect.Bottom + 10, Math.Max(8, ActualHeight - ArrowHeight - 8))
            : Math.Max(rect.Top - ArrowHeight - 10, 8);

        // Points at the target: apex up when the arrow sits below it, apex down
        // when it sits above.
        _arrow.Points = fromTop
            ? new PointCollection
            {
                new Point(0, ArrowHeight),
                new Point(ArrowWidth, ArrowHeight),
                new Point(ArrowWidth / 2, 0)
            }
            : new PointCollection
            {
                new Point(0, 0),
                new Point(ArrowWidth, 0),
                new Point(ArrowWidth / 2, ArrowHeight)
            };
        Canvas.SetLeft(_arrow, arrowX);
        Canvas.SetTop(_arrow, arrowY);

        var cardX = Math.Clamp(
            rect.Left + (rect.Width - card.Width) / 2,
            12,
            Math.Max(12, ActualWidth - card.Width - 12));
        var cardY = fromTop ? arrowY + ArrowHeight + 14 : arrowY - card.Height - 12;
        cardY = Math.Clamp(cardY, 12, Math.Max(12, ActualHeight - card.Height - 12));
        PlaceAt(cardX, cardY);
    }

    /// <summary>A sidebar stop: the card sits to the right of the panel, its arrow
    /// pointing back at the card it describes. The sidebar is a window of its own,
    /// so its rect arrives here already converted, and its ring is drawn on its own
    /// side of the boundary - the panel is against the window's left edge, which is
    /// why the caption cannot go there (0.60.52).</summary>
    private void PlaceCardRight(Rect rect, Size card)
    {
        var arrowX = rect.Right + 8;
        var arrowY = Math.Clamp(
            rect.Top + (rect.Height - ArrowHeight) / 2,
            8,
            Math.Max(8, ActualHeight - ArrowHeight - 8));

        _arrow.Points = new PointCollection
        {
            new Point(ArrowWidth, 0),
            new Point(ArrowWidth, ArrowHeight),
            new Point(0, ArrowHeight / 2)
        };
        Canvas.SetLeft(_arrow, arrowX);
        Canvas.SetTop(_arrow, arrowY);

        var cardX = Math.Clamp(
            arrowX + ArrowWidth + 10,
            12,
            Math.Max(12, ActualWidth - card.Width - 12));
        var cardY = Math.Clamp(
            rect.Top + (rect.Height - card.Height) / 2,
            12,
            Math.Max(12, ActualHeight - card.Height - 12));
        PlaceAt(cardX, cardY);
    }

    /// <summary>
    /// The caption's size, measured at its usual width and, when that would not
    /// fit the window, measured again wider. A translation runs up to half again
    /// as long as the English it replaces, and a card taller than the layer loses
    /// its last lines past the clip - the placement clamps the card's position but
    /// cannot make it shorter (2026-11-28).
    /// </summary>
    private Size MeasureCard()
    {
        _card.Width = CardWidth;
        _card.Measure(new Size(CardWidth, double.PositiveInfinity));
        var card = _card.DesiredSize;

        var room = ActualHeight - 24;
        if (card.Height <= room || ActualWidth < CardWidth + 40)
            return card;

        var widest = Math.Min(Math.Max(CardWidth + 40, ActualWidth * 0.6), ActualWidth - 24);
        _card.Width = Math.Round(widest);
        _card.Measure(new Size(_card.Width, double.PositiveInfinity));
        return _card.DesiredSize;
    }

    private void PlaceAt(double x, double y)
    {
        AppLog.Write(
            $"tour: place card={x:0},{y:0} {_card.Width:0}x{_card.ActualHeight:0} " +
            $"layer={ActualWidth:0}x{ActualHeight:0} ring={(int)Math.Round(_hole.X)},{(int)Math.Round(_hole.Y)} " +
            $"{(int)Math.Round(_hole.Width)}x{(int)Math.Round(_hole.Height)}");
        Canvas.SetLeft(_card, x);
        Canvas.SetTop(_card, y);
        var ring = _current?.Ring ?? false;
        _ring.Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
        _arrow.Visibility = _current?.Card == TourCardSide.Centre
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>
    /// The control's bounds in this layer's coordinates.
    ///
    /// <see cref="Visual.TransformToVisual"/> rather than
    /// <see cref="Visual.TransformToAncestor"/>: the tour layer and the controls it
    /// points at are siblings under the window's root grid, so the overlay is not
    /// an *ancestor* of any of them and asking for one threw - which left the ring
    /// and the arrow unplaced on every stop while the caption still drew (measured
    /// on the first run, 2026-11-26). Transforming to a visual finds the common
    /// ancestor by itself. A target that has been unloaded gives an empty rect and
    /// the stop is skipped instead of throwing.
    /// </summary>
    private Rect TargetRect(FrameworkElement? target)
    {
        if (target is null || target.ActualWidth < 1 || target.ActualHeight < 1)
            return Rect.Empty;

        try
        {
            // Screen corners, not a transform: the layer has been a window of its
            // own since 0.60.74 (an owned borderless window over the player), so a
            // control in the player's tree is not in this visual's tree at all and
            // TransformToVisual answered an empty rect for every stop that rings a
            // control rather than an anchor - the caption still drew, so the tour
            // looked like it worked while the picture, transport, dropped-frame
            // counter, Trim, subtitle and watch-party stops lit nothing
            // (2026-12-01). The sidebar's cards were always measured this way, and
            // PointFromScreen takes the two windows' DPI apart by itself.
            var origin = target.PointToScreen(new Point(0, 0));
            var corner = target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight));
            return FromScreen(origin, corner);
        }
        catch (InvalidOperationException)
        {
            return Rect.Empty;
        }
    }

    /// <summary>
    /// A rect measured in another window, converted into this layer's coordinates.
    ///
    /// The sidebar's cards live in a popup's own HWND, so their bounds are not in
    /// this tree at all. Screen coordinates are the only shared frame: both corners
    /// go through <see cref="Visual.PointFromScreen"/>, which also takes the two
    /// windows' DPI apart without the sizes having to be scaled by hand - the
    /// sidebar and the player can sit on different monitors.
    /// </summary>
    internal Rect FromScreen(Point topLeft, Point bottomRight)
        => new(PointFromScreen(topLeft), PointFromScreen(bottomRight));

    private static Brush Theme(string key, Color fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}
