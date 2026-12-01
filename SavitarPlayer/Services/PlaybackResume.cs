namespace SavitarPlayer.Services;

/// <summary>
/// How an unpause attempt ended. The caller restarts mpv on
/// <see cref="Unresponsive"/> and leaves a still-paused player alone: a write mpv
/// answered but did not act on is the race the retry exists for, while no answer
/// at all is a player that has to be started again (0.60.79).
/// </summary>
public enum ResumeOutcome
{
    NotNeeded,
    Confirmed,
    StillPaused,
    Unresponsive
}

/// <summary>
/// Every mpv start, including the one behind a settings switch, launches with
/// <c>--pause=yes</c> so the file loads without the audio running ahead of a
/// picture that does not exist yet. The player is then asked to start.
///
/// That one write is not a guarantee. A frame-generation filter holds mpv's
/// player thread while it initialises - at 4K that is seconds - and a property
/// write that lands in the middle of it expires on the client's two-second
/// write lock and is silently dropped. The result was a frozen picture at
/// 00:00 with the app convinced it was playing: nothing presented, nothing
/// dropped, GPU idle, and the drop box reading smooth (0.59.1). Retrying the
/// unpause until mpv says it took it is what closes that hole.
/// </summary>
public static class PlaybackResume
{
    /// <summary>Unpause writes allowed before the start is called failed.</summary>
    public const int MaxAttempts = 8;

    /// <summary>
    /// How long one unpause write waits for mpv's reply. Five seconds, not the
    /// ten a command gets by default: a healthy player answers <c>pause</c> in
    /// milliseconds, and the tester's 0.60.78 log shows three full timeouts plus
    /// their reads spent on one wedged process, which is 52 s of a picture that
    /// had already stopped (0.60.79).
    /// </summary>
    public const double UnpauseWriteSeconds = 5;

    /// <summary>
    /// Unreadable <c>pause</c> reads allowed before the player is called
    /// unresponsive. One is a write that raced a filter still initialising; two
    /// mean the property is not being answered at all.
    /// </summary>
    public const int MaxUnreadableReads = 2;

    /// <summary>
    /// True when mpv stopped answering rather than answering "still paused".
    /// The retry loop must not treat the two as the same fault: one is a filter
    /// that swallowed a write and is fixed by writing again, the other costs a
    /// full timeout per attempt and is only fixed by a new process.
    /// </summary>
    public static bool IsUnresponsive(Exception error) => MpvClient.IsUnresponsive(error);

    /// <summary>
    /// True when the app wants a picture and mpv has not confirmed it is
    /// running. An unreadable <c>pause</c> counts as unconfirmed: an
    /// unresponsive player is exactly the case the retry exists for.
    /// </summary>
    public static bool NeedsUnpause(bool wantsToPlay, bool? mpvPaused)
        => wantsToPlay && mpvPaused != false;

    /// <summary>
    /// Grows from 150 ms to 2 s, so an ordinary write that simply raced the
    /// load is retried at once and a filter still compiling is not spammed.
    /// </summary>
    public static TimeSpan DelayFor(int attempt)
        => TimeSpan.FromMilliseconds(Math.Min(2000, 150 * (1 << Math.Clamp(attempt, 0, 4))));

    /// <summary>
    /// Whether a settings restart should come back playing.
    ///
    /// <c>--keep-open=yes</c> makes mpv pause itself on the last frame, so a
    /// switch made once a file has run out reads <c>pause=true</c> from a player
    /// the user never stopped. Taking that at face value reopened the file at
    /// 00:00 - the near-end position is clamped back to the start - and kept the
    /// pause, so the picture sat frozen until Play was pressed (0.59.2). The
    /// end of a file is therefore not a pause: it comes back playing, and the
    /// clamp turns it into a replay from the start.
    ///
    /// Anything else is a pause the user asked for and is left alone. The two
    /// pause sources are checked separately because they go stale in opposite
    /// directions: mpv keeps <c>pause=true</c> after an unpause that never
    /// landed, and the app's own flag is what the user actually pressed.
    /// </summary>
    public static bool PlayAfterRestart(bool appPaused, bool? mpvPaused, bool atEnd)
        => atEnd || !appPaused || mpvPaused == false;

    /// <summary>
    /// Whether a seek holds playback and has to bring it back afterwards.
    ///
    /// A generating mode rebuilds its filter chain across an exact seek, so the
    /// sound would run on while the picture is still starting; Off has nothing
    /// to rebuild and has never needed the hold. A seek made while the viewer is
    /// paused is just a new frame position - it must not start playback, or the
    /// pause button would be undone by dragging the timeline (0.60.2).
    /// </summary>
    public static bool HoldAcrossSeek(bool generating, bool paused)
        => generating && !paused;

    /// <summary>
    /// The log line for an unpause write that threw, or null when there is
    /// nothing to report.
    ///
    /// 0.59.1 explained the frozen picture as this exact write expiring on
    /// <c>MpvClient</c>'s two-second lock while a frame-generation filter held
    /// mpv's player thread - but the catch around it discarded the exception, so
    /// every run since has only implied the cause. The line this returns is what
    /// turns the next recurrence into evidence: the exception's own type and
    /// message, because a lock timeout and a dead pipe are different faults that
    /// used to look identical from the outside.
    ///
    /// A start that asked to stay paused has no picture to lose and the failed
    /// write changed nothing - mpv was already launched with <c>--pause=yes</c> -
    /// so it reports nothing. The same line covers every unpause write: the one
    /// after a start and every attempt the retry loop makes after it or after a
    /// seek, because the fault and the evidence are identical.
    /// </summary>
    public static string? DescribeUnpauseFailure(bool wantsToPlay, Exception error)
        => wantsToPlay
            ? "unpause write failed (" + error.GetType().Name + ": " + error.Message +
              ") - a dropped write goes back to the retry loop, a timeout restarts mpv"
            : null;
}
