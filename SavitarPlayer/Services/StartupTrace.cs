using System.Diagnostics;

namespace SavitarPlayer.Services;

/// <summary>
/// Wall-clock instrumentation for the paths a user waits on: process start to
/// first frame, media open, and shutdown. Each mark is written to app.log as one
/// line so a normal session shows where the time actually goes instead of what
/// it is assumed to be. Cheap enough to leave on.
/// </summary>
public static class StartupTrace
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly long ProcessStart = GetProcessUptimeBase();

    /// <summary>Milliseconds since the process was created.</summary>
    public static long ProcessUptimeMs
    {
        get
        {
            if (ProcessStart < 0)
                return Clock.ElapsedMilliseconds;

            return Environment.TickCount64 - ProcessStart;
        }
    }

    /// <summary>Milliseconds since the first <see cref="StartupTrace"/> use.</summary>
    public static long SinceAppStartMs => Clock.ElapsedMilliseconds;

    public static void Mark(string phase)
        => AppLog.Write(
            $"timing: {phase} - {SinceAppStartMs} ms into app, {ProcessUptimeMs} ms into process");

    private static long GetProcessUptimeBase()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Environment.TickCount64 - (long)(DateTime.Now - process.StartTime).TotalMilliseconds;
        }
        catch
        {
            return -1;
        }
    }
}
