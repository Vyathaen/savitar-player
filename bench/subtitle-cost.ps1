# Does drawing subtitles cost the 3D engine?
#
# The drop box offers "Turn subtitles off" as a suspect for a busy 3D engine.
# That was reasoning, not a measurement: mpv rasterises text with libass (CPU)
# and the video output blends the bitmap over the finished frame every frame,
# which is GPU work - but how much, at 4K, was never sampled.
#
# This runs the SAME file twice with the bundled mpv - once with a 4K ASS file
# loaded and visible, once without - looping the file so the window is steady
# state rather than start-up, and samples per-second GPU engine utilisation (by
# engtype) and the mpv process's own CPU time. Get-Counter costs about a second,
# so the sample spacing is what it is and is printed with the rows.
#
#   pwsh -NoProfile -File bench/subtitle-cost.ps1 [-SubFile <ass>] [-Samples 24] [-Window 10] [-Warmup 6]
#
# Without -SubFile it writes a static two-line 4K cue; pass an ASS with \move or
# \k to measure a cue that is re-rasterised every frame.
#
# Needs the desktop's GPU counters (Windows 10+), nothing else.

param(
    [string]$File = "C:/temp/droptest/4k60a.mp4",
    [string]$SubFile = "",
    [int]$Samples = 24,
    [int]$Window = 10,
    [int]$Warmup = 6
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$mpv = Join-Path $root "SavitarPlayer/dist/mpv/mpv.exe"
if (-not (Test-Path $mpv)) { throw "mpv.exe not found at $mpv" }
if (-not (Test-Path $File)) { throw "fixture not found: $File" }

$ass = if ($SubFile) { $SubFile } else { Join-Path $env:TEMP "savitar-subtitle-cost.ass" }
if (-not $SubFile) {
    $lines = @(
        "[Script Info]",
        "ScriptType: v4.00+",
        "PlayResX: 3840",
        "PlayResY: 2160",
        "WrapStyle: 0",
        "",
        "[V4+ Styles]",
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
        "Style: Default,Arial,110,&H00FFFFFF,&H000000FF,&H00000000,&H78000000,-1,0,0,0,100,100,0,0,1,4,3,2,80,80,110,1",
        "",
        "[Events]",
        "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
        "Dialogue: 0,0:00:00.00,0:00:59.00,Default,,0,0,0,,{\an2}A full line of subtitles across the frame\Nand a second line under it, outline and shadow."
    )
    Set-Content -Path $ass -Value $lines -Encoding UTF8
}
if (-not (Test-Path $ass)) { throw "subtitle file not found: $ass" }

function Get-Engine($table, [string]$name) {
    if ($null -eq $table) { return 0.0 }
    if ($table.ContainsKey($name)) { return [double]$table[$name] }
    return 0.0
}

function Mid($sorted) {
    $list = @($sorted)
    if ($list.Count -eq 0) { return 0.0 }
    return [double]$list[[int][Math]::Floor($list.Count / 2)]
}

function Invoke-Run([string]$Label, [string[]]$Extra) {
    $mpvArgs = @(
        "--no-config", "--force-window=yes", "--vo=gpu-next", "--gpu-api=d3d11",
        "--hwdec=auto-safe", "--video-sync=audio", "--framedrop=vo",
        "--scale=lanczos", "--cscale=lanczos", "--dscale=lanczos", "--tscale=mitchell",
        "--dither=fruit", "--volume=0", "--loop-file=inf", "--osc=no", "--really-quiet"
    ) + $Extra + @($File)

    $p = Start-Process -FilePath $mpv -ArgumentList $mpvArgs -PassThru
    Start-Sleep -Seconds 3

    $rows = @()
    $lastCpu = $p.TotalProcessorTime.TotalSeconds
    $lastAt = Get-Date
    for ($i = 0; $i -lt ($Warmup + $Samples); $i++) {
        Start-Sleep -Milliseconds 400
        $p.Refresh()
        if ($p.HasExited) { break }

        $cpu = $p.TotalProcessorTime.TotalSeconds
        $now = Get-Date
        $seconds = [Math]::Max(0.05, ($now - $lastAt).TotalSeconds)
        $cpuOneCore = [Math]::Round(($cpu - $lastCpu) * 100.0 / $seconds, 1)
        $lastCpu = $cpu
        $lastAt = $now

        $engines = @{}
        try {
            $counter = Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction Stop
            foreach ($s in $counter.CounterSamples) {
                if ($s.InstanceName -notmatch "pid_$($p.Id)_") { continue }
                # pid_<n>_luid_..._eng_<n>_engtype_3d, _engtype_video decode 1, ...
                if ($s.InstanceName -match 'engtype_(.+?)(?:\s+\d+)?$') {
                    $type = $Matches[1].ToLowerInvariant()
                    $value = [double]$s.CookedValue
                    if (-not $engines.ContainsKey($type) -or $engines[$type] -lt $value) {
                        $engines[$type] = $value
                    }
                }
            }
        } catch { }

        $rows += [pscustomobject]@{
            At         = $now.ToString("HH:mm:ss")
            CpuOneCore = $cpuOneCore
            Engine3D   = [Math]::Round((Get-Engine $engines '3d'), 1)
            Codec      = [Math]::Round((Get-Engine $engines 'video codec engine'), 1)
            Copy       = [Math]::Round((Get-Engine $engines 'copy'), 1)
            Decode     = [Math]::Round((Get-Engine $engines 'video decode'), 1)
        }
    }

    try { if (-not $p.HasExited) { $p.Kill() } } catch { }

    $rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

    if (($rows | Measure-Object -Property CpuOneCore -Sum).Sum -le 0) {
        throw "no CPU sampled for '$Label' - mpv may not have opened the file"
    }

    $take = [Math]::Min($Window, $rows.Count)
    $window = @($rows | Select-Object -Last $take)
    [pscustomobject]@{
        Run        = $Label
        Samples    = $window.Count
        CpuOneCore = (Mid (@($window | ForEach-Object { $_.CpuOneCore }) | Sort-Object))
        Engine3D   = (Mid (@($window | ForEach-Object { $_.Engine3D }) | Sort-Object))
        Codec      = (Mid (@($window | ForEach-Object { $_.Codec }) | Sort-Object))
        Copy       = (Mid (@($window | ForEach-Object { $_.Copy }) | Sort-Object))
        Decode     = (Mid (@($window | ForEach-Object { $_.Decode }) | Sort-Object))
    }
}

$off = Invoke-Run "subtitles off" @()
$on = Invoke-Run "subtitles on" @("--sub-file=$ass", "--sub-visibility=yes", "--sub-scale=1")

""
$off, $on | Format-Table -AutoSize | Out-String -Width 200
"delta 3D {0:+0.0;-0.0;0} pp · CPU {1:+0.0;-0.0;0} % of one core · codec {2:+0.0;-0.0;0} pp" -f `
    ($on.Engine3D - $off.Engine3D), ($on.CpuOneCore - $off.CpuOneCore), ($on.Codec - $off.Codec)
"window: last $Window steady samples per run; CPU is percent of one core; file loops"
