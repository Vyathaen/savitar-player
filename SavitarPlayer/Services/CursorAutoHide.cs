namespace SavitarPlayer.Services;

/// <summary>
/// When the pointer disappears over a film, and only then.
///
/// The rule is deliberately small because the interesting part is what it does
/// *not* allow: the pointer may be hidden only while the window has focus (so the
/// pointer in that spot really is this app's), only over the picture rather than
/// the bar, the controls or a flyout, and only after it has been perfectly still
/// for two seconds. A hidden pointer over a control the user is aiming at is
/// worse than a pointer that never hides, so the threshold is a stillness test,
/// not an idle test.
/// </summary>
public static class CursorAutoHide
{
    /// <summary>How long the pointer has to stay still before it disappears.</summary>
    public static readonly TimeSpan StillFor = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The most <c>ShowCursor</c> calls one state change may spend walking the
    /// thread's display counter to the side it wants. Two is enough when the
    /// counter has only been moved by this window; the rest is slack for the
    /// embedded player's own VO, and the ceiling is what keeps a caller that keeps
    /// undoing the change from spinning the UI thread.
    /// </summary>
    public const int MaxCounterCalls = 16;

    /// <summary>
    /// True when the display counter <c>ShowCursor</c> returns already agrees with
    /// the state being applied. The counter is a count rather than a switch - the
    /// pointer is visible while it is zero or above - so a hidden pointer needs it
    /// below zero and a visible one needs it at zero or above.
    /// </summary>
    public static bool CounterAgrees(bool hide, int counter)
        => hide ? counter < 0 : counter >= 0;

    /// <summary>
    /// True when the pointer should now be hidden: a film is open, the window is
    /// active, the pointer is over the picture, and it has not moved for
    /// <see cref="StillFor"/>.
    /// </summary>
    public static bool ShouldHide(TimeSpan still, bool pointerOverPicture, bool hasMedia, bool windowActive)
        => hasMedia && windowActive && pointerOverPicture && still >= StillFor;
}
