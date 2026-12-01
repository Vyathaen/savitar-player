using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace SavitarPlayer.Services;

/// <summary>
/// One file that contains everything needed to reason about a report: the
/// build, the machine, the display, the settings that matter and the tail of
/// the app log. Written fresh at startup and appended to when mpv dies, so a
/// crash leaves the environment that produced it behind instead of a single
/// line saying "mpv stopped".
/// </summary>
public static class DiagnosticsService
{
    private const int LogTailLines = 80;

    public static string Path { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer",
        "diagnostics.txt");

    public static void WriteStartup(AppSettings settings, string appLogPath)
    {
        try
        {
            var text = new StringBuilder();
            text.AppendLine("Savitar Player diagnostics");
            text.AppendLine("written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            text.AppendLine();
            AppendEnvironment(text, settings);
            AppendRuntimeFiles(text);
            AppendLogTail(text, appLogPath);
            File.WriteAllText(Path, LogSafe.Text(text.ToString()), new UTF8Encoding(false));
        }
        catch
        {
            // Diagnostics must never break startup.
        }
    }

    public static void AppendEvent(string reason, AppSettings? settings, string appLogPath)
    {
        try
        {
            var text = new StringBuilder();
            text.AppendLine();
            text.AppendLine("=== " + reason + " at " + DateTime.Now.ToString("HH:mm:ss") + " ===");
            if (settings is not null)
                AppendEnvironment(text, settings);
            AppendLogTail(text, appLogPath);
            File.AppendAllText(Path, LogSafe.Text(text.ToString()), new UTF8Encoding(false));
        }
        catch
        {
            // Best effort.
        }
    }

    private static void AppendEnvironment(StringBuilder text, AppSettings settings)
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(DiagnosticsService).Assembly.GetName().Version?.ToString()
            ?? "unknown";

        text.AppendLine("version: " + version);
        text.AppendLine("os: " + Environment.OSVersion.VersionString +
                        " (" + (Environment.Is64BitOperatingSystem ? "x64" : "x86") + ")");
        text.AppendLine("runtime: " + Environment.Version);
        text.AppendLine("processors: " + Environment.ProcessorCount);
        AppendGpu(text);

        var display = DisplayHdrService.Current();
        var capability = DisplayHdrService.ResolveCapability(
            settings.HdrDisplay, settings.HdrDisplayPeakNits, settings.HdrDisplayBlackNits, display);
        text.AppendLine(display.Describe() +
                        " | monitor=" + (display.MonitorName.Length > 0 ? display.MonitorName : "?") +
                        " | supported=" + display.Supported +
                        " enabled=" + display.Enabled +
                        " monitorWhiteNits=" + display.SdrWhiteNits.ToString("0"));
        text.AppendLine("hdr-capability: peak=" + capability.PeakNits.ToString("0", CultureInfo.InvariantCulture) +
                        " black=" + capability.BlackNits.ToString("0.####", CultureInfo.InvariantCulture) +
                        " contrast=" + (double.IsPositiveInfinity(capability.Contrast) ? "inf" : capability.Contrast.ToString("0.###", CultureInfo.InvariantCulture)) +
                        " white=" + capability.SdrWhiteNits.ToString("0", CultureInfo.InvariantCulture) +
                        " peak-source=" + DisplayCapability.SourceLabel(capability.PeakSource) +
                        " black-source=" + DisplayCapability.SourceLabel(capability.BlackSource) +
                        " white-source=" + DisplayCapability.SourceLabel(capability.WhiteSource) +
                        " peak-verified=" + capability.PeakVerified);
        text.AppendLine("hdr-display-profile: " + settings.HdrDisplay);

        text.AppendLine("hdr-mode: " + settings.HdrMode);
        text.AppendLine("smooth-motion: " + settings.SmoothMotion +
                        " | rife-scale=" + settings.RifeScale.ToString("0.00") +
                        " | rate=" + settings.RifeRatePreset);
        text.AppendLine("svpflow: " + (settings.SvpFlowUseGpu ? "GPU" : "CPU") +
                        " | scale=" + settings.SvpFlowScale.ToString("0.00") +
                        " | rate=" + settings.SvpFlowRatePreset);
        text.AppendLine("upscaling: " + settings.FsrEnabled + " | sharpness=" + settings.FsrSharpness +

                        " | deband=" + settings.DebandingEnabled);
        text.AppendLine("audio: bitstream=" + settings.AudioBitstream +
                        " exclusive=" + settings.AudioExclusive +
                        " night=" + settings.AudioNightMode +
                        " loudness=" + settings.AudioLoudnessNormalization +
                        " limiter=" + settings.AudioPeakLimiter);
        text.AppendLine("hardware-decoding: " + settings.HardwareDecoding);
        text.AppendLine("settings-file: " + new SettingsService().SettingsPath);
        text.AppendLine();
    }

    /// <summary>
    /// The GPU and its Vulkan driver, named in the report.
    ///
    /// The picture chain runs on the device <see cref="VulkanProbe"/> picks for
    /// RIFE, and mpv is told to present on Vulkan because of that same probe, so
    /// a report that names neither card nor driver cannot be reproduced: the same
    /// film on a different driver build has produced both the drops and the
    /// crashes in `docs/benchmarks/`. Both lines sit above the display and setting
    /// rows for that reason - they are the machine, not the preferences.
    ///
    /// No driver id, no serial and no LUID: a model, a vendor, a kind and a driver
    /// build are what a frame time turns on, and this file is handed to strangers.
    /// </summary>
    private static void AppendGpu(StringBuilder text)
    {
        try
        {
            var device = VulkanProbe.Selected;
            if (device is null)
            {
                var why = VulkanProbe.Error is { Length: > 0 } error ? " · " + error : string.Empty;
                text.AppendLine("gpu: none reported" + why);
                text.AppendLine("driver: none reported" + why);
                return;
            }

            text.AppendLine("gpu: " + device.Name +
                            " · " + device.VendorLabel +
                            " · " + device.TypeLabel +
                            " · " + device.DeviceLocalGb.ToString("0.#", CultureInfo.InvariantCulture) + " GB" +
                            " · device " + (device.Index + 1) + " of " + VulkanProbe.Devices.Count +
                            " · pci " + device.VendorId.ToString("x4") + ":" + device.DeviceId.ToString("x4") +
                            (device.PciAddress is not null ? " @ " + device.PciAddress : string.Empty));

            // `vulkan 1.3` is the API level; `driverVersion 2.0.416` is the vendor's
            // own packed build, which on an Adrenalin driver looks nothing like a
            // Vulkan version and would be read as one if the two were not named.
            var driver = "driver: vulkan " + device.ApiVersionLabel +
                         " api · driverVersion " + device.DriverVersionLabel;
            if (device.DriverName.Length > 0)
                driver += " · " + device.DriverName;
            if (device.DriverInfo.Length > 0)
                driver += " · " + device.DriverInfo;
            text.AppendLine(driver);
        }
        catch (Exception ex)
        {
            // A report without the block is worse than one with it, but neither
            // is worth failing startup over.
            text.AppendLine("gpu: unreadable (" + ex.Message + ")");
            text.AppendLine("driver: unreadable (" + ex.Message + ")");
        }
    }

    private static void AppendRuntimeFiles(StringBuilder text)
    {
        var root = AppContext.BaseDirectory;
        foreach (var relative in new[]
                 {
                     "mpv\\mpv.exe",
                     "vapoursynth\\Lib\\site-packages\\vapoursynth\\vsscript.dll",
                     "vapoursynth\\Lib\\site-packages\\vapoursynth\\plugins\\librife.dll",
                     "vapoursynth\\Lib\\site-packages\\vapoursynth\\plugins\\models\\rife-v4.25_ensembleFalse"
                 })
        {
            var full = System.IO.Path.Combine(root, relative);
            text.AppendLine("present: " + relative + " = " + (File.Exists(full) || Directory.Exists(full)));
        }

        try
        {
            var mpv = System.IO.Path.Combine(root, "mpv", "mpv.exe");
            if (File.Exists(mpv))
            {
                var info = FileVersionInfo.GetVersionInfo(mpv);
                text.AppendLine("mpv-version: " + (info.ProductVersion ?? info.FileVersion ?? "?"));
            }
        }
        catch
        {
            // Optional.
        }

        text.AppendLine();
    }

    private static void AppendLogTail(StringBuilder text, string appLogPath)
    {
        try
        {
            if (!File.Exists(appLogPath))
            {
                text.AppendLine("app.log: missing");
                return;
            }

            var lines = File.ReadAllLines(appLogPath);
            var start = Math.Max(0, lines.Length - LogTailLines);
            text.AppendLine($"--- app.log (last {lines.Length - start} of {lines.Length} lines) ---");
            for (var i = start; i < lines.Length; i++)
                text.AppendLine(lines[i]);
        }
        catch
        {
            text.AppendLine("app.log: unreadable");
        }
    }
}
