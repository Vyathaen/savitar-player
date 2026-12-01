using System.IO;
using System.Text;
using Microsoft.Win32;

namespace SavitarPlayer.Services;

/// <summary>
/// Leaves behind what an access violation needs: a Windows minidump of mpv, the
/// exact frame-generation script that was running, and the tail mpv printed
/// before it died.
///
/// The dump is produced by Windows Error Reporting rather than by the player:
/// a process cannot dump itself after it has exited, and attaching a debugger
/// to every playback would change the timing it is meant to measure. The
/// per-user <c>LocalDumps</c> key below asks WER to write a mini dump for
/// <c>mpv.exe</c> only. Values already present are left alone, so a user's own
/// WER configuration always wins.
/// </summary>
/// <summary>A written crash report and the dumps that already existed beside it.</summary>
public sealed record CrashReport(string Path, IReadOnlyList<string> DumpsAtWrite);

public static class CrashDumpService
{
    private const string WerKey =
        @"Software\Microsoft\Windows\Windows Error Reporting\LocalDumps";

    private const int WrittenOutputLines = 60;

    /// <summary>Where WER drops mpv's minidumps and the player writes reports.</summary>
    public static string DumpDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer",
        "dumps");

    /// <summary>
    /// Asks WER for a mini dump of mpv. A mini dump carries the faulting thread
    /// stack and the module list, which is what identifies a 0xC0000005; a full
    /// dump of a 4K player would add hundreds of megabytes of frame data.
    /// </summary>
    public static void EnsureLocalDumps()
    {
        try
        {
            Directory.CreateDirectory(DumpDirectory);
            using var key = Registry.CurrentUser.CreateSubKey(WerKey + @"\mpv.exe");
            if (key is null)
                return;

            if (key.GetValue("DumpFolder") is null)
                key.SetValue("DumpFolder", DumpDirectory, RegistryValueKind.ExpandString);
            if (key.GetValue("DumpCount") is null)
                key.SetValue("DumpCount", 5, RegistryValueKind.DWord);
            if (key.GetValue("DumpType") is null)
                key.SetValue("DumpType", 1, RegistryValueKind.DWord);
        }
        catch
        {
            // Diagnostics must never break playback; the report still says where
            // a dump would be and why none may appear.
        }
    }

    /// <summary>
/// Writes <c>crash-&lt;time&gt;-0x&lt;code&gt;.txt</c> with the exit code, the
/// generation settings in force, the dump folder and mpv's last output, and
/// copies the frame-generation script beside it. Returns the report and the
/// dumps that already existed, or null when even the report could not be
/// written.
/// </summary>
    public static CrashReport? WriteCrashReport(
        int exitCode,
        AppSettings? settings,
        string appLogPath,
        string? mpvOutput)
    {
        try
        {
            Directory.CreateDirectory(DumpDirectory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var reportPath = Path.Combine(
                DumpDirectory, $"crash-{stamp}-0x{unchecked((uint)exitCode):X8}.txt");

            var text = new StringBuilder();
            text.AppendLine("Savitar Player mpv crash report");
            text.AppendLine("written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            text.AppendLine("exit-code: " + exitCode +
                            " (0x" + unchecked((uint)exitCode).ToString("X8") + ")");
            text.AppendLine("dump-folder: " + DumpDirectory);
            text.AppendLine("dump-note: Windows Error Reporting writes a mini dump " +
                            "for mpv.exe when it finishes; a dump may take a few seconds " +
                            "to appear, and none appears when WER LocalDumps is disabled.");
            text.AppendLine();

            if (settings is not null)
            {
                text.AppendLine("smooth-motion: " + settings.SmoothMotion);
                text.AppendLine("rife: scale=" + settings.RifeScale.ToString("0.00") +
                                " rate=" + settings.RifeRatePreset);
                text.AppendLine("svpflow: gpu=" + settings.SvpFlowUseGpu +
                                " scale=" + settings.SvpFlowScale.ToString("0.00") +
                                " rate=" + settings.SvpFlowRatePreset);
                text.AppendLine("hardware-decoding: " + settings.HardwareDecoding);
                text.AppendLine("hdr-mode: " + settings.HdrMode +
                                " profile=" + settings.HdrDisplay);
                text.AppendLine();
            }

            text.AppendLine("frame-generation.vpy: " + CopyFrameGenerationScript(stamp, reportPath));
            text.AppendLine();
            text.AppendLine("--- dumps in this folder ---");
            var dumps = Directory.GetFiles(DumpDirectory, "*.dmp");
            if (dumps.Length == 0)
                text.AppendLine("(none yet - Windows Error Reporting writes it a moment " +
                                "after mpv exits)");
            else
                foreach (var dump in dumps)
                    text.AppendLine($"{Path.GetFileName(dump)}  {new FileInfo(dump).Length} B  " +
                                    File.GetLastWriteTime(dump).ToString("yyyy-MM-dd HH:mm:ss"));
            text.AppendLine();
            text.AppendLine("--- mpv output (last " + WrittenOutputLines + " lines) ---");
            text.AppendLine(string.IsNullOrWhiteSpace(mpvOutput) ? "(none captured)" : mpvOutput);
            text.AppendLine();
            text.AppendLine("--- app log tail ---");
            text.AppendLine(ReadLogTail(appLogPath, WrittenOutputLines));

            // Same rule as app.log and diagnostics.txt: this file is written to be
            // handed over, and it carries the settings, the frame-generation script's
            // path and mpv's own last lines - which print the media path verbatim. It
            // bypasses AppLog, so the filter has to be applied here or the one file a
            // crash report is built from is the one file that leaks (2026-11-30).
            File.WriteAllText(reportPath, LogSafe.Text(text.ToString()), new UTF8Encoding(false));
            return new CrashReport(reportPath, dumps);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Waits for the mini dump the report had to leave out, then names it in the
    /// report. WER writes it after the process is gone, so a report written the
    /// instant mpv dies can never carry the one line that says which module
    /// faulted - the tester's 2026-11-27 report says "(none yet)" and lost the
    /// faulting module to that race. Runs off the UI thread and gives up quietly:
    /// a dump that never appears leaves the report exactly as written.
    /// </summary>
    public static void WatchForDump(
        CrashReport report,
        TimeSpan? timeout = null,
        string? directory = null)
    {
        var folder = directory ?? DumpDirectory;
        var known = new HashSet<string>(report.DumpsAtWrite, StringComparer.OrdinalIgnoreCase);
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(12));

        _ = Task.Run(async () =>
        {
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(250).ConfigureAwait(false);

                    string? appeared = null;
                    foreach (var dump in Directory.GetFiles(folder, "*.dmp"))
                    {
                        if (!known.Contains(dump))
                        {
                            appeared = dump;
                            break;
                        }
                    }

                    if (appeared is null)
                        continue;

                    // WER pre-creates the file and fills it, so wait for the size
                    // to settle before naming it rather than reporting 0 B.
                    var size = 0L;
                    for (var i = 0; i < 20 && size == 0; i++)
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                        size = new FileInfo(appeared).Length;
                    }

                    var text = Environment.NewLine +
                               "--- dump appeared ---" + Environment.NewLine +
                               $"{Path.GetFileName(appeared)}  {size} B  " +
                               File.GetLastWriteTime(appeared).ToString("yyyy-MM-dd HH:mm:ss") +
                               Environment.NewLine;
                    File.AppendAllText(report.Path, LogSafe.Text(text), new UTF8Encoding(false));
                    return;
                }
            }
            catch
            {
                // Diagnostics must never break the player; the report stands as written.
            }
        });
    }

    private static string CopyFrameGenerationScript(string stamp, string reportPath)
    {
        try
        {
            var source = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SavitarPlayer",
                "frame-generation.vpy");
            if (!File.Exists(source))
                return "not present";

            var destination = Path.Combine(
                Path.GetDirectoryName(reportPath)!,
                $"crash-{stamp}-frame-generation.vpy");
            File.Copy(source, destination, overwrite: true);
            return Path.GetFileName(destination);
        }
        catch
        {
            return "could not be copied";
        }
    }

    private static string ReadLogTail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path))
                return "(app.log missing)";
            var all = File.ReadAllLines(path);
            var start = Math.Max(0, all.Length - lines);
            return string.Join(Environment.NewLine, all[start..]);
        }
        catch
        {
            return "(app.log unreadable)";
        }
    }
}
