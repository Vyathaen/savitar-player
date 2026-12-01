# Prints the active display's advanced-colour (HDR) state through the same CCD
# calls DisplayHdrService uses. The measurement harness must know whether the
# desktop is in HDR before it can score the native-HDR path, and the app's probe
# is the authority on that.
#
#   powershell -ExecutionPolicy Bypass -File bench/display-hdr.ps1
#
# Output: enabled=<True|False> supported=... bits=... sdrWhiteNits=... monitor=...

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class HdrProbe
{
    [StructLayout(LayoutKind.Sequential)] public struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] public struct SRC { public LUID adapterId; public uint id; public uint modeIdx; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct TGT { public LUID adapterId; public uint id; public uint modeIdx; public uint outputTechnology; public uint rotation; public uint scaling; public uint refreshNum; public uint refreshDen; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct PATH { public SRC source; public TGT target; public uint flags; }
    [StructLayout(LayoutKind.Sequential)] public struct MODE { public uint infoType; public uint id; public LUID adapterId; public ulong u0, u1, u2, u3, u4, u5; }
    [StructLayout(LayoutKind.Sequential)] public struct HDR { public uint type; public uint size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential)] public struct ADV { public HDR header; public uint value; public uint colorEncoding; public uint bitsPerColorChannel; }
    [StructLayout(LayoutKind.Sequential)] public struct WHITE { public HDR header; public uint SDRWhiteLevel; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPath, [Out] PATH[] paths, ref uint numMode, [Out] MODE[] modes, IntPtr topo);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADV info);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref WHITE info);

    public static string Report()
    {
        uint paths, modes;
        if (GetDisplayConfigBufferSizes(2, out paths, out modes) != 0) return "probe=unavailable";
        var p = new PATH[paths];
        var m = new MODE[modes];
        if (QueryDisplayConfig(2, ref paths, p, ref modes, m, IntPtr.Zero) != 0) return "probe=unavailable";

        for (var i = 0; i < paths; i++)
        {
            if (p[i].target.targetAvailable == 0) continue;
            var info = new ADV();
            info.header.type = 9;
            info.header.size = (uint)Marshal.SizeOf(typeof(ADV));
            info.header.adapterId = p[i].target.adapterId;
            info.header.id = p[i].target.id;
            if (DisplayConfigGetDeviceInfo(ref info) != 0) return "probe=unavailable";

            var white = new WHITE();
            white.header.type = 11;
            white.header.size = (uint)Marshal.SizeOf(typeof(WHITE));
            white.header.adapterId = p[i].target.adapterId;
            white.header.id = p[i].target.id;
            var nits = DisplayConfigGetDeviceInfo(ref white) == 0 ? white.SDRWhiteLevel * 80.0 / 1000.0 : 0.0;

            return string.Format(
                "enabled={0} supported={1} bits={2} sdrWhiteNits={3:0}",
                (info.value & 2) != 0, (info.value & 1) != 0, info.bitsPerColorChannel, nits);
        }
        return "probe=no-active-target";
    }
}
"@

[HdrProbe]::Report()
