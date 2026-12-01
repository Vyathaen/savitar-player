using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using SavitarPlayer.Services;

namespace SavitarPlayer.Controls;

/// <summary>Windows 11-flavoured motion for the player's controls: a hover glow
/// on every button, a press that sinks the control into the surface, a fade for
/// windows and dialogs, and a persistent glow for a mode that is switched on.
///
/// Everything here is driven by class handlers rather than per-template XAML, so
/// a button added anywhere - title bar, playback bar, sidebar card, export
/// dialog - animates without being listed anywhere. Two rules keep it native:
/// motion is skipped entirely when Windows' "Animate controls and elements
/// inside windows" setting is off (<see cref="SystemParameters.ClientAreaAnimation"/>),
/// and the press effect only changes a render transform, never layout, so no
/// control moves its neighbours or loses its hit-test geometry.
///
/// The glow is a zero-offset <see cref="DropShadowEffect"/> whose blur and
/// opacity are animated, allocated on first hover and detached again when it has
/// faded out, so idle buttons carry no effect at all.</summary>
public static class UiFx
{
    /// <summary>The mark's violet: the glow, the switch's on-track and the
    /// selection fill all use it, so the app reads as the badge does (0.60.58).</summary>
    private static Color Accent => ThemeService.Color("accent");
    private static Color Danger => ThemeService.Color("danger");

    private const double HoverBlur = 18;
    private const double HoverOpacity = 0.72;
    private const double LockedBlur = 22;
    private const double LockedOpacity = 0.9;

    private static readonly Duration GlowIn = new(TimeSpan.FromMilliseconds(140));
    private static readonly Duration GlowOut = new(TimeSpan.FromMilliseconds(240));
    private static readonly Duration PressDown = new(TimeSpan.FromMilliseconds(90));
    private static readonly Duration PressUp = new(TimeSpan.FromMilliseconds(170));
    private static readonly Duration SwitchSlide = new(TimeSpan.FromMilliseconds(190));
    private static readonly Duration GlyphSwap = new(TimeSpan.FromMilliseconds(170));

    /// <summary>How far a hovered button lifts. Small on purpose: it is feedback
    /// for the pointer, not an invitation to look at the button (0.60.53).</summary>
    private const double HoverScale = 1.02;

    /// <summary>A switch held off by a mode above it: Low Power Mode gives up the
    /// enhancement chain, and the switch has to say what is running, not what is
    /// stored. The setting itself is untouched (0.60.62).</summary>
    private static readonly DependencyProperty HeldOffProperty =
        DependencyProperty.RegisterAttached("HeldOff", typeof(bool), typeof(UiFx),
            new PropertyMetadata(false));

    /// <summary>Paints a switch as off, or back to its own state, without touching
    /// <c>IsChecked</c> - for a feature another mode is holding down.</summary>
    public static void SetHeldOff(ToggleButton toggle, bool held)
    {
        if (toggle.GetValue(HeldOffProperty) is bool current && current == held)
            return;

        toggle.SetValue(HeldOffProperty, held);
        AnimateSwitch(toggle, animate: false);
    }

    /// <summary>Set on a switch's track once it has a size watcher, so a switch
    /// that is measured late still places its thumb (0.60.60).</summary>
    private static readonly DependencyProperty SwitchSizedProperty =
        DependencyProperty.RegisterAttached("SwitchSized", typeof(bool), typeof(UiFx),
            new PropertyMetadata(false));

    // Read from the palette when a switch is painted, never cached: a theme
    // change has to reach switches that already exist, and a captured Color
    // would keep the old theme until the control was rebuilt.
    private static Color SwitchTrackOff => ThemeService.Color("pressed");
    private static Color SwitchThumbOff => ThemeService.Color("textMuted");
    /// <summary>The theme's second colour. The thumb is a surface, not a label,
    /// so this is what the white became (0.60.58).</summary>
    private static Color SwitchThumbOn => ThemeService.Color("gold");

    /// <summary>Per-control animation state, kept in an attached property so
    /// nothing is registered in a static dictionary that would outlive the
    /// control.</summary>
    private sealed class FxState
    {
        public DropShadowEffect? Glow;
        public ScaleTransform? Scale;
        public TranslateTransform? Move;
        public bool Pressed;
        public bool Hovered;
        public bool Locked;
    }

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(FxState), typeof(UiFx), new PropertyMetadata(null));

    private static FxState State(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is FxState existing)
            return existing;

        var created = new FxState();
        element.SetValue(StateProperty, created);
        return created;
    }

    /// <summary>Hooks the button classes once per process. RepeatButton is left
    /// out on purpose: it is the slider track, where a glow and a sink would
    /// fight the drag.</summary>
    public static void Register()
    {
        foreach (var type in new[] { typeof(Button), typeof(ToggleButton), typeof(RadioButton) })
        {
            EventManager.RegisterClassHandler(type, Mouse.MouseEnterEvent, new MouseEventHandler(OnEnter), true);
            EventManager.RegisterClassHandler(type, Mouse.MouseLeaveEvent, new MouseEventHandler(OnLeave), true);
            EventManager.RegisterClassHandler(type, UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(OnPress), true);
            EventManager.RegisterClassHandler(type, UIElement.PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler(OnRelease), true);
            EventManager.RegisterClassHandler(type, UIElement.LostMouseCaptureEvent,
                new MouseEventHandler(OnCaptureLost), true);
        }

        // A switch's thumb slides and its track tints instead of jumping sides;
        // a checkbox's tick pops in. Both are template parts, so one handler
        // covers every switch and every checkbox in the app (0.60.53).
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.CheckedEvent,
            new RoutedEventHandler(OnToggled), true);
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.UncheckedEvent,
            new RoutedEventHandler(OnToggled), true);
        EventManager.RegisterClassHandler(typeof(ToggleButton), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnToggleLoaded), true);
    }

    private static void OnToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle)
            return;

        if (toggle is CheckBox box)
            PopCheck(box, animate: true);
        else if (toggle is RadioButton radio)
            SelectSegment(radio, animate: radio.IsLoaded);
        else
            AnimateSwitch(toggle, animate: toggle.IsLoaded);
    }

    /// <summary>A switch that was already checked when it first drew (the settings
    /// were applied before its template existed) needs its finished state, not a
    /// slide from off to on.</summary>
    private static void OnToggleLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle)
            return;

        if (toggle is CheckBox box)
            PopCheck(box, animate: false);
        else if (toggle is RadioButton radio)
            SelectSegment(radio, animate: false);
        else
            AnimateSwitch(toggle, animate: false);
    }

    /// <summary>The track has been measured, so an on switch's thumb finally has
    /// somewhere to go. Runs without motion: this is catching up, not a toggle.</summary>
    private static void OnSwitchTrackSized(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement track && track.TemplatedParent is ToggleButton toggle)
            AnimateSwitch(toggle, animate: false);
    }

    /// <summary>
    /// Crossfades a segmented control's selection: the fill slides from transparent
    /// to accent under the label and the label's own colour follows it, with no
    /// layout change - the fill is a template part sitting on top of the button's
    /// surface, not a background swap that snaps (0.60.57).
    /// </summary>
    private static void SelectSegment(RadioButton radio, bool animate)
    {
        // A radio button in some other style has no selection part and keeps its
        // own triggers.
        if (Part(radio, "Sel") is null)
            return;

        Select(radio, radio.IsChecked == true, animate, Accent, Colors.White,
            ThemeService.Color("textMuted"));
    }

    /// <summary>The one place a selected pill's colours are written, so the fill,
    /// the edge and the label crossfade together instead of the fill snapping and
    /// the label following a frame later (0.60.57).</summary>
    public static void Select(Control owner, bool on, bool animate, Color fill, Color onText, Color offText,
        Color? edge = null)
    {
        var selected = Part(owner, "Sel");
        if (selected is not null)
        {
            // Off is the same colour at zero alpha rather than a transparent brush,
            // so the crossfade has a colour to leave from.
            var offFill = Color.FromArgb(0, fill.R, fill.G, fill.B);
            Tint(selected, on ? fill : offFill, animate && MotionEnabled);

            if (edge is Color edgeColor && selected is Border border)
            {
                var offEdge = Color.FromArgb(0, edgeColor.R, edgeColor.G, edgeColor.B);
                TintEdge(border, on ? edgeColor : offEdge, animate && MotionEnabled);
            }
        }

        TintText(owner, on ? onText : offText, animate && MotionEnabled);
    }

    /// <summary>The border brush of a pill, crossfaded the same way its fill is.</summary>
    private static void TintEdge(Border border, Color color, bool animate)
    {
        if (!animate)
        {
            border.BorderBrush = new SolidColorBrush(color);
            return;
        }

        var from = border.BorderBrush is SolidColorBrush current ? current.Color : color;
        var brush = new SolidColorBrush(from);
        border.BorderBrush = brush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, SwitchSlide)
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>Moves a control's label to a colour through its own brush. The brush
    /// in <see cref="Control.Foreground"/> is usually a shared resource, so it is
    /// copied before its colour is animated; animating the resource itself would
    /// repaint every control that uses it.</summary>
    private static void TintText(Control control, Color color, bool animate)
    {
        var current = control.Foreground as SolidColorBrush;
        var brush = new SolidColorBrush(current?.Color ?? color);
        control.Foreground = brush;

        if (!animate)
        {
            brush.Color = color;
            return;
        }

        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(color, new Duration(TimeSpan.FromMilliseconds(190)))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
            });
    }

    /// <summary>
    /// Slides the thumb and tints the track and the thumb. The template no longer
    /// switches the thumb's alignment (which snapped) and no longer sets the two
    /// colours on IsChecked: this is the one place a switch's on/off appearance is
    /// written, so it can be the same thing at rest and in motion.
    /// </summary>
    private static void AnimateSwitch(ToggleButton toggle, bool animate)
    {
        var track = Part(toggle, "Track");
        var thumb = Part(toggle, "Thumb");
        if (track is null || thumb is null)
            return;

        // A switch inside a card is often checked and painted before its track has
        // been measured, and then there is no travel to travel: the colour said on
        // and the thumb stayed at the left, the state off draws - the one mismatch
        // nobody could read (0.60.60). The track's own size is the moment it can be
        // placed, so it tells us when that happens.
        if (track.GetValue(SwitchSizedProperty) is not true)
        {
            track.SetValue(SwitchSizedProperty, true);
            track.SizeChanged += OnSwitchTrackSized;
        }

        var on = toggle.IsChecked == true && toggle.GetValue(HeldOffProperty) is not true;
        var travel = Math.Max(0, track.ActualWidth - thumb.ActualWidth - 6);

        if (thumb.RenderTransform is not TranslateTransform slide)
        {
            slide = new TranslateTransform();
            thumb.RenderTransform = slide;
        }

        var moving = animate && MotionEnabled && travel > 0;
        var target = on ? travel : 0.0;
        if (travel > 0 || !on)
        {
            if (moving)
            {
                slide.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(target, SwitchSlide)
                    {
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
                    });
            }
            else
            {
                slide.BeginAnimation(TranslateTransform.XProperty, null);
                slide.X = target;
            }
        }

        Tint(track, on ? Accent : SwitchTrackOff, moving);
        Tint(thumb, on ? SwitchThumbOn : SwitchThumbOff, moving);
    }

    /// <summary>Pops a checkbox's tick in: scale and fade together, which reads as
    /// the box being ticked rather than the glyph appearing.</summary>
    private static void PopCheck(CheckBox box, bool animate)
    {
        var check = Part(box, "Check");
        if (check is null)
            return;

        if (!animate || !MotionEnabled || box.IsChecked != true)
        {
            check.BeginAnimation(UIElement.OpacityProperty, null);
            check.Opacity = 1;
            if (check.RenderTransform is ScaleTransform previous)
            {
                previous.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                previous.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                previous.ScaleX = previous.ScaleY = 1;
            }

            return;
        }

        var scale = new ScaleTransform(0.45, 0.45);
        check.RenderTransformOrigin = new Point(0.5, 0.5);
        check.RenderTransform = scale;
        check.Opacity = 0;

        var ease = new SineEase { EasingMode = EasingMode.EaseOut };
        check.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, SwitchSlide) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, SwitchSlide) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, SwitchSlide) { EasingFunction = ease });
    }

    /// <summary>A template part by name, or null for a control that does not have
    /// one - a segmented radio button, a mode button, any plain button.</summary>
    private static FrameworkElement? Part(Control control, string name)
    {
        try
        {
            control.ApplyTemplate();
            return control.Template?.FindName(name, control) as FrameworkElement;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Moves a solid fill to a colour, crossfading while motion is on.</summary>
    private static void Tint(FrameworkElement element, Color color, bool animate)
    {
        if (element is not Border border)
            return;

        if (!animate)
        {
            border.Background = new SolidColorBrush(color);
            return;
        }

        var from = border.Background is SolidColorBrush current ? current.Color : color;
        var brush = new SolidColorBrush(from);
        border.Background = brush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, SwitchSlide)
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>
    /// Crossfades one glyph out of a button while another takes its place, each
    /// turning a little as it goes - the play triangle swings out and the pause
    /// bars swing in (0.60.53).
    ///
    /// The first call for a pair is the state it is already in and lands without
    /// motion, so a refresh that runs on every property change only animates when
    /// the glyph really changes.
    /// </summary>
    public static void ShowGlyph(FrameworkElement? show, FrameworkElement? hide, int milliseconds = 170)
    {
        if (show is null || hide is null || ReferenceEquals(show, hide))
            return;

        if (show.GetValue(GlyphProperty) is not bool alreadyShowing)
        {
            show.Opacity = 1;
            hide.Opacity = 0;
            show.SetValue(GlyphProperty, true);
            hide.SetValue(GlyphProperty, false);
            return;
        }

        if (alreadyShowing)
            return;

        show.SetValue(GlyphProperty, true);
        hide.SetValue(GlyphProperty, false);

        if (!MotionEnabled)
        {
            show.Opacity = 1;
            hide.Opacity = 0;
            return;
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
        var ease = new SineEase { EasingMode = EasingMode.EaseOut };
        Spin(show, 1, 1, 0, duration, ease);
        Spin(hide, 0, 0.55, -70, duration, ease);
    }

    private static readonly DependencyProperty GlyphProperty =
        DependencyProperty.RegisterAttached("GlyphShowing", typeof(bool), typeof(UiFx), new PropertyMetadata(null));

    private static void Spin(FrameworkElement glyph, double opacity, double scale, double degrees,
        Duration duration, IEasingFunction ease)
    {
        var turn = new RotateTransform(degrees);
        var zoom = new ScaleTransform(scale, scale);
        glyph.RenderTransformOrigin = new Point(0.5, 0.5);
        glyph.RenderTransform = new TransformGroup { Children = { zoom, turn } };

        glyph.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(opacity, duration) { EasingFunction = ease });
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
        turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, duration) { EasingFunction = ease });
    }

    private static void OnEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsEnabled)
            return;

        var state = State(element);
        state.Hovered = true;
        if (!state.Locked)
            Glow(element, state, true);
        Sink(element, state, state.Pressed);
    }

    private static void OnLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        var state = State(element);
        state.Hovered = false;
        if (!state.Locked)
            Glow(element, state, false);
        Sink(element, state, state.Pressed);
    }

    private static void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || !element.IsEnabled)
            return;
        Sink(element, State(element), true);
    }

    private static void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement element)
            Sink(element, State(element), false);
    }

    private static void OnCaptureLost(object sender, MouseEventArgs e)
    {
        // A drag that ends outside the button never raises its own release, and
        // the control must not stay sunk.
        if (sender is FrameworkElement element)
            Sink(element, State(element), false);
    }

    /// <summary>Fades a button's glow in or out. The effect is attached only
    /// while it can be seen and removed again once it has faded, so the render
    /// cost sits on the one control under the pointer.</summary>
    private static void Glow(FrameworkElement element, FxState state, bool on)
    {
        if (on)
        {
            state.Glow ??= new DropShadowEffect
            {
                ShadowDepth = 0,
                Direction = 270,
                Opacity = 0,
                BlurRadius = 0,
                Color = GlowColor(element),
            };
            state.Glow.Color = GlowColor(element);
            element.Effect = state.Glow;
        }

        if (state.Glow is not { } effect)
            return;

        if (!MotionEnabled)
        {
            // Without motion the glow is still a state the control can be in,
            // so it is applied and removed instantly rather than never.
            effect.BlurRadius = on ? HoverBlur : 0;
            effect.Opacity = on ? HoverOpacity : 0;
            if (!on && !state.Locked && ReferenceEquals(element.Effect, effect))
                element.ClearValue(UIElement.EffectProperty);
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var blur = new DoubleAnimation(on ? HoverBlur : 0, on ? GlowIn : GlowOut) { EasingFunction = ease };
        var opacity = new DoubleAnimation(on ? HoverOpacity : 0, on ? GlowIn : GlowOut) { EasingFunction = ease };
        if (!on)
        {
            opacity.Completed += (_, _) =>
            {
                if (state.Locked || effect.Opacity > 0.001)
                    return;
                if (ReferenceEquals(element.Effect, effect))
                    element.ClearValue(UIElement.EffectProperty);
            };
        }

        effect.BeginAnimation(DropShadowEffect.BlurRadiusProperty, blur);
        effect.BeginAnimation(DropShadowEffect.OpacityProperty, opacity);
    }

    /// <summary>A glow that stays on while a mode is active - Trim Mode's
    /// scissors - and survives the pointer leaving the button. Hover glow is
    /// suppressed for as long as it is locked, so the two cannot fight.</summary>
    public static void SetPersistentGlow(FrameworkElement? element, bool on)
    {
        if (element is null)
            return;

        var state = State(element);
        state.Locked = on;
        if (!on)
        {
            // Fade out only if the pointer is not still on the button.
            if (!element.IsMouseOver)
                Glow(element, state, false);
            return;
        }

        state.Glow ??= new DropShadowEffect { ShadowDepth = 0, Direction = 270 };
        state.Glow.Color = GlowColor(element);
        element.Effect = state.Glow;

        if (!MotionEnabled)
        {
            state.Glow.BlurRadius = LockedBlur;
            state.Glow.Opacity = LockedOpacity;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        state.Glow.BeginAnimation(DropShadowEffect.BlurRadiusProperty,
            new DoubleAnimation(LockedBlur, GlowIn) { EasingFunction = ease });
        state.Glow.BeginAnimation(DropShadowEffect.OpacityProperty,
            new DoubleAnimation(LockedOpacity, GlowIn) { EasingFunction = ease });
    }

    /// <summary>One scale/offset target for the pointer's state: held sinks the
    /// control, hovering lifts it a hair, and leaving puts it back. The hover lift
    /// is what makes every button in the app answer the pointer, including the ones
    /// with no card of their own (0.60.53).</summary>
    private static void Sink(FrameworkElement element, FxState state, bool down)
    {
        state.Pressed = down;
        Lift(element, state);
    }

    private static void Lift(FrameworkElement element, FxState state)
    {
        if (state.Scale is null)
        {
            // Buttons carry an identity MatrixTransform on some themes, so the
            // test is whether the transform does anything, not whether it is
            // there. A control that really is positioned by its transform
            // (a rotated chevron) keeps it and gets the glow without the sink.
            var existing = element.RenderTransform;
            if (existing is not null && !existing.Value.IsIdentity)
                return;

            state.Scale = new ScaleTransform(1, 1);
            state.Move = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(state.Scale);
            group.Children.Add(state.Move);
            element.RenderTransform = group;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }

        // A button that shows a word is lifted by its offset only. WPF drops
        // ClearType for text under a scale transform and re-rasterises it as the
        // scale animates, which at 150 % reads as the label shimmering - so the
        // 2 % lift stays on glyph buttons and chips, where nothing is softened
        // (0.60.57).
        var labelled = ShowsLabel(element);
        var scale = labelled ? 1.0 : state.Pressed ? 0.955 : state.Hovered ? HoverScale : 1.0;
        var offset = state.Pressed ? 1.5 : 0.0;
        var down = state.Pressed;
        if (!MotionEnabled)
        {
            state.Scale!.ScaleX = scale;
            state.Scale.ScaleY = scale;
            state.Move!.Y = offset;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = down ? PressDown : PressUp;
        state.Scale!.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(scale, duration) { EasingFunction = ease });
        state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(scale, duration) { EasingFunction = ease });
        state.Move!.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(offset, duration) { EasingFunction = ease });
    }

    /// <summary>True when the control's visual tree contains real text - three or
    /// more characters with a letter in them - rather than one glyph from the icon
    /// font. Content can be a string, a label "Open File" and a glyph, so the tree
    /// is what is asked, not the Content property.</summary>
    private static bool ShowsLabel(FrameworkElement element)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(element);

        var visited = 0;
        while (pending.Count > 0 && visited++ < 48)
        {
            var node = pending.Pop();
            if (node is TextBlock block && block.Text.Length > 2 && HasLetter(block.Text))
                return true;

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                pending.Push(VisualTreeHelper.GetChild(node, i));
        }

        return false;
    }

    private static bool HasLetter(string text)
    {
        foreach (var c in text)
        {
            if (char.IsLetter(c) && c < 0xE000)
                return true;
        }

        return false;
    }

    /// <summary>The accent for everything except the title bar's close button,
    /// which already turns red and would look wrong with a purple halo.</summary>
    private static Color GlowColor(FrameworkElement element)
    {
        if (element is Button { Style: Style style } &&
            Application.Current?.TryFindResource("CloseButtonStyle") is Style close &&
            ReferenceEquals(style, close))
        {
            return Danger;
        }

        return Accent;
    }

    /// <summary>Animations follow the system's visual-effects setting rather
    /// than its "Animation effects" switch on its own. That switch is off on
    /// plenty of gaming machines where the desktop still animates, and a player
    /// whose controls give no feedback at all reads as broken; "best
    /// performance" (visual effects off entirely) still means no motion.</summary>
    private static bool MotionEnabled => SystemParameters.UIEffects;

    /// <summary>Per-element record of the last visibility an element was seen
    /// in, so a reveal can fire on the Collapsed → Visible edge rather than on
    /// every refresh. <see cref="HiddenAt"/> is what a mode switch needs: the
    /// refresh runs several times while one switch is being applied (once with
    /// the new mode, again from the restart path), and a row that blinks back
    /// for 80 ms before it collapses for good must not fade at all.</summary>
    private sealed class ShowRecord
    {
        public bool Visible;
        public int HiddenAt;
    }

    private static readonly DependencyProperty ShownProperty =
        DependencyProperty.RegisterAttached("Shown", typeof(ShowRecord), typeof(UiFx), new PropertyMetadata(null));

    /// <summary>How long an element must have been hidden before its next
    /// appearance is treated as something the viewer asked for.</summary>
    private const int SettleBeforeReveal = 250;

    /// <summary>
    /// Brings an element on screen with a short fade, and optionally a few pixels
    /// of travel, instead of letting it snap into place: a card row that appears
    /// when a mode changes, a tab's list, the line that names the running engine.
    ///
    /// Layout is never animated. The travel is a <see cref="TranslateTransform"/> on
    /// the element's render transform, which is cleared again when the fade ends,
    /// so the element's hit-testing and its neighbours are exactly where they were
    /// - and a control that already carries a real transform (a rotated chevron)
    /// keeps it and gets the fade alone. Nothing runs when the system's visual
    /// effects are off.
    /// </summary>
    /// <summary>
    /// Drives one layout number along the app's motion curve and reports every
    /// rendered frame, for motion that has to reach something a storyboard cannot
    /// touch. The sidebar column is the case: the same number is the backdrop's
    /// width, the picture's left inset and the flyout's offset, and every step has
    /// to arrive at the video host as a resize so mpv refits the film
    /// (<c>docs/benchmarks/2026-11-26-sidebar-push-geometry.md</c> measures that
    /// fit). A storyboard on <c>Width</c> would animate one of the three and leave
    /// the other two to a second source of truth.
    ///
    /// Sine ease-out, the same shape <see cref="Reveal"/> uses. With motion off the
    /// end value lands in one call, so the column simply snaps.
    /// </summary>
    /// <param name="minIntervalMs">Shortest gap between two applied steps. The
    /// column push drives a resize of the video's own window, so it is throttled
    /// to the rate the video can be redrawn at: on a 144 Hz display
    /// <see cref="CompositionTarget.Rendering"/> fires two to three times per video
    /// frame, and 144 resizes a second made mpv reconfigure faster than it could
    /// draw, so it coalesced them and the picture jumped at the end while the
    /// panel slid (measured 2026-11-26). The push then passes its own
    /// <c>SidebarStepMs</c>, measured down from 12 to 7 ms on 2026-11-27; this
    /// default is what the fullscreen bars use, which carry no layout. The value
    /// only filters ticks that are already being delivered: on a 60 Hz display the
    /// ticks are 16.7 ms apart, so any floor below that steps once per tick whatever
    /// it is set to, and a UI thread that cannot keep up thins the steps out by
    /// delivering ticks late rather than by being told to.</param>
    public static IDisposable Ramp(double from, double to, int milliseconds,
        Action<double> apply, Action? done = null, double minIntervalMs = 12)
    {
        if (!MotionEnabled || milliseconds <= 0 || Math.Abs(to - from) < 0.01)
        {
            apply(to);
            done?.Invoke();
            return new FinishedRamp();
        }

        var ease = new SineEase { EasingMode = EasingMode.EaseOut };
        var clock = Stopwatch.StartNew();
        var handle = new RampHandle();
        var last = double.NegativeInfinity;
        EventHandler tick = null!;
        tick = (_, _) =>
        {
            if (handle.Stopped)
                return;

            var elapsed = clock.Elapsed.TotalMilliseconds;
            var t = Math.Clamp(elapsed / milliseconds, 0.0, 1.0);
            if (t < 1 && elapsed - last < minIntervalMs)
                return;
            last = elapsed;
            apply(from + (to - from) * ease.Ease(t));
            if (t < 1)
                return;

            handle.Dispose();
            done?.Invoke();
        };
        handle.Detach = () => CompositionTarget.Rendering -= tick;
        CompositionTarget.Rendering += tick;
        return handle;
    }

    private sealed class FinishedRamp : IDisposable
    {
        public void Dispose()
        {
        }
    }

    /// <summary>A running ramp: disposing it stops the per-frame callback without
    /// running <c>done</c>, so a reopened sidebar cancels the close instead of
    /// closing itself.</summary>
    private sealed class RampHandle : IDisposable
    {
        public bool Stopped { get; private set; }
        public Action? Detach { get; set; }

        public void Dispose()
        {
            if (Stopped)
                return;
            Stopped = true;
            Detach?.Invoke();
        }
    }

    public static void Reveal(FrameworkElement? element, int milliseconds = 150,
        double fromX = 0, double fromY = 0)
    {
        if (element is null)
            return;

        if (!MotionEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            return;
        }

        AppLog.Write($"ui: reveal {Describe(element)} ({milliseconds} ms)");
        var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));

        // A sine ease-out, not a cubic one: a cubic is front-loaded enough that
        // 150 ms of it crosses 0.9 opacity in 80 ms, which the eye reads as a
        // snap - measured frame by frame in 0.60.43, where the 150 ms row fade
        // was indistinguishable from an instant change two frames after the
        // click.
        var ease = new SineEase { EasingMode = EasingMode.EaseOut };

        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 0;
        var fade = new DoubleAnimation(1, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);

        if (fromX == 0 && fromY == 0)
            return;

        var existing = element.RenderTransform;
        if (existing is not null && !existing.Value.IsIdentity)
            return;

        var slide = new TranslateTransform(fromX, fromY);
        element.RenderTransform = slide;
        var travel = new DoubleAnimation(0, duration) { EasingFunction = ease };
        if (fromX != 0)
            slide.BeginAnimation(TranslateTransform.XProperty, travel);
        if (fromY != 0)
            slide.BeginAnimation(TranslateTransform.YProperty, travel);
        travel.Completed += (_, _) =>
        {
            if (ReferenceEquals(element.RenderTransform, slide))
                element.ClearValue(UIElement.RenderTransformProperty);
        };
    }

    /// <summary>
    /// Pulses an element's opacity a few times to draw the eye, then leaves it at
    /// full strength. The first-launch tour uses it on the ring and arrow beside
    /// the control it is describing: the pulse grabs attention without moving
    /// anything, so the ring stays on the control and the hit-testing of the window
    /// underneath is untouched (0.60.49).
    ///
    /// The base opacity is restored when the pulse ends (<see cref="FillBehavior.Stop"/>),
    /// so a pulse interrupted by the next step cannot leave an element faded.
    ///
    /// <paramref name="milliseconds"/> is one pulse, down and back up: two pulses at
    /// 340 read as two separate blinks, 680 ms in all. Dividing the total across the
    /// pulses instead made the pair a 320 ms flicker that a 60 fps capture caught as
    /// a single dip (0.60.49).
    /// </summary>
    public static void Flash(FrameworkElement? element, int times = 2,
        int milliseconds = 340, double low = 0.35)
    {
        if (element is null)
            return;

        if (!MotionEnabled || times <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            return;
        }

        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;

        var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        var step = TimeSpan.FromMilliseconds(milliseconds / 2.0);
        var at = TimeSpan.Zero;
        for (var i = 0; i < times; i++)
        {
            at += step;
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(low, at,
                new SineEase { EasingMode = EasingMode.EaseOut }));
            at += step;
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, at,
                new SineEase { EasingMode = EasingMode.EaseIn }));
        }

        pulse.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        };
        element.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    /// <summary>
    /// Reveals an element only when it has just been shown: call it right after
    /// setting <see cref="UIElement.Visibility"/>, as often as the refresh runs.
    /// The first sighting is recorded without motion, so a card that is already
    /// open when the sidebar first draws does not flicker on every refresh.
    /// </summary>
    public static void RevealOnShow(FrameworkElement? element, int milliseconds = 200)
    {
        if (element is null)
            return;

        var visible = element.Visibility == Visibility.Visible;
        var record = element.GetValue(ShownProperty) as ShowRecord;
        if (record is null)
        {
            // First sighting: record where the element stands without motion, so
            // a card that is already open when the sidebar first draws does not
            // fade on every refresh.
            element.SetValue(ShownProperty, new ShowRecord { Visible = visible, HiddenAt = Environment.TickCount });
            return;
        }

        var appeared = visible && !record.Visible
            && unchecked(Environment.TickCount - record.HiddenAt) >= SettleBeforeReveal;
        record.Visible = visible;
        if (!visible)
            record.HiddenAt = Environment.TickCount;

        if (!appeared)
            return;

        // No travel: these are rows that appear in a card whose height just
        // changed, so the layout has already moved them. A slide on top of that
        // reads as the row moving twice in opposite directions (0.60.43).
        Reveal(element, milliseconds);
    }

    private static string Describe(FrameworkElement element)
        => string.IsNullOrEmpty(element.Name) ? element.GetType().Name : element.Name;

    /// <summary>Fades a window's contents in instead of letting them appear
    /// whole. The animation runs on the window's content, never on
    /// <see cref="Window.Opacity"/>: the player hosts the video in a child
    /// HWND, and a window that owns one cannot be faded - WPF leaves the child
    /// at the wrong alpha, so the fade either does nothing visible or dims the
    /// picture. The content is also what a launch actually shows (chrome and
    /// idle screen), so this is the layer that reads.
    ///
    /// The clock starts on the first rendered frame, not on Loaded. Startup is
    /// fast enough that a Loaded-time animation had already finished by the
    /// time the first frame was composed, which made every launch look instant.</summary>
    public static void FadeInWindow(Window window, int milliseconds = 220,
        double from = 0.985, double rise = 14)
    {
        if (!MotionEnabled || window.Content is not FrameworkElement root)
            return;

        // Fading dark chrome over a dark window is nearly invisible, so the
        // launch also settles into place: a 1.5% scale and a 14 px rise. The
        // video surface is hidden until a file opens, so no hosted child is
        // ever inside the scaled frame. A window that paints its own background
        // has nothing to fade against - the root fades onto a brush of the same
        // colour - so a card asks for a larger scale and lets the scale carry
        // the open instead (0.60.76).
        root.Opacity = 0;
        root.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(from, from);
        var slide = new TranslateTransform(0, rise);
        root.RenderTransform = new TransformGroup { Children = { scale, slide } };

        var started = false;
        DispatcherTimer? fallback = null;

        void Start()
        {
            if (started)
                return;
            started = true;
            window.ContentRendered -= OnRendered;
            fallback?.Stop();

            var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            AppLog.Write($"ui: fade-in started ({milliseconds} ms)");
            root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
            var slideIn = new DoubleAnimation(0, duration) { EasingFunction = ease };
            slideIn.Completed += (_, _) => AppLog.Write("ui: fade-in done");
            slide.BeginAnimation(TranslateTransform.YProperty, slideIn);
        }

        void OnRendered(object? sender, EventArgs e) => Start();

        window.ContentRendered += OnRendered;

        // A window must never be left invisible because the first render was
        // swallowed by a modal wait or a re-parented visual tree.
        fallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        fallback.Tick += (_, _) => Start();
        fallback.Start();
    }

    /// <summary>Starts a window's close fade and completes when it is done, so
    /// the caller can hold the window until the animation has actually been
    /// seen instead of tearing it down mid-ramp.</summary>
    public static Task FadeOutWindow(Window window, int milliseconds = 140,
        double to = 0.99, double sink = 10)
    {
        if (!MotionEnabled || !window.IsVisible || window.Content is not FrameworkElement root)
            return Task.CompletedTask;

        var done = new TaskCompletionSource();
        var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        AppLog.Write($"ui: fade-out started ({milliseconds} ms)");
        var fade = new DoubleAnimation(0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => { AppLog.Write("ui: fade-out done"); done.TrySetResult(); };

        // The mirror of the launch: sink slightly while the content fades, so
        // the close reads as motion rather than a disappearing window.
        var group = new TransformGroup();
        root.RenderTransformOrigin = new Point(0.5, 0.5);
        var slide = new TranslateTransform(0, 0);
        var scale = new ScaleTransform(1, 1);
        group.Children.Add(scale);
        group.Children.Add(slide);
        root.RenderTransform = group;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, duration) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(sink, duration) { EasingFunction = ease });

        root.BeginAnimation(UIElement.OpacityProperty, fade);
        return done.Task;
    }

    /// <summary>
    /// The settle that stands in for a window changing state. The window itself
    /// snaps in one native step, because animating its rectangle is not something
    /// this can make smooth: a single frame of a WPF window resize measured 37-63
    /// ms here (layout plus the native resize), so a 220 ms slide rendered 6-8
    /// frames and read as choppy (2026-11-27).
    ///
    /// So the content covers the step instead: it comes back from 60 % opacity and
    /// a 1.5 % scale over 170 ms. A render transform costs no layout, so this runs
    /// at the compositor's rate whatever the window is doing, and it is the same
    /// shape as the launch settle - the largest thing on screen arriving rather
    /// than appearing (0.60.76).
    /// </summary>
    /// <returns>A task that completes with the settle, so a caller that holds the
    /// video across the state change can let the picture back in when the content
    /// has finished arriving rather than half-way through it.</returns>
    /// <param name="extra">A visual in another window that belongs to this shell -
    /// the flyout is a popup with its own HWND, so the root's transform and opacity
    /// never reach it, and left alone it would sit at full strength over content
    /// that is still fading in. It gets the same opacity ramp (without the scale,
    /// which would fight its own clip).</param>
    public static Task WindowStateSettle(Window window, FrameworkElement? extra = null,
        int milliseconds = 170)
    {
        if (!MotionEnabled || window.Content is not FrameworkElement root)
            return Task.CompletedTask;

        var duration = new Duration(TimeSpan.FromMilliseconds(milliseconds));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        root.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(1, 1);
        root.RenderTransform = scale;

        AppLog.Write($"ui: window settle started ({milliseconds} ms)");
        var done = new TaskCompletionSource();
        var fade = new DoubleAnimation(1, duration)
        {
            From = 0.6,
            EasingFunction = ease
        };
        if (extra is not null)
            extra.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, duration)
            {
                From = 0.6,
                EasingFunction = ease
            });
        fade.Completed += (_, _) =>
        {
            AppLog.Write("ui: window settle done");
            done.TrySetResult();
        };
        root.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, duration)
        {
            From = 0.985,
            EasingFunction = ease
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, duration)
        {
            From = 0.985,
            EasingFunction = ease
        });

        return done.Task;
    }
}
