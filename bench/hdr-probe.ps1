param(
    [switch]$QueryOnly,
    [string]$Media = 'D:\Downloads\2020 LG OLED l  The Black 4K HDR 60fps.mp4',
    [ValidateSet('passthrough','dynamic','static')][string]$Mode = 'passthrough'
)
# Reads what Windows says about the display's advanced-colour state, and (unless
# -QueryOnly) what mpv actually applies for a given HDR mode. The mpv half is
# the fallback when the CCD query fails from a non-interactive shell.
$ErrorActionPreference = 'Stop'

Add-Type @'
using System;
using System.Runtime.InteropServices;

public static class HdrProbe {
  [StructLayout(LayoutKind.Sequential)] public struct LUID { public uint LowPart; public int HighPart; }
  [StructLayout(LayoutKind.Sequential)] public struct SRC {
    public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }
  [StructLayout(LayoutKind.Sequential)] public struct TGT {
    public LUID adapterId; public uint id; public uint modeInfoIdx; public uint outputTechnology;
    public uint rotation; public uint scaling; public uint refreshNum; public uint refreshDen;
    public uint scanLineOrdering; public int targetAvailable; public uint statusFlags; }
  [StructLayout(LayoutKind.Sequential)] public struct PATH { public SRC source; public TGT target; public uint flags; }
  [StructLayout(LayoutKind.Sequential)] public struct MODE {
    public uint infoType; public uint id; public LUID adapterId;
    public ulong u0, u1, u2, u3, u4, u5; }
  [StructLayout(LayoutKind.Sequential)] public struct HDR { public uint type; public uint size; public LUID adapterId; public uint id; }
  [StructLayout(LayoutKind.Sequential)] public struct AC { public HDR header; public uint value; public uint encoding; public uint bits; }
  [StructLayout(LayoutKind.Sequential)] public struct WHITE { public HDR header; public uint level; }
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct NAME {
    public HDR header; public uint flags; public uint outputTechnology; public ushort mfg; public ushort product;
    public uint connector;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendly;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string path; }

  [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
  [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PATH[] p,
      ref uint modes, [Out] MODE[] m, IntPtr topology);
  [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref AC info);
  [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref WHITE info);
  [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(ref NAME info);
}
'@

$pathCount = 0; $modeCount = 0
if ([HdrProbe]::GetDisplayConfigBufferSizes(2, [ref]$pathCount, [ref]$modeCount) -ne 0) {
    "display: query failed"; exit 1
}
$paths = New-Object 'HdrProbe+PATH[]' $pathCount
$modes = New-Object 'HdrProbe+MODE[]' $modeCount
if ([HdrProbe]::QueryDisplayConfig(2, [ref]$pathCount, $paths, [ref]$modeCount, $modes, [IntPtr]::Zero) -ne 0) {
    "display: query failed"; exit 1
}
$any = $false
foreach ($p in $paths) {
    $t = $p.target
    if (-not $t.targetAvailable) { continue }
    $any = $true

    $ac = New-Object HdrProbe+AC
    $ac.header.type = 9; $ac.header.size = [Runtime.InteropServices.Marshal]::SizeOf([type][HdrProbe+AC])
    $ac.header.adapterId = $t.adapterId; $ac.header.id = $t.id
    $ra = [HdrProbe]::DisplayConfigGetDeviceInfo([ref]$ac)

    $white = New-Object HdrProbe+WHITE
    $white.header.type = 11; $white.header.size = [Runtime.InteropServices.Marshal]::SizeOf([type][HdrProbe+WHITE])
    $white.header.adapterId = $t.adapterId; $white.header.id = $t.id
    $rw = [HdrProbe]::DisplayConfigGetDeviceInfo([ref]$white)

    $name = New-Object HdrProbe+NAME
    $name.header.type = 2; $name.header.size = [Runtime.InteropServices.Marshal]::SizeOf([type][HdrProbe+NAME])
    $name.header.adapterId = $t.adapterId; $name.header.id = $t.id
    $rn = [HdrProbe]::DisplayConfigGetDeviceInfo([ref]$name)

    if ($ra -ne 0) {
        "display: query failed (ret $ra) - confirm HDR from mpv output below"
    } else {
        $hz = if ($t.refreshDen) { $t.refreshNum / $t.refreshDen } else { 0 }
        "display: $($name.friendly) @ $hz Hz | HDR supported=$([bool]($ac.value -band 1)) " +
            "enabled=$([bool]($ac.value -band 2)) bits=$($ac.bits) " +
            "SDRwhite=$([math]::Round($white.level * 80 / 1000, 0))nit (ret $rn/$rw)"
    }
}
if (-not $any) { "display: no active target" }

if ($QueryOnly) { exit 0 }

$root = Join-Path (Split-Path -Parent $PSScriptRoot) 'SavitarPlayer\dist'
$mpv = Join-Path $root 'mpv\mpv.com'
if (-not (Test-Path $mpv)) { throw "mpv not found at $mpv" }
$log = Join-Path $env:TEMP "hdr-probe.log"

$modeArgs = switch ($Mode) {
    'dynamic'     { @('--tone-mapping=bt.2446a', '--hdr-compute-peak=yes', '--target-peak=300',
                      '--target-trc=gamma2.2', '--target-prim=bt.709') }
    'static'      { @('--tone-mapping=mobius', '--tone-mapping-param=0.3', '--hdr-compute-peak=no',
                      '--target-peak=300', '--target-trc=gamma2.2', '--target-prim=bt.709') }
    default       { @('--target-colorspace-hint=yes') }
}
$arguments = @('--no-config', '--vo=gpu-next', '--frames=20', '--untimed=yes', '--audio=no',
               "--log-file=$log") + $modeArgs + @("`"$Media`"")

Start-Process -FilePath $mpv -Wait -NoNewWindow -ArgumentList $arguments | Out-Null
"--- mpv ($Mode) ---"
Get-Content $log | Select-String -Pattern 'Queried output|Dynamic tone map target|reconfig to' |
    Select-Object -First 3 | ForEach-Object { $_.Line.Trim() }
