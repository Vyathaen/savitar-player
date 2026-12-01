param(
    [string]$Exe = "SavitarPlayer/dev/SavitarPlayer.exe",
    [string]$Film = "D:/Downloads/A.Working.Man.2025.2160p.AMZN.WEB-DL.DDP5.1.Atmos.H.265-BYNDR.mkv",
    [string]$Instance = "frost"
)
# Does the glass follow a window behind it? The player is made topmost and never
# activated or moved; a single backdrop window behind it changes its stripes
# between captures. Glass that changes with the backdrop is a live blur; glass that
# stays put is the player's own snapshot.
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public struct RECT { public int Left, Top, Right, Bottom; }
public class W {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
"@
[W]::SetProcessDPIAware() | Out-Null
$out = Join-Path $env:TEMP "glasslive"
New-Item -ItemType Directory -Force -Path $out | Out-Null

$p = Get-Process SavitarPlayer -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) {
    $p = Start-Process $Exe -ArgumentList @("--instance", $Instance, $Film) -PassThru
}
$h = [IntPtr]::Zero
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 250
    $p.Refresh()
    $h = $p.MainWindowHandle
    if ($h -ne [IntPtr]::Zero) { break }
}
if ($h -eq [IntPtr]::Zero) { Write-Output "no window"; exit 1 }
Start-Sleep -Seconds 8

$r = New-Object RECT
[W]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $hh = $r.Bottom - $r.Top
Write-Output "player $($w)x$($hh) at $($r.Left),$($r.Top)"
# Topmost so the backdrop window can never cover it; no activation, no move.
$TOPMOST = [IntPtr](-1); $NOACT = 0x0010; $NOMOVE = 0x0002; $NOSIZE = 0x0001
[W]::SetWindowPos($h, $TOPMOST, 0, 0, 0, 0, $NOACT -bor $NOMOVE -bor $NOSIZE) | Out-Null

$script:stripe = [System.Drawing.Color]::FromArgb(255, 220, 30, 120)
$script:base = [System.Drawing.Color]::White
$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = "None"
$form.StartPosition = "Manual"
$form.Bounds = New-Object System.Drawing.Rectangle $r.Left, $r.Top, $w, $hh
$form.ShowInTaskbar = $false
$form.TopMost = $false
$form.Add_Paint({
    param($s, $e)
    $b = New-Object System.Drawing.SolidBrush $script:base
    $e.Graphics.FillRectangle($b, 0, 0, $form.Width, $form.Height)
    $b.Dispose()
    $sb = New-Object System.Drawing.SolidBrush $script:stripe
    for ($i = 0; $i -lt 60; $i++) {
        $e.Graphics.FillRectangle($sb, ($i * 90), 0, 45, $form.Height)
    }
    $sb.Dispose()
})
$form.Show()

function Capture-Png([string]$name) {
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
    $g.Dispose()
    $file = Join-Path $out "$name.png"
    $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    $rows = @()
    foreach ($spec in @(
        @{ n = "titlebar"; y0 = 12; y1 = 42 },
        @{ n = "upper"; y0 = [int]($hh * 0.12); y1 = [int]($hh * 0.12) + 24 },
        @{ n = "middle"; y0 = [int]($hh * 0.5); y1 = [int]($hh * 0.5) + 24 },
        @{ n = "transport"; y0 = $hh - 110; y1 = $hh - 76 }
    )) {
        $sr = 0L; $sg = 0L; $sb2 = 0L; $n = 0
        for ($y = $spec.y0; $y -lt [Math]::Min($spec.y1, $hh); $y += 3) {
            for ($x = [int]($w * 0.2); $x -lt [int]($w * 0.8); $x += 7) {
                $c = $bmp.GetPixel($x, $y)
                $sr += $c.R; $sg += $c.G; $sb2 += $c.B; $n++
            }
        }
        if ($n -gt 0) { $rows += ("{0}={1},{2},{3}" -f $spec.n, [int]($sr / $n), [int]($sg / $n), [int]($sb2 / $n)) }
    }
    $bmp.Dispose()
    Write-Output ("{0}: {1} -> {2}" -f $name, ($rows -join "  "), $file)
}

Start-Sleep -Milliseconds 900
Capture-Png "A-magenta"

# Change only the backdrop: same window, new colours, no focus change, no move.
$script:stripe = [System.Drawing.Color]::FromArgb(255, 30, 200, 120)
$script:base = [System.Drawing.Color]::Black
$form.Invalidate()
$form.Update()
Start-Sleep -Milliseconds 1500
Capture-Png "B-green"

$form.Close()
Write-Output "--- glass log lines ---"
$log = Join-Path $env:LOCALAPPDATA "SavitarPlayer/instances/$Instance/app.log"
if (Test-Path $log) { Get-Content $log | Select-String "theme glass" | Select-Object -Last 6 }
