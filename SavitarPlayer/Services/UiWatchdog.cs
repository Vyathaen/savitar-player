using System.Windows.Threading;

namespace SavitarPlayer.Services;

/// <summary>
/// Records UI-thread stalls in app.log. A freeze the user can feel has to be
/// visible in the diagnostics too: this timer cannot tick while the dispatcher
/// is blocked, so the gap between two ticks is the length of the block. The
/// phase names the work that was in flight, which is what turns "it froze for a
/// few seconds" into a path that can be fixed instead of guessed at.
///
/// A stall that is reported this way was a blocked dispatcher, not a slow
/// operation running off the UI thread - the distinction the log could not make
/// before, so "the video froze" and "opening took three seconds" looked the same.
/// </summary>
public static class UiWatchdog
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(700);

    private static DispatcherTimer? _timer;
    private static DateTime _last;
    private static volatile string _phase = "idle";

    public static void Start()
    {
        if (_timer is not null)
            return;

        _last = DateTime.UtcNow;
        // Background priority: it only runs when nothing more important is
        // waiting, so the measurement is "the app could not answer", which is
        // exactly what the user experiences.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Tick };
        _timer.Tick += (_, _) => Sample();
        _timer.Start();
    }

    /// <summary>Names the work about to run, so a stall says which path blocked
    /// rather than only how long it blocked for.</summary>
    public static void Phase(string phase) => _phase = phase;

    private static void Sample()
    {
        var now = DateTime.UtcNow;
        var gap = now - _last;
        _last = now;
        if (gap >= Threshold)
            AppLog.Write($"ui stall: {gap.TotalMilliseconds:0} ms during {_phase}");
    }
}
