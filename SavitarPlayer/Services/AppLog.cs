using System.IO;

namespace SavitarPlayer.Services;

/// <summary>Small append-only diagnostics log for playback lifecycle issues.</summary>
public static class AppLog
{
    private static readonly object Gate = new();

    /// <summary>Full path of the log, for the diagnostics snapshot.</summary>
    public static string FilePath => Path.Combine(AppPaths.Folder, "app.log");

    /// <summary>
    /// Appends one line. Every message passes <see cref="LogSafe"/> first, so the
    /// file this writes never holds a media file name, a profile path, a machine
    /// name or an address - the log is something a user may hand to a stranger in
    /// a bug report without reading it first.
    /// </summary>
    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} {LogSafe.Text(message)}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never break playback.
        }
    }

    /// <summary>Removes the diagnostics log so the next session starts clean.</summary>
    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch
        {
            // Diagnostics must never break playback.
        }
    }
}
