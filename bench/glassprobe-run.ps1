param([string]$Probe = "bench/glassprobe/bin/Release/net10.0-windows10.0.19041.0/glassprobe.exe")
# Runs each probe variant over a maximized magenta-stripe backdrop and saves a
# screenshot of the probe window, so a blur is visible as a wash instead of stripes.
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public struct RECT { public int Left, Top, Right, Bottom; }
public class Win {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
"@
[Win]::SetProcessDPIAware() | Out-Null

$out = Join-Path $env:TEMP "glassprobe"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$log = Join-Path $env:TEMP "glassprobe.log"
Remove-Item $log -ErrorAction SilentlyContinue

$variants = @(
    @("blur-layered", @("layered", "blur")),
    @("blur-layered-flags0", @("layered", "blur0")),
    @("blur-plain", @("blur")),
    @("acrylic-layered", @("layered", "acrylic")),
    @("acrylic-plain-flags0", @("acrylic0")),
    @("acrylic-layered-extend", @("layered", "acrylic", "extend")),
    @("mica-extend", @("mica", "extend")),
    @("mica-chrome", @("mica", "chrome")),
    @("acrylicsys-extend", @("acrylic_sys", "extend")),
    @("acrylicsys-layered-extend", @("layered", "acrylic_sys", "extend")),
    @("dcompsolid", @("dcompsolid")),
    @("hostbackdrop", @("host"))
)

foreach ($v in $variants) {
    $name = $v[0]
    $args = $v[1]
    $p = Start-Process $Probe -ArgumentList $args -PassThru
    $h = [IntPtr]::Zero
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 100
        $p.Refresh()
        if ($p.HasExited) { break }
        $h = $p.MainWindowHandle
        if ($h -ne [IntPtr]::Zero) { break }
    }
    if ($h -eq [IntPtr]::Zero) {
        Write-Output "$name : no window"
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
        continue
    }
    Start-Sleep -Milliseconds 900
    $r = New-Object RECT
    [Win]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left
    $hh = $r.Bottom - $r.Top
    if ($w -gt 0 -and $hh -gt 0) {
        $bmp = New-Object System.Drawing.Bitmap $w, $hh
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
        $file = Join-Path $out "$name.png"
        $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        # Middle pixel: a blur turns the window's own fill over black into a
        # brighter wash, so a light middle is the tell.
        $mid = $bmp.GetPixel([int]($w / 2), [int]($hh / 2))
        $g.Dispose(); $bmp.Dispose()
        Write-Output "$name : ${w}x${hh} mid=$($mid.R),$($mid.G),$($mid.B) -> $file"
    } else {
        Write-Output "$name : bad rect"
    }
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Milliseconds 250
}

Write-Output "--- probe log ---"
if (Test-Path $log) { Get-Content $log }
