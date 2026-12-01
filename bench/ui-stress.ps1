<#
.SYNOPSIS
    UI stress harness: cold shader cache, then a storm of window resizes, moves,
    maximize/restore and transport key presses against a playing 4K file, while
    probing the UI thread and mpv's own clock for stalls and freezes.

.DESCRIPTION
    Written for the 0.60.31 UI stress round. Everything it needs comes from the
    published dist and the per-user folders; it changes no product file.

    What it records, per probe tick (CSV in the out dir):
      uiMs      time SendMessageTimeout(WM_NULL) took - a UI thread that is busy
                (shader rebuild, seek, layout) answers late, a hung one not at all
      uiHung    the 500 ms timeout expired: the window was not answering
      timePos   mpv's own clock
      frozen    time-pos did not move between two samples >= 0.5 s apart, unpaused
      drops     mpv frame-drop-count
      cpu       process CPU seconds per tick

    Plus screenshots at the requested checkpoints (cold open, mid storm, odd size,
    after) so the picture can be inspected for black frames, stretch or missing
    video, and a summary block with the worst values.

.EXAMPLE
    pwsh -NoProfile -File bench/ui-stress.ps1 -Seconds 30 -Tag run1
#>
[CmdletBinding()]
param(
    [int] $Seconds = 30,
    [string] $File = 'C:\temp\droptest\long4k.mp4',
    [string] $Tag = 'stress',
    [int] $UiProbeMs = 250,
    [switch] $KeepRunning,
    # Attach to a running copy and only probe it: no launch, no storm actions.
    # Used while something else (the FlaUI click storm) drives the features.
    [switch] $ProbeOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'SavitarPlayer\dist\SavitarPlayer.exe'
$local = Join-Path $env:LOCALAPPDATA 'SavitarPlayer'
$out = Join-Path $env:TEMP "savitar-ui-stress-$Tag"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$csv = Join-Path $out 'probes.csv'
$summary = Join-Path $out 'summary.txt'

Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class W {
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", SetLastError=true)] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
'@

$cacheFiles = 0
$appLog = Join-Path $local 'app.log'

if ($ProbeOnly) {
    # Attach: whoever launched it keeps the caches cold and the settings.
    $proc = Get-Process SavitarPlayer -ErrorAction Stop | Select-Object -First 1
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq [IntPtr]::Zero) {
        Start-Sleep -Milliseconds 300; $proc.Refresh()
    }
    if ($proc.MainWindowHandle -eq [IntPtr]::Zero) { throw 'running copy has no window' }
    $hwnd = $proc.MainWindowHandle
} else {
    # --- cold cache -----------------------------------------------------------
    Get-Process SavitarPlayer -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 800
    $cache = Join-Path $local 'shadercache'
    if (Test-Path $cache) {
        $cacheFiles = (Get-ChildItem $cache -Recurse -File -ErrorAction SilentlyContinue).Count
        Remove-Item $cache -Recurse -Force
    }
    # The generator's compiled python, if it exists, is a cache too.
    Get-ChildItem (Join-Path $local '.cache') -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    # --- launch ---------------------------------------------------------------
    $proc = Start-Process -FilePath $exe -ArgumentList "`"$File`"" -PassThru
    $deadline = (Get-Date).AddSeconds(25)
    $hwnd = [IntPtr]::Zero
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
        $proc.Refresh()
        if ($proc.HasExited) { break }
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $hwnd = $proc.MainWindowHandle; break }
    }
    if ($hwnd -eq [IntPtr]::Zero) { throw "no main window (exited=$($proc.HasExited))" }
}
$logStart = if (Test-Path $appLog) { (Get-Item $appLog).Length } else { 0 }

# --- mpv IPC ------------------------------------------------------------------
function Get-MpvPipe {
    if (-not (Test-Path $appLog)) { return $null }
    $hit = Select-String -Path $appLog -Pattern 'input-ipc-server=' -SimpleMatch | Select-Object -Last 1
    if (-not $hit) { return $null }
    $marker = '--input-ipc-server='
    $at = $hit.Line.LastIndexOf($marker)
    if ($at -lt 0) { return $null }
    $rest = $hit.Line.Substring($at + $marker.Length)
    $full = ($rest -split ' ')[0]
    $slash = $full.LastIndexOf('\')
    if ($slash -lt 0 -or $slash -eq $full.Length - 1) { return $null }
    return $full.Substring($slash + 1)
}

function Ask-Mpv([string] $pipe, [string] $json) {
    try {
        $s = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipe, [System.IO.Pipes.PipeDirection]::InOut)
        $s.Connect(120)
        $sw = [System.IO.StreamWriter]::new($s); $sw.AutoFlush = $true
        $sr = [System.IO.StreamReader]::new($s)
        $sw.WriteLine($json)
        $sw.Flush()
        for ($i = 0; $i -lt 6; $i++) {
            $reply = $sr.ReadLine()
            if ($null -eq $reply) { break }
            if ($reply -match '"request_id":\s*1') { return $reply }
        }
        return $null
    } catch { return $null } finally {
        # A pipe that never connected throws on Dispose; nothing to do about it.
        foreach ($d in @($sr, $sw, $s)) {
            if ($null -ne $d) { try { $d.Dispose() } catch { } }
        }
    }
}

function Find-MpvPipes {
    try {
        [System.IO.Directory]::GetFiles('\\.\pipe\') |
            ForEach-Object { $_.Substring($_.LastIndexOf('\') + 1) } |
            Where-Object { $_ -like 'SavitarPlayer_*' }
    } catch { @() }
}

function Read-Num([string] $pipe, [string] $prop) {
    $r = Ask-Mpv $pipe ('{"command":["get_property","' + $prop + '"],"request_id":1}')
    if (-not $r) { return $null }
    $m = [regex]::Match($r, '"data":\s*(-?[0-9.]+|true|false)')
    if (-not $m.Success) { return $null }
    switch ($m.Groups[1].Value) {
        'true' { return 1 }
        'false' { return 0 }
        default { return [double]::Parse($m.Groups[1].Value, [System.Globalization.CultureInfo]::InvariantCulture) }
    }
}

# wait for the picture
$pipe = $null
$deadline = (Get-Date).AddSeconds(30)
while ((Get-Date) -lt $deadline) {
    $pipe = Get-MpvPipe
    if (-not $pipe) {
        # fall back to the pipe list, newest first
        $found = Find-MpvPipes
        if ($found) { $pipe = @($found)[-1] }
    }
    if ($pipe) {
        $tp = Read-Num $pipe 'time-pos'
        if ($null -ne $tp -and $tp -gt 0.2) { break }
    }
    Start-Sleep -Milliseconds 400
}
if (-not $pipe) { throw 'mpv pipe never appeared' }

function Save-Shot([string] $name) {
    $r = New-Object W+RECT
    [W]::GetWindowRect($hwnd, [ref] $r) | Out-Null
    $w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
    if ($w -le 0 -or $h -le 0) { return }
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
    $path = Join-Path $out "$name.png"
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}

Save-Shot 'c1-cold-open'

# --- the storm ----------------------------------------------------------------
$rows = New-Object System.Collections.Generic.List[object]
$stalls = New-Object System.Collections.Generic.List[object]
$freezes = New-Object System.Collections.Generic.List[object]
$worstUi = 0.0
$hung = 0
$resizes = 0
$moves = 0
$fullscreens = 0
$maxGap = 0.0
$frozen = $false
$lastPos = $null
$lastPosAt = $null
$shotOdd = $false
$shotMid = $false
$cpu0 = $proc.TotalProcessorTime.TotalSeconds
$start = Get-Date
$end = $start.AddSeconds($Seconds)

# current window geometry, so the storm moves within the screen instead of off it
$rect = New-Object W+RECT
[W]::GetWindowRect($hwnd, [ref] $rect) | Out-Null
$baseW = [Math]::Max(640, $rect.Right - $rect.Left)
$baseH = [Math]::Max(360, $rect.Bottom - $rect.Top)

$rnd = [Random]::new(7)
$i = 0
while ((Get-Date) -lt $end) {
    $i++

    # ---- UI thread probe
    $res = [IntPtr]::Zero
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ok = [W]::SendMessageTimeout($hwnd, 0, [IntPtr]::Zero, [IntPtr]::Zero, 2, 500, [ref] $res)
    $sw.Stop()
    $uiMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
    if ($ok -eq [IntPtr]::Zero) { $hung++ } else { if ($uiMs -gt $worstUi) { $worstUi = $uiMs } }

    # ---- mpv clock + drops
    $tp = Read-Num $pipe 'time-pos'
    $drops = Read-Num $pipe 'frame-drop-count'
    $paused = Read-Num $pipe 'pause'
    $now = Get-Date
    $gap = 0.0
    if ($null -ne $tp -and $null -ne $lastPos) {
        $dt = ($now - $lastPosAt).TotalSeconds
        if ($dt -ge 0.5) {
            if ($paused -eq 0 -and [Math]::Abs($tp - $lastPos) -lt 0.02) {
                $frozen = $true
                $freezes.Add([pscustomobject]@{ at = $now.ToString('HH:mm:ss.fff'); pos = $tp; forSeconds = [Math]::Round($dt, 2) })
                Save-Shot ("frozen-" + $freezes.Count)
            } else {
                $gap = [Math]::Round(($tp - $lastPos) / $dt, 3)
            }
        }
        if ($dt -ge 1.0 -and $gap -lt 0.2 -and $paused -eq 0) { $maxGap = [Math]::Max($maxGap, [Math]::Round($dt - ($tp - $lastPos), 2)) }
    }
    if ($null -ne $tp) { $lastPos = $tp; $lastPosAt = $now }

    if ($uiMs -ge 200) { $stalls.Add([pscustomobject]@{ at = $now.ToString('HH:mm:ss.fff'); uiMs = $uiMs; pos = $tp }) }

    $rows.Add([pscustomobject]@{
        t = [Math]::Round(($now - $start).TotalSeconds, 2); uiMs = $uiMs; uiHung = ($ok -eq [IntPtr]::Zero)
        timePos = $tp; drops = $drops; paused = $paused; frozen = $frozen
        cpu = [Math]::Round($proc.TotalProcessorTime.TotalSeconds - $cpu0, 2)
    })

    if ($proc.HasExited) { break }

    if ($ProbeOnly) { Start-Sleep -Milliseconds $UiProbeMs; continue }

    # ---- one storm action per tick, rotating so no single one dominates
    switch ($i % 6) {
        0 {
            # resize: alternate between a wide, a tall and a tiny window
            $w = @(320, 900, 1600, 3840, 1280)[$rnd.Next(0, 5)]
            $h = @(240, 900, 700, 900, 1400)[$rnd.Next(0, 5)]
            [W]::SetWindowPos($hwnd, [IntPtr]::Zero, 40, 20, $w, $h, 0x0004) | Out-Null
            $resizes++
        }
        1 {
            # move, same size
            $x = 20 + $rnd.Next(0, 400); $y = 10 + $rnd.Next(0, 300)
            [W]::SetWindowPos($hwnd, [IntPtr]::Zero, $x, $y, 1280, 760, 0x0004) | Out-Null
            $moves++
        }
        2 {
            # maximize / restore storm
            [W]::ShowWindow($hwnd, 3) | Out-Null; Start-Sleep -Milliseconds 60
            [W]::ShowWindow($hwnd, 9) | Out-Null
            $resizes += 2
        }
        3 {
            # fullscreen toggle through the app's own shortcut
            [W]::SetForegroundWindow($hwnd) | Out-Null
            [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
            $fullscreens++
        }
        4 {
            # a deliberately odd aspect, kept for the stretch screenshot
            [W]::SetWindowPos($hwnd, [IntPtr]::Zero, 100, 100, 1000, 1000, 0x0004) | Out-Null
            Start-Sleep -Milliseconds 250
            if (-not $shotOdd) { Save-Shot 'c3-odd-aspect'; $shotOdd = $true }
        }
        5 {
            if (-not $shotMid) { Save-Shot 'c2-mid-storm'; $shotMid = $true }
            # mute / unmute: the cheapest feature toggle there is
            if ($i -lt 3 * ($Seconds * 1000 / $UiProbeMs)) { }
        }
    }

    Start-Sleep -Milliseconds $UiProbeMs
}

# --- after --------------------------------------------------------------------
$exited = $proc.HasExited
$exitCode = if ($exited) { $proc.ExitCode } else { $null }
if (-not $shotMid) { Save-Shot 'c2-mid-storm' }
Save-Shot 'c4-after-storm'

# give the UI a moment, then read the final numbers
Start-Sleep -Milliseconds 1200
$endPos = Read-Num $pipe 'time-pos'
$endDrops = Read-Num $pipe 'frame-drop-count'
$appLogBytes = if (Test-Path $appLog) { (Get-Item $appLog).Length } else { 0 }

$rows | Export-Csv -Path $csv -NoTypeInformation

# log slice written during this run
$logOut = Join-Path $out 'app-log-since-start.txt'
if ($appLogBytes -gt $logStart) {
    $fs = [System.IO.File]::Open($appLog, 'Open', 'Read', 'ReadWrite')
    $fs.Seek($logStart, 'Begin') | Out-Null
    $sr = [System.IO.StreamReader]::new($fs)
    $sr.ReadToEnd() | Set-Content -Path $logOut
    $sr.Dispose(); $fs.Dispose()
}
$errors = if (Test-Path $logOut) { (Select-String -Path $logOut -Pattern 'error|exception|failed|crash|warn' -CaseSensitive:$false).Count } else { 0 }

$lines = @(
    "tag=$Tag seconds=$Seconds coldCacheFilesRemoved=$cacheFiles"
    "window=$($baseW)x$baseH resizes=$resizes moves=$moves fullscreenToggles=$fullscreens probes=$($rows.Count)"
    "worstUiMs=$worstUi stalls>=200ms=$($stalls.Count) uiHung=$hung"
    "frozenEvents=$($freezes.Count) secondsWithoutPicture=$maxGap"
    "timePosStart->end=$(if ($rows.Count) { $rows[0].timePos })->$endPos endDrops=$endDrops"
    "exited=$exited exitCode=$exitCode exitSeconds=$([Math]::Round(((Get-Date) - $start).TotalSeconds, 1))"
    "logMatchesForErrors=$errors out=$out"
)
if ($stalls.Count) { $lines += "stall list:"; $lines += ($stalls | ForEach-Object { "  $($_.at) uiMs=$($_.uiMs) pos=$($_.pos)" }) }
if ($freezes.Count) { $lines += "freeze list:"; $lines += ($freezes | ForEach-Object { "  $($_.at) pos=$($_.pos) for=$($_.forSeconds)s" }) }
$lines | Set-Content -Path $summary
$lines | ForEach-Object { Write-Output $_ }

if (-not $KeepRunning -and -not $ProbeOnly -and -not $exited) {
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
}
