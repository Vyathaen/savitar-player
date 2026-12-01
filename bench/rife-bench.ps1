param(
    [Parameter(Mandatory = $true)][string]$Media,
    [int]$TargetNum = 60,
    [int]$TargetDen = 1,
    [double]$SourceFps = 30,
    [double]$Scale = 0.65,
    [string]$Uhd = 'False',
    [double]$StartSec = 5,
    [double]$DurationSec = 4,
    [int]$GpuThreads = 8,
    [int]$Concurrent = 4,
    [int]$Buffered = 6,
    [string]$Model = 'rife-v4.25_ensembleFalse',
    [string]$Root,
    [string]$Label = 'bench'
)
# Throughput only: it measures how fast the filter produces frames, and prints
# the exact configuration so the number can be compared with another model or
# build without guessing which pipeline produced it.
$ErrorActionPreference = 'Stop'

if (-not $Root) {
    $Root = Join-Path (Split-Path -Parent $PSScriptRoot) 'SavitarPlayer\dist'
}
if (-not (Test-Path $Root)) { throw "Build not found at $Root - publish first or pass -Root." }

$mpvDir = Join-Path $Root 'mpv'
$env:VSSCRIPT_PATH = Join-Path $Root 'vapoursynth\Lib\site-packages\vapoursynth\vsscript.dll'
$env:PATH = (Join-Path $Root 'vapoursynth') + ';' + $env:PATH
$modelPath = (Join-Path $Root ('vapoursynth\Lib\site-packages\vapoursynth\plugins\models\' + $Model)).Replace('\', '/')

$targetFps = [double]$TargetNum / [double]$TargetDen
$outFrames = [int][math]::Round($DurationSec * $targetFps)
$name = "bench-$Label.vpy"
$vpyPath = Join-Path $mpvDir $name

$scaleBlock = if ($Scale -lt 0.999) { @"
sw = max(2, int(round(clip.width * $Scale / 2)) * 2)
sh = max(2, int(round(clip.height * $Scale / 2)) * 2)
"@ } else { '' }

$resizeArgs = if ($Scale -lt 0.999) { ', sw, sh' } else { '' }

$script = @"
import vapoursynth as vs
core = vs.core
clip = video_in
$scaleBlock
if clip.format.color_family == vs.RGB:
    rgb = core.resize.Bicubic(clip$resizeArgs, format=vs.RGBS, range_in_s="limited", range_s="full")
else:
    rgb = core.resize.Bicubic(clip$resizeArgs, format=vs.RGBS, matrix_in_s="709", range_in_s="limited", range_s="full")
small = core.resize.Bilinear(rgb, 320, 180, format=vs.GRAY16, matrix_s="709")
next_small = core.std.Trim(small, first=1)
stats = core.std.PlaneStats(small, next_small, prop="VPSc", plane=0)
def mark_scene(n, f):
    out = f[0].copy()
    diff = f[1].props.get("VPScDiff", 1.0)
    out.props["_SceneChangeNext"] = 1 if (diff > 0.10 or diff < 0.0006) else 0
    return out
marked = core.std.ModifyFrame(clip=small, clips=[small, stats], selector=mark_scene)
rgb = core.std.CopyFrameProps(rgb, marked)
rgb = core.std.SetFrameProps(rgb, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
rgb = core.std.AssumeFPS(rgb, fpsnum=max(1, int(round($SourceFps * 1000))), fpsden=1000)
out = core.rife.RIFE(rgb, fps_num=$TargetNum, fps_den=$TargetDen, model_path=r"$modelPath",
                     gpu_thread=$GpuThreads, uhd=$Uhd, sc=True, skip=False)
out = core.std.SetFrameProps(out, _Matrix=vs.MATRIX_RGB, _ColorRange=vs.RANGE_FULL)
if clip.format.color_family == vs.RGB:
    out = core.resize.Lanczos(out, clip.width, clip.height, format=clip.format.id, range_in_s="full", range_s="limited")
else:
    out = core.resize.Lanczos(out, clip.width, clip.height, format=clip.format.id, matrix_s="709", range_in_s="full", range_s="limited")
out.set_output()
"@
Set-Content -Path $vpyPath -Value $script -Encoding UTF8

$vf = "vapoursynth=file=${name}:buffered-frames=${Buffered}:concurrent-frames=${Concurrent}"
$log = Join-Path $env:TEMP "rife-bench-$Label.err"
$out = Join-Path $env:TEMP "rife-bench-$Label.out"

function Invoke-BenchMpv([int]$frames) {
    $mpvArgs = @(
        '--no-config', '--vo=null', '--hwdec=auto-safe', '--audio=no', '--untimed=yes',
        "--start=$StartSec", "--frames=$frames", "--vf=$vf", "`"$Media`""
    )
    $w = [System.Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath (Join-Path $mpvDir 'mpv.com') -PassThru -NoNewWindow `
        -RedirectStandardError $log -RedirectStandardOutput $out `
        -WorkingDirectory $mpvDir -ArgumentList $mpvArgs
    $ok = $p.WaitForExit(300000)
    if (-not $ok) { $p.Kill() }
    $w.Stop()
    return @{ Seconds = $w.Elapsed.TotalSeconds; Completed = $ok }
}

# Startup - decoder open, Vulkan device, filter init - is not frame time, and it
# is not a fixed 1.5 s: on this desktop a warmed RIFE run still spends ~3.3 s
# before its first frame, so the old fixed subtraction reported every number
# ~9 ms/frame (about 30 %) too high. Measure it with a two-frame run instead.
$warm = Invoke-BenchMpv 2
$run = Invoke-BenchMpv $outFrames
$timedOut = -not $run.Completed
$measuredFrames = $outFrames - 2
$measuredSeconds = [math]::Max(0.2, $run.Seconds - $warm.Seconds)

$text = [string](Get-Content $log -Raw -ErrorAction SilentlyContinue) +
        [string](Get-Content $out -Raw -ErrorAction SilentlyContinue)
$failed = [bool]($text -match 'Disabling filter|Python exception|Creating filter|Failed to open|Filter error')
$steady = $measuredFrames / $measuredSeconds

"BENCH[{0}] target={1}/{2} src={3}fps scale={4} uhd={5} gt={6} cc={7} bf={8} dur={9}s outFrames={10} wall={11}s warm={12}s => steady {13} fps ({14} ms/frame, {15}x realtime) failed={16} timeout={17}" -f `
    $Label, $TargetNum, $TargetDen, $SourceFps, $Scale, $Uhd, $GpuThreads, $Concurrent, $Buffered,
    $DurationSec, $outFrames,
    [math]::Round($run.Seconds, 2), [math]::Round($warm.Seconds, 2), [math]::Round($steady, 1),
    [math]::Round(1000.0 / [math]::Max(0.1, $steady), 1), [math]::Round($steady / $targetFps, 2),
    $failed, $timedOut
if ($failed -or $timedOut) {
    $text | Select-String -Pattern 'Python|Error|failed|Disabling|Filter error' |
        Select-Object -First 8 | ForEach-Object { $_.Line }
}
