param(
    [string]$Probe = "bench/glassprobe/bin/Release/net10.0-windows10.0.19041.0/glassprobe.exe",
    [string]$Variant = "form"
)
# Runs the WinForms control window, screenshots it and reports the centre pixel.
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public struct RECT { public int Left, Top, Right, Bottom; }
public class Wf {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
"@
[Wf]::SetProcessDPIAware() | Out-Null
$out = Join-Path $env:TEMP "glassform"
New-Item -ItemType Directory -Force -Path $out | Out-Null

$p = Start-Process $Probe -ArgumentList $Variant -PassThru
$h = [IntPtr]::Zero
for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 150
    $p.Refresh()
    if ($p.HasExited) { break }
    if ($p.MainWindowHandle -ne [IntPtr]::Zero) { $h = $p.MainWindowHandle; break }
}
if ($h -eq [IntPtr]::Zero) { Write-Output "$Variant : no window"; exit 1 }
Start-Sleep -Seconds 2

$r = New-Object RECT
[Wf]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
$g.Dispose()
$file = Join-Path $out "$Variant.png"
$bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
$mid = $bmp.GetPixel([int]($w / 2), [int]($hh / 2))
$bmp.Dispose()
Write-Output "$Variant : ${w}x${hh} mid=$($mid.R),$($mid.G),$($mid.B) -> $file"
Write-Output "--- probe log ---"
$log = Join-Path $env:TEMP "glassprobe.log"
if (Test-Path $log) { Get-Content $log }
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
