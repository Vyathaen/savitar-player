using System.Runtime.InteropServices;
using SavitarPlayer.Interop;

namespace SavitarPlayer.Services;

public readonly record struct DisplayMode(int Width, int Height, int BitsPerPel, int RefreshHz, bool Interlaced);

public sealed class DisplayModeService
{
    private readonly Dictionary<string, DisplayMode> _originals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _changed = new(StringComparer.OrdinalIgnoreCase);

    public static string GetDeviceName(IntPtr windowHandle)
    {
        var monitor = NativeMethods.MonitorFromWindow(windowHandle, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return @"\\.\DISPLAY1";

        var info = new NativeMethods.MONITORINFOEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
        };
        return NativeMethods.GetMonitorInfo(monitor, ref info) && !string.IsNullOrWhiteSpace(info.szDevice)
            ? info.szDevice
            : @"\\.\DISPLAY1";
    }

    public DisplayMode? GetCurrent(string deviceName)
    {
        var dm = new NativeMethods.DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf<NativeMethods.DEVMODE>();
        if (!NativeMethods.EnumDisplaySettings(deviceName, -1, ref dm))
            return null;

        return new DisplayMode(dm.dmPelsWidth, dm.dmPelsHeight, dm.dmBitsPerPel, dm.dmDisplayFrequency,
            (dm.dmDisplayFlags & NativeMethods.DM_INTERLACED) != 0);
    }

    public IReadOnlyList<DisplayMode> GetModes(string deviceName, int width, int height, int bitsPerPel)
    {
        var modes = new Dictionary<int, DisplayMode>();
        for (var i = 0; i < 1000; i++)
        {
            var dm = new NativeMethods.DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf<NativeMethods.DEVMODE>();
            if (!NativeMethods.EnumDisplaySettings(deviceName, i, ref dm))
                break;

            if (dm.dmPelsWidth != width || dm.dmPelsHeight != height || dm.dmBitsPerPel != bitsPerPel)
                continue;
            if ((dm.dmDisplayFlags & NativeMethods.DM_INTERLACED) != 0)
                continue;
            if (dm.dmDisplayFrequency <= 0)
                continue;

            modes[dm.dmDisplayFrequency] = new DisplayMode(dm.dmPelsWidth, dm.dmPelsHeight, dm.dmBitsPerPel,
                dm.dmDisplayFrequency, false);
        }

        var current = GetCurrent(deviceName);
        if (current is { } c && c.Width == width && c.Height == height && c.BitsPerPel == bitsPerPel && !c.Interlaced)
            modes.TryAdd(c.RefreshHz, c);

        return modes.Values.OrderBy(m => m.RefreshHz).ToList();
    }

    public static int FindClosestRefresh(IReadOnlyList<DisplayMode> modes, double targetHz)
    {
        if (modes.Count == 0)
            return 0;

        return modes
            .OrderBy(m => Math.Abs(m.RefreshHz - targetHz))
            .ThenByDescending(m => m.RefreshHz)
            .First()
            .RefreshHz;
    }

    /// <summary>
    /// Switches the monitor to the requested mode. Returns the refresh rate actually in
    /// effect afterwards, or null if the switch failed.
    /// </summary>
    public int? ApplyRefresh(string deviceName, int width, int height, int bitsPerPel, int refreshHz)
    {
        var current = GetCurrent(deviceName);
        if (current is { } cur)
        {
            if (!_originals.ContainsKey(deviceName))
                _originals[deviceName] = cur;

            if (cur.Width == width && cur.Height == height && cur.RefreshHz == refreshHz)
                return cur.RefreshHz;
        }

        var modes = GetModes(deviceName, width, height, bitsPerPel);
        var target = modes.FirstOrDefault(m => m.RefreshHz == refreshHz);
        if (target.RefreshHz <= 0)
            return null;

        var dm = new NativeMethods.DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf<NativeMethods.DEVMODE>();
        if (!NativeMethods.EnumDisplaySettings(deviceName, -1, ref dm))
            return null;

        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        dm.dmBitsPerPel = bitsPerPel;
        dm.dmDisplayFrequency = refreshHz;
        dm.dmFields = NativeMethods.DM_PELSWIDTH | NativeMethods.DM_PELSHEIGHT |
                      NativeMethods.DM_BITSPERPEL | NativeMethods.DM_DISPLAYFREQUENCY;

        var result = NativeMethods.ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
        if (result != NativeMethods.DISP_CHANGE_SUCCESSFUL)
            return null;

        _changed[deviceName] = true;

        var deadline = DateTime.UtcNow.AddSeconds(2.5);
        while (DateTime.UtcNow < deadline)
        {
            var now = GetCurrent(deviceName);
            if (now is { } n && n.Width == width && n.Height == height && n.RefreshHz == refreshHz)
                return n.RefreshHz;
            Thread.Sleep(100);
        }

        return GetCurrent(deviceName)?.RefreshHz;
    }

    public void Restore(string deviceName)
    {
        if (!_changed.TryGetValue(deviceName, out var changed) || !changed)
            return;
        if (!_originals.TryGetValue(deviceName, out var original))
            return;

        var dm = new NativeMethods.DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf<NativeMethods.DEVMODE>();
        if (!NativeMethods.EnumDisplaySettings(deviceName, -1, ref dm))
            return;

        dm.dmPelsWidth = original.Width;
        dm.dmPelsHeight = original.Height;
        dm.dmBitsPerPel = original.BitsPerPel;
        dm.dmDisplayFrequency = original.RefreshHz;
        dm.dmFields = NativeMethods.DM_PELSWIDTH | NativeMethods.DM_PELSHEIGHT |
                      NativeMethods.DM_BITSPERPEL | NativeMethods.DM_DISPLAYFREQUENCY;

        NativeMethods.ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
        _changed[deviceName] = false;

        // Wait for the mode change to settle so the next planner run sees the
        // restored refresh rate instead of the temporary one.
        var deadline = DateTime.UtcNow.AddSeconds(2.5);
        while (DateTime.UtcNow < deadline)
        {
            var now = GetCurrent(deviceName);
            if (now is { } n &&
                n.Width == original.Width &&
                n.Height == original.Height &&
                n.RefreshHz == original.RefreshHz)
                return;
            Thread.Sleep(100);
        }
    }

    public void RestoreAll()
    {
        foreach (var device in _originals.Keys.ToList())
            Restore(device);
    }
}
