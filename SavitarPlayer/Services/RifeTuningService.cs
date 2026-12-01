using System.IO;
using Microsoft.Win32;

namespace SavitarPlayer.Services;

/// <summary>
/// Internal render scale, GPU queue count and the Vulkan device RIFE should
/// run on for one Advanced playback. A device index of -1 means "leave ncnn on
/// its default", which is what a machine without a usable Vulkan loader gets.
/// </summary>
public readonly record struct RifeTuning(double Scale, int Threads, int DeviceIndex = -1);

/// <summary>
/// Advanced AI quality input. The player no longer measures the GPU: the Smooth
/// Motion card exposes the internal render scale and the presentation rate as
/// sliders, and this class turns the chosen scale into the script inputs. The
/// scale helpers are shared with SVPflow, which uses the same internal-size
/// convention (render small, let mpv upscale).
/// </summary>
public static class RifeTuningService
{
    public const double MinScale = 0.5;
    public const double MaxScale = 1.0;
    public const double ScaleStep = 0.05;
    public const double DefaultScale = 0.65;
    public const int DefaultThreads = 8;

    /// <summary>Highest Resolution-slider position (0 = 0.50×, 10 = 1.00×).</summary>
    public const int MaxSliderPosition = 10;

    /// <summary>Snaps a scale onto the slider grid and holds it inside 0.5–1.0.</summary>
    public static double ClampScale(double scale)
    {
        if (!double.IsFinite(scale))
            return DefaultScale;

        var snapped = Math.Round(scale / ScaleStep) * ScaleStep;
        return Math.Clamp(snapped, MinScale, MaxScale);
    }

    public static int ScaleToSliderPosition(double scale)
        => (int)Math.Round((ClampScale(scale) - MinScale) / ScaleStep);

    public static double SliderPositionToScale(double position)
        => ClampScale(MinScale + Math.Round(position) * ScaleStep);

    /// <summary>
    /// Internal render size for a scale, forced to even dimensions so the ratio
    /// is exact. Shared by both generators and mirrors the calculation in the
    /// generated VapourSynth scripts, so the card and the script agree on the
    /// pixel count.
    /// </summary>
    public static (int Width, int Height) InternalSize(int width, int height, double scale)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);

        var internalScale = ClampScale(scale);
        return (
            Math.Max(64, (int)Math.Round(width * internalScale / 2) * 2),
            Math.Max(64, (int)Math.Round(height * internalScale / 2) * 2));
    }

    /// <summary>
    /// Tuning for the chosen scale. The GPU queue count is fixed unless the
    /// hidden override says otherwise; it no longer depends on a measurement.
    /// The device comes from the Vulkan probe so a hybrid system does not send
    /// RIFE to the integrated GPU just because it enumerated first.
    /// </summary>
    public static RifeTuning Resolve(double scale)
    {
        var threads = RifeFrameGenerator.GetTuningOverride(
            "SAVITAR_RIFE_GPU_THREADS", 0, 0, 16);

        // An explicit SAVITAR_RIFE_GPU_ID wins, including -1 which disables
        // pinning and leaves ncnn on whatever it enumerates first. Without the
        // variable the probe decides.
        var device = RifeFrameGenerator.TryGetTuningOverride(
            "SAVITAR_RIFE_GPU_ID", -1, 64) ?? VulkanProbe.PreferredDeviceIndex;

        return new RifeTuning(
            ClampScale(scale),
            threads > 0 ? threads : DefaultThreads,
            device);
    }

    /// <summary>
    /// Asks Windows to run the player on the high-performance GPU. Windows
    /// normally assigns video players to the integrated GPU; RIFE enumerates
    /// Vulkan devices itself and already prefers a discrete GPU, but mpv's
    /// D3D11 swapchain (and the shader chain) follows this preference.
    /// Existing user choices are left alone.
    /// </summary>
    public static void EnsureHighPerformancePreference()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\DirectX\UserGpuPreferences");
            if (key is null)
                return;

            // Windows resolves this preference per image path. The player and
            // the bundled mpv are separate executables, so setting it for the
            // player alone leaves mpv's D3D11 swapchain on the system default -
            // on a hybrid laptop usually the integrated GPU. mpv does the
            // scaling and presentation, so it needs the same preference.
            var player = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(player) &&
                player.EndsWith("SavitarPlayer.exe", StringComparison.OrdinalIgnoreCase))
            {
                SetPreference(key, player);
            }

            var mpv = Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe");
            if (File.Exists(mpv))
                SetPreference(key, mpv);
        }
        catch (Exception ex)
        {
            AppLog.Write("GPU preference: " + ex.Message);
        }
    }

    private static void SetPreference(RegistryKey key, string executable)
    {
        if (key.GetValue(executable) is string existing && existing.Length > 0)
            return;

        key.SetValue(executable, "GpuPreference=2;");
        AppLog.Write("GPU preference: set high performance for " + executable);
    }
}
