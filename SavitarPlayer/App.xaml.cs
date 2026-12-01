using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using SavitarPlayer.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// Application entry point. Keeps a single player instance alive and forwards
/// files opened through Explorer's "Open with" to it.
/// </summary>
public partial class App : Application
{
    // A named instance (--instance <name>) is its own copy beside the first: its
    // own single-instance slot, log and settings. A share host and a viewer on one
    // PC need exactly that.
    private static string MutexName => @"Local\SavitarPlayer.SingleInstance" + AppPaths.Key;
    private static string PipeName => "SavitarPlayer.SingleInstance" + AppPaths.Key;

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _pipeCts;
    private string? _pendingFile;

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupTrace.Mark("app startup entered");
        MigrateLegacyData();
        AppPaths.UseInstance(FindInstanceName(e.Args));
        base.OnStartup(e);

        // The multi-instance preference decides what this launch *is*, so it is
        // read before the single-instance slot is taken: with it on, every launch
        // gets a slot of its own and none of them forwards a file to the others
        // (2026-12-01).
        var settingsService = new SettingsService();
        var savedSettings = settingsService.Load();

        var slot = savedSettings.AllowMultipleInstances
            ? MutexName + ".copy." + Guid.NewGuid().ToString("N")
            : MutexName;

        _instanceMutex = new Mutex(initiallyOwned: true, slot, out var createdNew);
        _ownsMutex = createdNew;

        if (!createdNew)
        {
            var forwarded = FindMediaArgument(e.Args);
            if (forwarded is not null)
                ForwardToRunningInstance(forwarded);
            Shutdown();
            return;
        }

        // Registry writes plus the shell broadcast that follows them only affect
        // Explorer's "Open with" list; the window does not need to wait for them.
        _ = Task.Run(FileAssociationService.Refresh);
        StartPipeServer();

        // Hover glow and press-sink are class handlers, so they cover every
        // button in the app - title bar, playback bar, sidebar, dialogs - without
        // each template having to opt in.
        UiFx.Register();

        // Colours before any window exists: the palette brushes are replaced in
        // the application resources, and the XAML looks them up dynamically, so
        // the first layout is already painted with the chosen theme.
        ThemeService.Initialize(savedSettings.ThemeId);

        // The interface language, before any window exists: the saved choice, or
        // the Windows display language on a first launch. Every pack the player
        // ships is embedded, so this always answers; the repository copy is the
        // refresh path, and the empty state says so while it is fetched.
        LocalizationService.Initialize(savedSettings.Language);
        LocalizationService.OnLanguageChosen += id =>
        {
            try
            {
                var settings = settingsService.Load();
                if (settings.Language == id)
                    return;
                settings.Language = id;
                settingsService.Save(settings);
            }
            catch (Exception ex)
            {
                AppLog.Write($"language: cannot save {id}: {ex.Message}");
            }
        };

        // Nothing is fetched for the language on launch, including a first one.
        //
        // This used to download the pack in the background, so that wording could
        // be corrected without a release. Two things made that the wrong trade. A
        // pack file carries no version field to compare, so "is the embedded one
        // current" has no answer that is not itself a request - the only honest
        // comparison is the fetch being avoided. And the language is not chosen by
        // the user at that point: it is read from the Windows display language, so
        // the request went out before anyone could be asked about it. The pack this
        // build carries is the current one for this build; the button in
        // Preferences is the one place a pack is downloaded, and that is a click
        // (2026-11-29). The empty state's `Downloading {0}…` notice only ever shows
        // while such a download is running.

        // The video output backend is whatever this machine can actually run. mpv
        // exits with "Error opening/initializing the selected video_out" when it is
        // asked for vulkan and there is no device, so an older machine would get a
        // player with no picture at all; the probe answers once, before any window
        // starts an mpv.
        MpvOptions.GpuApiBackend = VulkanProbe.Available ? "vulkan" : "d3d11";
        AppLog.Write(VulkanProbe.Available
            ? "gpu: mpv backend vulkan (a device is present)"
            : "gpu: mpv backend d3d11 (no vulkan device)");

        // Diagnostics only, for reproducing a backend failure on this machine: the
        // probe answers "a device exists", which is not the same as "mpv can present
        // on it", so the fallback path itself needs a way to be exercised.
        if (Environment.GetEnvironmentVariable("SAVITAR_GPU_API") is { Length: > 0 } forced)
        {
            MpvOptions.GpuApiBackend = forced;
            AppLog.Write("gpu: backend forced to " + forced);
        }

        // mpv's own log at info level, for a machine that plays badly and cannot be
        // put in front of the developer: every normal run keeps `all=warn`, so the
        // one file that would explain late frames holds nothing when a report
        // arrives (`SAVITAR_MPV_VERBOSE=1`, diagnostics only).
        if (Environment.GetEnvironmentVariable("SAVITAR_MPV_VERBOSE") is { Length: > 0 })
        {
            MpvOptions.MpvVerbose = true;
            AppLog.Write("mpv: verbose log on (SAVITAR_MPV_VERBOSE) - mpv.log carries every line");
        }

        // A photo on the command line starts decoding straight away, alongside
        // the window's XAML load, so a double-clicked still is on screen as soon
        // as the window is.
        var window = new MainWindow(FindMediaArgument(e.Args));
        StartupTrace.Mark("main window constructed");
        MainWindow = window;
        window.Show();
        StartupTrace.Mark("main window shown");

        if (HasFlag(e.Args, "--smoke-test"))
            RunSmokeTest(window);
    }

    /// <summary>
    /// The release smoke run. The window has to finish its first layout pass
    /// before any control reports a size, so the checks run once the shell is
    /// idle; the process then exits with the result as its exit code.
    /// </summary>
    private void RunSmokeTest(MainWindow window)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var (ok, report) = SmokeTest.Run(window);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SmokeTest.ReportPath)!);
                File.WriteAllText(SmokeTest.ReportPath, report, new UTF8Encoding(false));
            }
            catch
            {
                // The exit code still carries the result.
            }

            AppLog.Write($"smoke test: {(ok ? "passed" : "failed")} · {SmokeTest.ReportPath}");
            Shutdown(ok ? 0 : 1);
        }));
    }

    private static bool HasFlag(IEnumerable<string> args, string flag)
        => args.Any(arg => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The name from `--instance &lt;name&gt;` or `--instance=&lt;name&gt;`. Without it the
    /// player is the only copy, as before.
    /// </summary>
    private static string? FindInstanceName(IReadOnlyList<string> args)
    {
        const string Prefix = "--instance=";
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                return arg[Prefix.Length..];
            if (string.Equals(arg, "--instance", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
                return args[i + 1];
        }

        return null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();

        if (_ownsMutex)
        {
            try
            {
                _instanceMutex?.ReleaseMutex();
            }
            catch
            {
                // The mutex may already be abandoned during shutdown.
            }
        }

        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// Moves settings, logs and cached shaders from the pre-rename
    /// %LOCALAPPDATA%\VividPlayer folder so existing preferences survive the
    /// Savitar Player rename.
    /// </summary>
    private static void MigrateLegacyData()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var legacy = Path.Combine(local, "VividPlayer");
            var current = Path.Combine(local, "SavitarPlayer");
            if (Directory.Exists(legacy) && !Directory.Exists(current))
                Directory.Move(legacy, current);
        }
        catch
        {
            // Migration is best-effort; a failed move must not block startup.
        }
    }

    /// <summary>
    /// Returns a file forwarded by a second instance while the main window was
    /// still starting, and clears the pending slot.
    /// </summary>
    public string? TakePendingFile()
    {
        var path = _pendingFile;
        _pendingFile = null;
        return path;
    }

    /// <summary>
    /// The media argument of a launch: a path that exists on this disk, or a
    /// stream address. A URL is never checked against the file system - there is
    /// nothing on this disk to find - so a manifest is opened by an argument the
    /// same way a film is: Explorer, a shortcut, a shell, or the pipe a second
    /// instance forwards through. Before this, only the Open URL card could start
    /// a stream (2026-12-01).
    /// </summary>
    internal static string? FindMediaArgument(IEnumerable<string> args)
        => args.FirstOrDefault(arg => !arg.StartsWith('-') &&
            (MediaFormats.IsNetworkUrl(arg) || File.Exists(arg)));

    private void StartPipeServer()
    {
        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(token);

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var line = await reader.ReadLineAsync(token);
                    if (!string.IsNullOrWhiteSpace(line))
                        await Dispatcher.InvokeAsync(() => OpenForwardedFile(line));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(250, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }, token);
    }

    private void OpenForwardedFile(string path)
    {
        if (MainWindow is MainWindow window && window.IsLoaded)
            window.OpenExternal(path);
        else
            _pendingFile = path;
    }

    private static void ForwardToRunningInstance(string path)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(2000);
            using var writer = new StreamWriter(client, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
            writer.WriteLine(path);
        }
        catch
        {
            // The primary instance may still be starting; there is nothing else
            // useful a second process can do, so it exits quietly.
        }
    }
}
