using System.Diagnostics;

namespace SavitarPlayer.Services;

/// <summary>
/// Stopping the helper programs the player starts - ffmpeg for thumbnails,
/// cropdetect, waveform and export, the speech engine, the throwaway mpv used
/// to list audio devices.
///
/// A <see cref="Process"/> is a handle, not the program: disposing it releases
/// the handle and leaves the program running, with nobody left to read its
/// pipes. Every caller here is bounded by a timeout or a cancellation, so the
/// ordinary path is "stop waiting, then make sure it is gone" - which is what
/// this does, once, instead of eleven copies of the same three lines.
/// </summary>
public static class HelperProcess
{
    /// <summary>
    /// Ends a helper that is still running, with its own children. A helper
    /// that has already exited - the usual case - is left untouched, and a
    /// helper that vanishes mid-kill is not an error.
    /// </summary>
    public static bool Terminate(Process? process)
    {
        if (process is null)
            return false;

        try
        {
            if (process.HasExited)
                return false;
        }
        catch
        {
            // No handle, or the program is gone: nothing to stop either way.
            return false;
        }

        try
        {
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex)
        {
            try { AppLog.Write("helper process: could not stop it - " + ex.Message); }
            catch { /* logging is best effort */ }
            return false;
        }
    }
}
